using System.Text;
using Azure.Core.Pipeline;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using RadioManager.Backend;
using RadioManager.Cloud;
using RadioManager.Storage;

public static class CloudProcessingTests
{
    // The caller supplies an isolated, actual Azure Storage/Azurite workspace, never an in-memory substitute.
    public static async Task RunAsync(AzureWorkspace workspace, Action<bool, string> check)
    {
        var processing = new CloudProcessingService(workspace);
        var composition = new CloudCompositionService(workspace);
        var lease = TimeSpan.FromMinutes(2);
        var hash = new string('A', 64);
        var otherHash = new string('B', 64);
        var blobId = Guid.NewGuid();
        var voice = Encoding.UTF8.GetBytes("exact original voice bytes");
        var stored = await workspace.UploadAttachmentAsync(blobId, new MemoryStream(voice));
        var attachment = new AttachmentInfo(blobId, "original.ogg", "audio/ogg", AttachmentKind.OriginalVoice, stored.ByteLength, stored.Sha256);
        var connection = Environment.GetEnvironmentVariable("RADIOMANAGER_TEST_STORAGE")
            ?? throw new InvalidOperationException("Use the isolated test-storage-local.py fixture.");
        await DuplicateLinkTests.RunAsync(workspace, connection, check);
        var pictureId = Guid.NewGuid();
        var pictureBytes = "exact retained picture bytes"u8.ToArray();
        var savedPicture = await workspace.UploadAttachmentAsync(pictureId, new MemoryStream(pictureBytes));
        var pictureAttachment = new AttachmentInfo(pictureId, "story.png", "image/png", AttachmentKind.OriginalImage, savedPicture.ByteLength, savedPicture.Sha256);
        var pictureOrigin = new CloudTelegramOrigin("telegram:-1042:99", 42, -1042, 99, 9, "test");
        var pictureReceipt = CloudTelegramRecords.AcceptedId(pictureOrigin.BotId, pictureOrigin.ChatId, pictureOrigin.MessageId);
        var pictureReceiptKey = CloudTelegramRecords.DeliveryKey(pictureOrigin.BotId, pictureReceipt);
        var picture = await CloudTelegramIntakeCommit.CommitAsync(workspace, "Attachment: story.png", "Photo sender", pictureOrigin.SourceUniqueId, [pictureAttachment], pictureOrigin,
            (_, _) => Task.CompletedTask, (tx, topic, _) =>
            {
                tx.Set(pictureReceiptKey, new CloudTelegramDelivery(pictureReceipt, pictureOrigin.BotId, "accepted", pictureOrigin.ChatId, pictureOrigin.SenderId, pictureOrigin.InternalUser,
                    "Submission accepted.", null, tx.UtcNow) { SourceUniqueId = pictureOrigin.SourceUniqueId });
                CloudRecords.SetTopic(tx, topic with { Title = "Presenter title" });
                return Task.CompletedTask;
            });
        var pictureOwner = (await processing.TryClaimAsync(picture.Id, lease))!;
        var pictureHold = await processing.RetainPictureAsync(pictureOwner);
        var reopenedPicture = AzureWorkspace.FromConnectionString(connection, workspace.Name, "radiomanagertests");
        var pictureProcessing = new CloudProcessingService(reopenedPicture);
        var pictureTopics = new CloudTopicService(reopenedPicture);
        await PictureRetryTests.Run(workspace, reopenedPicture, check);
        var pictureState = await pictureProcessing.GetDiagnosticsAsync(picture.Id);
        var pictureHead = await reopenedPicture.ReadAsync();
        var actualPicture = (await pictureTopics.GetAsync(picture.Id))!;
        check(actualPicture.Location.Folder == SystemFolder.RawInput && actualPicture.Revision == picture.Revision + 2 && actualPicture.Revision == pictureHold.Revision &&
            actualPicture.Title == "Presenter title" && actualPicture.OriginalContent == picture.OriginalContent && actualPicture.FinalContent == "" &&
            actualPicture.Source == picture.Source && actualPicture.SourceUniqueId == picture.SourceUniqueId && actualPicture.Attachments.SequenceEqual([pictureAttachment]),
            "cloud processing: the same retained picture reopens with its title, fields and original metadata");
        var pictureSignalKey = $"signal:prepare:{picture.Id:D}";
        check(pictureState is { Stage: ProcessingStage.AwaitingText, AttemptId: null, AttemptNumber: 1, LeaseUntilUtc: null, RetryAtUtc: null, FailureCount: 0, Error: null } &&
            !pictureHead.Keys(pictureSignalKey).Any() && !pictureHead.Keys($"signal:delivery:{pictureOwner.AttemptId:D}").Any() &&
            !pictureHead.Keys(CloudRecords.CompletionKey(pictureOwner.AttemptId)).Any() &&
            await pictureHead.GetAsync<CloudTelegramDelivery>(pictureReceiptKey) is { Kind: "accepted", ReadyAttemptId: null },
            "cloud processing: the picture hold has no owner, failure, preparation wake, completion or ready send");
        await Throws<ProcessingOwnershipException>(() => pictureProcessing.RetainPictureAsync(pictureOwner));
        var pictureEdit = await pictureTopics.SaveAsync(picture.Id, new(actualPicture.Revision, "A written lead added by the presenter.", actualPicture.Title, actualPicture.FinalContent));
        // A notification left by earlier work is discarded, rather than replaying the picture or rescheduling it.
        await reopenedPicture.MutateAsync((tx, _) => { CloudRecords.Signal(tx, "prepare", picture.Id.ToString("D")); return Task.FromResult(true); });
        await new CloudReconciler(reopenedPicture).RepairPreparationAsync();
        check(!(await reopenedPicture.ReadAsync()).Keys(pictureSignalKey).Any() && !(await pictureProcessing.DiscoverEligibleAsync(100)).Contains(picture.Id) &&
            await pictureProcessing.TryClaimAsync(picture.Id, lease) is null && await pictureProcessing.GetDiagnosticsAsync(picture.Id) == pictureState,
            "cloud processing: after an editorial save, reconciliation and discovery leave the reopened hold quiet");
        var pictureQueued = await pictureProcessing.RegenerateAsync(picture.Id, pictureEdit.Revision);
        check(pictureQueued.Location.Folder == SystemFolder.AiProcessing && (await reopenedPicture.ReadAsync()).Keys(pictureSignalKey).Any() &&
            (await pictureProcessing.DiscoverEligibleAsync(100)).Contains(picture.Id), "cloud processing: ordinary regeneration releases the hold and signals new work");
        var pictureSuccessor = (await pictureProcessing.TryClaimAsync(picture.Id, lease))!;
        await Throws<ProcessingOwnershipException>(() => pictureProcessing.RetainPictureAsync(pictureOwner));
        var preparedPicture = await pictureProcessing.PublishAsync(pictureSuccessor, new("A written story.", null, PreparationDisposition.Inbox));
        await using (var stream = await pictureTopics.OpenAttachmentAsync(preparedPicture.Id, pictureId))
        using (var copy = new MemoryStream())
        {
            await stream.CopyToAsync(copy);
            check(preparedPicture.Id == picture.Id && preparedPicture.OriginalContent == pictureEdit.OriginalContent && preparedPicture.Title == actualPicture.Title &&
                preparedPicture.Location.Folder == SystemFolder.Inbox && copy.ToArray().SequenceEqual(pictureBytes),
                "cloud processing: the successor prepares the saved text on the same Topic without losing the original bytes");
        }

        var unresolved = await New("A repeat without a surviving original");
        var unresolvedAttempt = (await processing.TryClaimAsync(unresolved.Id, lease))!;
        await processing.PublishAsync(unresolvedAttempt, new("Saved copy", null, PreparationDisposition.Duplicates,
            DuplicateTargetIds: [unresolved.Id, Guid.NewGuid()]));
        check(await Read(unresolved.Id) is { Location.Folder: SystemFolder.Review, FinalContent: "Saved copy" } &&
            await (await workspace.ReadAsync()).GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(unresolvedAttempt.AttemptId)) is { FinalFolder: SystemFolder.Review } &&
            (await composition.GetDuplicateTargetsAsync(unresolved.Id)).Count == 0, "an automatic repeat with no existing original completes in Review, never Duplicates");
        foreach (var disposition in Enum.GetValues<PreparationDisposition>())
        {
            var message = 100 + (int)disposition;
            var source = $"telegram:-1042:{message}";
            var origin = new CloudTelegramOrigin(source, 42, -1042, message, 9, "test");
            var receiptId = CloudTelegramRecords.AcceptedId(origin.BotId, origin.ChatId, origin.MessageId);
            var receiptKey = CloudTelegramRecords.DeliveryKey(origin.BotId, receiptId);
            var untitled = await CloudTelegramIntakeCommit.CommitAsync(workspace, "Exact untitled original", "test", source, [attachment], origin,
                (_, _) => Task.CompletedTask, (tx, topic, _) =>
                {
                    tx.Set(receiptKey, new CloudTelegramDelivery(receiptId, origin.BotId, "accepted", origin.ChatId, origin.SenderId, origin.InternalUser,
                        "Submission accepted.", null, tx.UtcNow) { SourceUniqueId = source });
                    if (disposition != PreparationDisposition.Inbox) CloudRecords.SetTopic(tx, topic with { Title = " \t\u00a0" });
                    return Task.CompletedTask;
                });
            var attempt = (await processing.TryClaimAsync(untitled.Id, lease))!;
            var held = await processing.PublishAsync(attempt, new("Retained body.", disposition == PreparationDisposition.Inbox ? null : "\t\u00a0", disposition,
                DuplicateTargetIds: [unresolved.Id, untitled.Id, Guid.NewGuid()]));
            check(held.Location.Folder == SystemFolder.AiProcessing, "cloud processing: title gate takes precedence over " + disposition);
            var reopened = AzureWorkspace.FromConnectionString(connection, workspace.Name, "radiomanagertests");
            var service = new CloudProcessingService(reopened);
            var hold = await service.GetDiagnosticsAsync(held.Id);
            var head = await reopened.ReadAsync();
            var retained = await CloudRecords.TopicAsync(head, held.Id);
            check(retained is { Location.Folder: SystemFolder.AiProcessing, FinalContent: "Retained body." } && retained.Id == untitled.Id &&
                string.IsNullOrWhiteSpace(retained.Title) && retained.OriginalContent == untitled.OriginalContent &&
                retained.Attachments.SequenceEqual(untitled.Attachments) && retained.Revision == untitled.Revision + 2,
                "cloud processing: reopened title hold preserves original and prepared material for " + disposition);
            check(hold is { Stage: ProcessingStage.NeedsTitle, AttemptId: null, LeaseUntilUtc: null, RetryAtUtc: null, FailureCount: 0, Error: null } &&
                await head.GetAsync<CloudWorkSignal>("signal:prepare:" + held.Id.ToString("D")) is null &&
                await head.GetAsync<CloudWorkSignal>("signal:delivery:" + attempt.AttemptId.ToString("D")) is null &&
                await head.GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(attempt.AttemptId)) is null &&
                await head.GetAsync<CloudTelegramDelivery>(receiptKey) is { Kind: "accepted", ReadyAttemptId: null },
                "cloud processing: title hold clears wake and ownership without a ready completion for " + disposition);
            await new CloudReconciler(reopened).RepairPreparationAsync();
            check(!(await reopened.ReadAsync()).Keys("signal:prepare:" + held.Id.ToString("D")).Any(),
                "cloud processing: restarted reconciliation does not wake the title hold for " + disposition);
            check(!(await service.DiscoverEligibleAsync(100)).Contains(held.Id) && await service.TryClaimAsync(held.Id, lease) is null,
                "cloud processing: reopened claim and discovery skip the title hold for " + disposition);
            await Throws<ProcessingOwnershipException>(() => service.PublishAsync(attempt, new("Stale body.", "A stale title", disposition)));
            check(await service.GetDiagnosticsAsync(held.Id) == hold && (await Read(held.Id)).Revision == held.Revision,
                "cloud processing: refusal leaves title hold untouched for " + disposition);
            if (disposition == PreparationDisposition.Review)
            {
                await service.RegenerateTextAndTitleAsync(held.Id, held.Revision);
                var successor = (await service.TryClaimAsync(held.Id, lease))!;
                await Throws<ProcessingOwnershipException>(() => service.PublishAsync(attempt, new("Stale again.", "A stale title", disposition)));
                await Throws<EditorialConflictException>(() => service.ResolveTitleAsync(held.Id, held.Revision, "Late presenter"));
                var titled = await service.PublishAsync(successor, new("New body.", "A recovered headline", disposition));
                var receipt = await (await reopened.ReadAsync()).GetAsync<CloudTelegramDelivery>(receiptKey);
                check(titled.Id == held.Id && titled.Location.Folder == SystemFolder.Review && titled.Title == "A recovered headline" &&
                    receipt?.ReadyAttemptId == successor.AttemptId,
                    "cloud processing: explicit retry of the same held Topic earns ready only on the fresh titled attempt");
            }
            else
            {
                await Throws<ArgumentException>(() => service.ResolveTitleAsync(held.Id, held.Revision, "\t\u00a0"));
                await Throws<EditorialConflictException>(() => service.ResolveTitleAsync(held.Id, held.Revision - 1, "Stale title"));
                await new CloudTopicService(reopened).SetMarkerAsync(held.Id, held.Revision, TopicMarker.Green);
                await new CloudTopicService(reopened).SetNeedsDemoAsync(held.Id, held.Revision, true);
                await service.ResolveTitleAsync(held.Id, held.Revision, "Presenter's headline");
                await Throws<EditorialConflictException>(() => processing.ResolveTitleAsync(held.Id, held.Revision, "Replay"));
                var settled = await reopened.ReadAsync();
                var filed = (await CloudRecords.TopicAsync(settled, held.Id))!;
                var captured = await settled.GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(attempt.AttemptId));
                var ready = await settled.GetAsync<CloudTelegramDelivery>(receiptKey);
                check(filed.NeedsDemo && filed.Marker == TopicMarker.Green && filed.Location.Folder.ToString() == disposition.ToString() && filed.Revision == held.Revision + 1 && filed.Title == "Presenter's headline" &&
                    filed.FinalContent == held.FinalContent && filed.OriginalContent == held.OriginalContent && filed.Attachments.SequenceEqual(held.Attachments) &&
                    captured?.TopicRevision == filed.Revision && captured.Title == filed.Title, "cloud processing: supplied title completes the retained story once: " + disposition);
                check((await composition.GetDuplicateTargetsAsync(filed.Id)).Select(t => t.Id).SequenceEqual(disposition == PreparationDisposition.Inbox ? [] : new[] { unresolved.Id }) &&
                    ready?.ReadyAttemptId == (disposition == PreparationDisposition.Inbox ? attempt.AttemptId : (Guid?)null), "cloud processing: exact comparison and first ready rules survive title supply: " + disposition);
                await SetAside(filed, attempt);
            }
        }
        var oldHold = await New();
        var oldOwner = (await processing.TryClaimAsync(oldHold.Id, lease))!;
        const string privateBody = "Unconfirmed submitted note: “A private submission.”. Supporting details could not be verified.";
        oldHold = await processing.PublishAsync(oldOwner, new(privateBody, null, PreparationDisposition.Inbox));
        await workspace.MutateAsync((tx, _) => { tx.Delete($"preparation-stage:{oldHold.Id:D}:TitleRecovery"); return Task.FromResult(true); });
        var oldFiled = await processing.ResolveTitleAsync(oldHold.Id, oldHold.Revision, "Internal presenter title");
        var legacyHead = await workspace.ReadAsync();
        check(oldFiled.Location.Folder == SystemFolder.Review && oldFiled.FinalContent == privateBody && oldFiled.Title == "Internal presenter title" &&
            !legacyHead.Keys().Contains($"report-headline:{oldHold.Id:D}") &&
            (await composition.GetDuplicateTargetsAsync(oldHold.Id)).Count == 0 && await legacyHead.GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(oldOwner.AttemptId)) is null,
            "cloud processing: preexisting hold without a filing uses Review, retaining the supplied title without classification or invented ownership");
        var original = await New("Human title", [attachment]);
        var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => new CloudProcessingService(workspace).TryClaimAsync(original.Id, lease)));
        check(claims.Count(x => x is not null) == 1, "cloud processing: exclusive cross-instance claim");
        var first = claims.OfType<ProcessingAttempt>().Single();
        var acquired = await Read(original.Id);
        check(acquired.Id == original.Id && acquired.Location.Folder == SystemFolder.AiProcessing && acquired.Revision == original.Revision + 1,
            "cloud processing: atomic claim preserves identity and advances revision");
        await processing.ReportProgressAsync(first, ProcessingStage.Extracting);
        await processing.RenewAsync(first, TimeSpan.FromMinutes(3));
        var progress = (await processing.GetDiagnosticsAsync(original.Id))!;
        check(progress is { AttemptNumber: 1, Stage: ProcessingStage.Extracting, FailureCount: 0 } && progress.AttemptId == first.AttemptId && progress.LeaseUntilUtc > progress.UpdatedAtUtc,
            "cloud processing: durable progress and renewal");
        await processing.SaveIntermediateAsync(first, PreparationStep.Extraction, hash, "{\"fact\":\"validated\"}");
        check(await processing.ReadIntermediateAsync(first, PreparationStep.Extraction, hash) == "{\"fact\":\"validated\"}" && await processing.ReadIntermediateAsync(first, PreparationStep.Extraction, otherHash) is null,
            "cloud preparation: dependency-bound intermediate cache");
        await processing.RecordPreparationDiagnosticAsync(first, PreparationStep.Extraction, PreparationDiagnosticCode.Validated);
        var retrieval = new HybridSearchDiagnostics("NotConfigured", false, true, false, 2);
        await processing.RecordRetrievalDiagnosticAsync(first, retrieval with { Coverage = "must-not-be-persisted-provider-text" });
        await processing.RecordPreparationDiagnosticAsync(first, PreparationStep.Similarity, PreparationDiagnosticCode.Reused);
        var diagnostics = await processing.GetPreparationDiagnosticsAsync(first);
        check(diagnostics.Count == 2 && diagnostics.Any(x => x.Step == PreparationStep.Extraction && x.Code == PreparationDiagnosticCode.Validated)
            && diagnostics.Any(x => x.Step == PreparationStep.Similarity && x.Retrieval == retrieval && !x.SemanticCoverageComplete),
            "cloud preparation: bounded per-attempt diagnostics retain retrieval detail");
        check((await processing.GetLatestPreparationDiagnosticsAsync(original.Id)).SequenceEqual(diagnostics), "cloud preparation: latest attempt diagnostic projection");
        var published = await processing.PublishAsync(first, new("Prepared article.", "AI replacement", PreparationDisposition.Review));
        check(published.Title == original.Title && published.OriginalContent == original.OriginalContent && published.Source == original.Source
            && published.SourceUniqueId == original.SourceUniqueId && published.Attachments.SequenceEqual(original.Attachments)
            && published.FinalContent == "Prepared article." && published.Location.Folder == SystemFolder.Review,
            "cloud processing: publication preserves original content, manual title, provenance and attachments");
        await using (var stream = await workspace.OpenAttachmentAsync(blobId))
        using (var reader = new StreamReader(stream)) check(await reader.ReadToEndAsync() == Encoding.UTF8.GetString(voice), "cloud processing: physical original bytes survive publication");
        var snapshot = await workspace.ReadAsync();
        var completion = await snapshot.GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(first.AttemptId));
        check(completion is not null && completion.AttemptId == first.AttemptId && completion.TopicId == published.Id
            && completion.Title == published.Title && completion.SourceUniqueId == published.SourceUniqueId && completion.FinalFolder == SystemFolder.Review
            && completion.TopicRevision == published.Revision && completion.ReviewToken is null,
            "cloud processing: atomic completion snapshots the published revision without creating a Telegram action token");
        var delivery = await snapshot.GetAsync<CloudWorkSignal>("signal:delivery:" + first.AttemptId.ToString("D"));
        check(delivery is null, "cloud processing: a Review snapshot without a Telegram submission does not request an outbound notification");
        check((await processing.GetDiagnosticsAsync(original.Id)) is { Stage: ProcessingStage.Completed, AttemptId: null, LeaseUntilUtc: null, RetryAtUtc: null },
            "cloud processing: successful completion relinquishes ownership");
        await Fenced(first);
        var regenerated = await processing.RegenerateAsync(published.Id, published.Revision);
        check(regenerated.FinalContent == "" && regenerated.Title == original.Title && regenerated.OriginalContent == original.OriginalContent,
            "cloud processing: explicit regeneration clears only prepared content");
        var second = (await processing.TryClaimAsync(original.Id, lease))!;
        await Fenced(first);
        check(await processing.ReadIntermediateAsync(second, PreparationStep.Extraction, hash) == "{\"fact\":\"validated\"}", "cloud preparation: validated dependencies survive attempt replacement");
        foreach (var step in new[] { PreparationStep.Headline, PreparationStep.Editorial })
            await processing.SaveIntermediateAsync(second, step, hash, "{\"oldCopy\":true}");
        await processing.RecordPreparationDiagnosticAsync(second, PreparationStep.Editorial, PreparationDiagnosticCode.Reused);
        check((await processing.GetLatestPreparationDiagnosticsAsync(original.Id)).Single().Step == PreparationStep.Editorial
            && (await processing.GetPreparationDiagnosticsAsync(first)).Count == 2, "cloud preparation: latest diagnostics do not mix attempts or erase history");
        var stopped = await processing.StopAsync(original.Id, regenerated.Revision);
        check(stopped.Location.Folder == SystemFolder.RawInput && stopped.FinalContent == "", "cloud processing: stop returns same topic to Raw Input");
        await Fenced(second);
        check(!(await processing.DiscoverEligibleAsync(100)).Contains(original.Id)
            && await processing.TryClaimAsync(original.Id, lease) is null
            && await (await workspace.ReadAsync()).GetAsync<CloudWorkSignal>("signal:prepare:" + original.Id.ToString("D")) is null,
            "cloud processing: Stop AI holds even a previously discovered claim until explicit reentry");
        await composition.MoveToFolderAsync(original.Id, stopped.Revision, SystemFolder.AiProcessing);
        var reentered = (await processing.TryClaimAsync(original.Id, lease))!;
        check(reentered.AttemptId != second.AttemptId, "cloud processing: reentry never revives cancelled attempt");
        await Fenced(second);
        var moved = await composition.MoveToFolderAsync(original.Id, (await Read(original.Id)).Revision, SystemFolder.Inbox);
        await Fenced(reentered);
        check(moved.Location.Folder == SystemFolder.Inbox, "cloud processing: manual movement cancels ownership");
        var immutableCompletion = await (await workspace.ReadAsync()).GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(first.AttemptId));
        check(immutableCompletion == completion, "cloud processing: completion snapshot survives subsequent topic movement and regeneration");

        var processingDraft = await composition.MoveToFolderAsync(moved.Id, moved.Revision, SystemFolder.AiProcessing);
        var queued = await processing.RegenerateTextAndTitleAsync(moved.Id, processingDraft.Revision);
        check(queued is { Title: null, FinalContent: "", Location.Folder: SystemFolder.AiProcessing }
            && queued.Attachments.SequenceEqual(original.Attachments) && queued.OriginalContent == original.OriginalContent
            && (await workspace.ReadAsync()).Keys("signal:prepare:" + moved.Id.ToString("D")).Any(), "cloud processing: two-field requeue preserves originals and commits a preparation wake");
        var fresh = (await processing.TryClaimAsync(moved.Id, lease))!;
        check(await processing.ReadIntermediateAsync(fresh, PreparationStep.Headline, hash) is null && await processing.ReadIntermediateAsync(fresh, PreparationStep.Editorial, hash) is null
            && await processing.ReadIntermediateAsync(fresh, PreparationStep.Extraction, hash) is not null, "cloud preparation: explicit two-field regeneration invalidates only the requested copy");
        var rewritten = await processing.PublishAsync(fresh, new("New lead text.", "New headline", PreparationDisposition.Review));
        check(rewritten is { Title: "New headline", FinalContent: "New lead text.", Location.Folder: SystemFolder.Review } && rewritten.Id == original.Id,
            "cloud processing: replacement copy and normal disposition publish on the same Topic");

        foreach (var disposition in Enum.GetValues<PreparationDisposition>())
        {
            var topic = await New(disposition == PreparationDisposition.Inbox ? "" : null);
            var attempt = (await processing.TryClaimAsync(topic.Id, lease))!;
            var result = await processing.PublishAsync(attempt, new("A news summary.", "Generated title", disposition,
                DuplicateTargetIds: disposition == PreparationDisposition.Duplicates ? [original.Id] : null));
            var outbox = await (await workspace.ReadAsync()).GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(attempt.AttemptId));
            check(result.Title == "Generated title" && result.Location.Folder?.ToString() == disposition.ToString(), "cloud processing: empty title and explicit disposition " + disposition);
            check(outbox?.TopicRevision == result.Revision && outbox.ReviewToken is null,
                "cloud processing: no new Telegram action token for " + disposition);
        }
        var whitespaceTitle = await New(" \t\u00a0");
        var whitespaceAttempt = (await processing.TryClaimAsync(whitespaceTitle.Id, lease))!;
        check((await processing.PublishAsync(whitespaceAttempt, new("News.", "Replacement", PreparationDisposition.Inbox))) is
            { Title: "Replacement", Location.Folder: SystemFolder.Inbox }, "cloud processing: a valid generated title replaces whitespace");
        var preparedRaw = await New(null, final: "Already prepared.");
        check(await processing.TryClaimAsync(preparedRaw.Id, lease) is null, "cloud processing: prepared Raw Input is not implicitly regenerated");

        var retryTopic = await New(attachments: [attachment]);
        var failedAttempt = (await processing.TryClaimAsync(retryTopic.Id, lease))!;
        await processing.RecordFailureAsync(failedAttempt, ProcessingError.ModelUnavailable, false, TimeSpan.FromSeconds(5));
        var retry = (await processing.GetDiagnosticsAsync(retryTopic.Id))!;
        check(retry is { Stage: ProcessingStage.Retrying, AttemptId: null, LeaseUntilUtc: null, FailureCount: 1, Error: ProcessingError.ModelUnavailable }
            && retry.RetryAtUtc is not null && (await Read(retryTopic.Id)).Location.Folder == SystemFolder.AiProcessing,
            "cloud processing: recoverable failure retains location and durable retry time");
        var retrySignal = await (await workspace.ReadAsync()).GetAsync<CloudWorkSignal>("signal:prepare:" + retryTopic.Id.ToString("D"));
        check(retrySignal?.DueAtUtc == retry.RetryAtUtc && await processing.TryClaimAsync(retryTopic.Id, lease) is null,
            "cloud processing: future retry notification cannot cause premature claim");
        check(!(await processing.DiscoverEligibleAsync(100)).Contains(retryTopic.Id), "cloud processing: discovery excludes future retry");
        await Fenced(failedAttempt);
        check(await DiscoveredWhenDue(retryTopic.Id, retry.RetryAtUtc!.Value), "cloud processing: due retry is recoverable without queue delivery");
        var retryAttempt = await ClaimWhenDue(retryTopic.Id);
        check(retryAttempt.AttemptId != failedAttempt.AttemptId && (await processing.GetDiagnosticsAsync(retryTopic.Id))!.AttemptNumber == 2,
            "cloud processing: restart recovery issues fresh ownership");
        await processing.RecordFailureAsync(retryAttempt, ProcessingError.InvalidResult, true, TimeSpan.Zero);
        var terminal = await Read(retryTopic.Id);
        var terminalDiagnostic = (await processing.GetDiagnosticsAsync(retryTopic.Id))!;
        var terminalCompletion = await (await workspace.ReadAsync()).GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(retryAttempt.AttemptId));
        check(terminal.Location.Folder == SystemFolder.ParsingErrors && terminalDiagnostic is { Stage: ProcessingStage.Failed, FailureCount: 2, AttemptId: null, RetryAtUtc: null }
            && terminalCompletion?.FinalFolder == SystemFolder.ParsingErrors && terminalCompletion.TopicRevision == terminal.Revision && terminalCompletion.ReviewToken is null,
            "cloud processing: terminal failure atomically records diagnostics and completion");
        await Fenced(retryAttempt);
        var rejectedError = await SetAside(terminal, retryAttempt);
        terminal = await composition.MoveToFolderAsync(rejectedError.Id, rejectedError.Revision, SystemFolder.ParsingErrors);
        check((await processing.RetryAsync(terminal.Id, terminal.Revision)).Location.Folder == SystemFolder.RawInput, "cloud processing: explicit terminal retry returns to Raw Input");

        var expiredTopic = await New();
        var expired = (await processing.TryClaimAsync(expiredTopic.Id, TimeSpan.FromMilliseconds(1)))!;
        var deadline = (await processing.GetDiagnosticsAsync(expiredTopic.Id))!.LeaseUntilUtc!.Value;
        check(await DiscoveredWhenDue(expiredTopic.Id, deadline), "cloud processing: discovery recovers abandoned lease");
        await Fenced(expired);
        var recovered = await ClaimWhenDue(expiredTopic.Id);
        check(recovered.AttemptId != expired.AttemptId && (await processing.GetDiagnosticsAsync(expiredTopic.Id))!.AttemptNumber == 2,
            "cloud processing: expired lease cannot be revived by restart");
        await Fenced(expired);
        await processing.PublishAsync(recovered, new("Recovered news.", "Recovered headline", PreparationDisposition.Inbox));

        // Delay the real final HEAD request, not the worker's clock or a production bypass.
        // This proves the SERVER rejects writes that passed ownership validation before their lease expired.
        using (var delay = new DelayCommit())
        using (var http = new HttpClient(delay))
        {
            var options = new BlobClientOptions { Transport = new HttpClientTransport(http) };
            options.Retry.MaxRetries = 0;
            var delayedWorkspace = AzureWorkspace.FromConnectionString(connection, workspace.Name, "radiomanagertests", options);
            var delayedProcessing = new CloudProcessingService(delayedWorkspace);
            foreach (var operation in new[] { "stage", "publication", "title hold", "picture retention", "renewal", "cache-read" })
            {
                var topic = await New();
                var attempt = (await processing.TryClaimAsync(topic.Id, lease))!;
                await processing.SaveIntermediateAsync(attempt, PreparationStep.Extraction, hash, "{\"retained\":true}");
                await processing.RenewAsync(attempt, TimeSpan.FromSeconds(18));
                var beforeWork = await processing.GetDiagnosticsAsync(topic.Id);
                var beforeCommit = await workspace.ReadAsync();
                var beforeTopic = await Read(topic.Id);
                delay.Armed = true;
                await Throws<ProcessingOwnershipException>(() => operation switch
                {
                    "stage" => delayedProcessing.SaveIntermediateAsync(attempt, PreparationStep.Extraction, hash, "{\"mustNotPublish\":true}"),
                    "publication" => delayedProcessing.PublishAsync(attempt, new("Must not publish.", "Wrong title", PreparationDisposition.Review)),
                    "title hold" => delayedProcessing.PublishAsync(attempt, new("Must not be retained.", null, PreparationDisposition.Review)),
                    "picture retention" => delayedProcessing.RetainPictureAsync(attempt),
                    "renewal" => delayedProcessing.RenewAsync(attempt, lease),
                    _ => delayedProcessing.ReadIntermediateAsync(attempt, PreparationStep.Extraction, hash)
                });
                var afterCommit = await workspace.ReadAsync();
                var afterTopic = await Read(topic.Id);
                check(!delay.Armed && afterCommit.Generation == beforeCommit.Generation && await processing.GetDiagnosticsAsync(topic.Id) == beforeWork,
                    "cloud processing: server fences delayed " + operation + " commit, including receipt and renewed lease");
                check(afterTopic.Revision == beforeTopic.Revision && afterTopic.FinalContent == "" && afterTopic.Location.Folder == SystemFolder.AiProcessing
                    && await afterCommit.GetAsync<CloudCompletionRecord>(CloudRecords.CompletionKey(attempt.AttemptId)) is null
                    && await afterCommit.GetAsync<CloudWorkSignal>("signal:delivery:" + attempt.AttemptId.ToString("D")) is null,
                    "cloud processing: expired " + operation + " leaves topic and completion outbox unpublished");
                var successor = await ClaimWhenDue(topic.Id);
                check(await processing.ReadIntermediateAsync(successor, PreparationStep.Extraction, hash) == "{\"retained\":true}",
                    "cloud preparation: delayed " + operation + " cannot replace committed intermediate");
                await processing.PublishAsync(successor, new("Recovered after delayed commit.", "Recovered headline", PreparationDisposition.Inbox));
            }
        }

        await Throws<ArgumentOutOfRangeException>(() => processing.TryClaimAsync(Guid.NewGuid(), TimeSpan.Zero));
        await Throws<ArgumentOutOfRangeException>(() => processing.TryClaimAsync(Guid.NewGuid(), TimeSpan.FromHours(1).Add(TimeSpan.FromMilliseconds(1))));
        await Throws<ArgumentOutOfRangeException>(() => processing.ReportProgressAsync(recovered, ProcessingStage.Completed));
        await Throws<ArgumentOutOfRangeException>(() => processing.RecordFailureAsync(recovered, (ProcessingError)999, true, TimeSpan.Zero));
        await Throws<ArgumentException>(() => processing.SaveIntermediateAsync(recovered, PreparationStep.Extraction, "bad", "{}"));
        await Throws<ArgumentException>(() => processing.RecordRetrievalDiagnosticAsync(recovered, new("raw-provider-text", false, false, false, 0)));
        await Throws<ArgumentException>(() => processing.PublishAsync(recovered, new(" ", null, PreparationDisposition.Inbox)));
        check(true, "cloud processing: closed vocabularies, lease bounds and intermediate envelope validation");

        async Task<Topic> SetAside(Topic filed, ProcessingAttempt attempt)
        {
            var from = filed.Location.Folder!.Value;
            var before = (await composition.GetFolderOverviewAsync(null)).Counts;
            var diagnostic = await processing.GetDiagnosticsAsync(filed.Id);
            var completionKey = CloudRecords.CompletionKey(attempt.AttemptId);
            var decision = await (await workspace.ReadAsync()).GetAsync<CloudCompletionRecord>(completionKey);
            await composition.MoveToFolderAsync(filed.Id, filed.Revision, SystemFolder.Rejected);
            var after = await composition.GetFolderOverviewAsync(SystemFolder.Rejected);
            var saved = after.SelectedTopics.Single(t => t.Id == filed.Id);
            await using var bytes = await pictureTopics.OpenAttachmentAsync(saved.Id, attachment.Id);
            using var copy = new MemoryStream(); await bytes.CopyToAsync(copy);
            check(after.Counts.GetValueOrDefault(from) == before[from] - 1 && after.Counts[SystemFolder.Rejected] == before.GetValueOrDefault(SystemFolder.Rejected) + 1 &&
                saved.Location.Folder == SystemFolder.Rejected && saved.Title == filed.Title && saved.OriginalContent == filed.OriginalContent &&
                saved.FinalContent == filed.FinalContent && saved.Marker == filed.Marker && saved.Attachments.SequenceEqual(filed.Attachments) && copy.ToArray().SequenceEqual(voice),
                $"manual filing from {from} to Rejected updates both counts and preserves the story and its physical original");
            var snapshot = await workspace.ReadAsync();
            check(await processing.GetDiagnosticsAsync(saved.Id) == diagnostic && await snapshot.GetAsync<CloudCompletionRecord>(completionKey) == decision &&
                !snapshot.Keys($"signal:prepare:{saved.Id:D}").Any() && await processing.TryClaimAsync(saved.Id, lease) is null,
                $"moving from {from} to Rejected neither changes the recorded processing decision nor retries preparation");
            return saved;
        }

        async Task<Topic> New(string? title = null, IReadOnlyList<AttachmentInfo>? attachments = null, string final = "")
        {
            var id = Guid.NewGuid();
            var topic = new Topic(id, "Original lead\nhttps://example.org/news", title, final, "sender/channel", "cloud-processing:" + id.ToString("D"),
                1, new(SystemFolder.RawInput, null, null), attachments ?? []);
            return await workspace.MutateAsync((tx, _) => { CloudRecords.SetTopic(tx, topic); CloudRecords.Signal(tx, "prepare", id.ToString("D")); return Task.FromResult(topic); });
        }
        async Task<Topic> Read(Guid id) => await CloudRecords.TopicAsync(await workspace.ReadAsync(), id) ?? throw new InvalidOperationException("Missing test topic.");
        async Task<bool> DiscoveredWhenDue(Guid id, DateTime deadline)
        {
            // A prior read's HTTP Date does not prove that the discovery scan itself saw eligibility.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = timeout.Token;
            try
            {
                while ((await workspace.ReadAsync(ct)).UtcNowLowerBound <= deadline || !(await processing.DiscoverEligibleAsync(100, ct)).Contains(id))
                    await Task.Delay(100, ct);
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        }
        async Task<ProcessingAttempt> ClaimWhenDue(Guid id)
        {
            // Each response has its own conservative Date bound. A prior discovery may be
            // eligible while the next freshly rounded response still safely refuses takeover.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var restarted = new CloudProcessingService(workspace);
            while (true)
            {
                if (await restarted.TryClaimAsync(id, lease, timeout.Token) is { } attempt) return attempt;
                await Task.Delay(100, timeout.Token);
            }
        }
        async Task Fenced(ProcessingAttempt attempt)
        {
            await Throws<ProcessingOwnershipException>(() => processing.PublishAsync(attempt, new("Stale write.", "Wrong title", PreparationDisposition.Duplicates)));
            await Throws<ProcessingOwnershipException>(() => processing.RenewAsync(attempt, lease));
            await Throws<ProcessingOwnershipException>(() => processing.ReportProgressAsync(attempt, ProcessingStage.Preparing));
            await Throws<ProcessingOwnershipException>(() => processing.RecordFailureAsync(attempt, ProcessingError.UnexpectedFailure, false, TimeSpan.Zero));
            await Throws<ProcessingOwnershipException>(() => processing.RecordFailureAsync(attempt, ProcessingError.UnexpectedFailure, true, TimeSpan.Zero));
            await Throws<ProcessingOwnershipException>(() => processing.SaveIntermediateAsync(attempt, PreparationStep.Extraction, hash, "{}"));
            await Throws<ProcessingOwnershipException>(() => processing.ReadIntermediateAsync(attempt, PreparationStep.Extraction, hash));
            await Throws<ProcessingOwnershipException>(() => processing.RecordPreparationDiagnosticAsync(attempt, PreparationStep.Extraction, PreparationDiagnosticCode.Validated));
            await Throws<ProcessingOwnershipException>(() => processing.RecordRetrievalDiagnosticAsync(attempt, retrieval));
        }
        async Task Throws<T>(Func<Task> action) where T : Exception
        {
            try { await action(); }
            catch (T) { return; }
            check(false, "cloud processing: expected " + typeof(T).Name);
            throw new InvalidOperationException("Expected " + typeof(T).Name);
        }
    }

    private sealed class DelayCommit : DelegatingHandler
    {
        public bool Armed { get; set; }
        public DelayCommit() : base(new HttpClientHandler { AllowAutoRedirect = false }) { }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Armed && request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith("/head.json", StringComparison.Ordinal)
                && request.RequestUri.Query == "" && request.Headers.Contains("x-ms-lease-id"))
            {
                Armed = false;
                await Task.Delay(TimeSpan.FromSeconds(20), ct);
            }
            return await base.SendAsync(request, ct);
        }
    }
}
