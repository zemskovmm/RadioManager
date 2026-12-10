using System.Text.Json;
using System.Text.Json.Nodes;
using RadioManager.Backend;
using RadioManager.Storage;
using RadioManager.Telegram;

public static class HistoricalNewsDateTests
{
    public static async Task RunAsync(AzureWorkspace source, AzureWorkspace target, Action<bool, string> check)
    {
        var snapshotTime = new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc);
        var older = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        var newer = older.AddDays(1);
        // IDs run opposite to the two known dates. Missing and null are distinct archive shapes.
        var ids = Enumerable.Range(1, 12).Select(i => Guid.Parse($"00000000-0000-0000-0000-{i:D12}")).ToArray();
        await source.MutateAsync((tx, _) =>
        {
            void Add(int message, long? newsDate = null, bool explicitNull = false, bool telegram = true,
                bool directSubmission = false, int? payloadMessage = null, int receiptSender = 71, bool malformedOrigin = false,
                bool inlineFallback = false, SystemFolder folder = SystemFolder.Inbox)
            {
                var id = ids[message - 1];
                var delivery = $"telegram:71:{message}";
                var sourceKey = $"telegram-source:901:71:{message}";
                var row = new CloudTopicRecord(id, "Original", "Headline", "Notes", "Presenter", telegram ? delivery : null, 7, []);
                var raw = JsonSerializer.SerializeToNode(row)!.AsObject();
                if (inlineFallback) raw["NewsDateUtc"] = snapshotTime;
                else if (explicitNull) raw["NewsDateUtc"] = null; else raw.Remove("NewsDateUtc");
                tx.Set(CloudRecords.TopicKey(id), raw);
                tx.Set(CloudRecords.LocationKey(id), new CloudLocationRecord(id, folder, null, null));
                if (!telegram) return;
                var payload = JsonSerializer.Serialize(new { message = new { chat = new { id = 71 },
                    from = new { id = 71, is_bot = false, first_name = "Presenter", username = "nightdesk" }, message_id = payloadMessage ?? message, date = newsDate } });
                tx.Set("source:" + CloudTelegramRecords.Hash(delivery), new CloudSourceRecord(delivery, id));
                var originKey = CloudTelegramRecords.OriginKey(delivery);
                if (malformedOrigin) tx.Set(originKey, new { SourceUniqueId = delivery, BotId = "unavailable" });
                else tx.Set(originKey, new CloudTelegramOrigin(delivery, 901, 71, message, 71, "Fixture"));
                // Some migrated source records were stamped with the migration snapshot, not intake time.
                tx.Set(sourceKey, new CloudTelegramSource(sourceKey, 901, 71, message, receiptSender, "Fixture", payload,
                    CloudTelegramRecords.Hash(payload), "fixture", snapshotTime) { TopicId = id, State = "Done", Outcome = "persisted", DirectSubmission = directSubmission });
            }
            Add(1, older.ToUnixTimeSeconds());
            Add(2, newer.ToUnixTimeSeconds(), explicitNull: true);
            Add(3); // No message date: a migration snapshot is not the news date.
            Add(4, newer.ToUnixTimeSeconds(), payloadMessage: 99);
            Add(5, telegram: false);
            Add(6, directSubmission: true); // Even a native worker claim is not the news date.
            Add(7, newer.ToUnixTimeSeconds(), receiptSender: 72);
            Add(8, newer.ToUnixTimeSeconds(), malformedOrigin: true);
            Add(9, older.ToUnixTimeSeconds(), inlineFallback: true);
            Add(10, inlineFallback: true);
            Add(11, newer.ToUnixTimeSeconds(), inlineFallback: true, folder: SystemFolder.Review);
            Add(12, inlineFallback: true, folder: SystemFolder.Review);
            return Task.FromResult(true);
        });
        using var archive = new MemoryStream();
        await CloudBackup.ExportAsync(source, archive);
        archive.Position = 0;
        await CloudBackup.RestoreAsync(target, archive);
        var before = (await target.ReadAsync()).Generation;
        var inbox = await new CloudCompositionService(target).GetFolderAsync(SystemFolder.Inbox);
        var byId = inbox.ToDictionary(t => t.Id);
        check(byId[ids[0]].SenderLabel == "@nightdesk" && ids[6..8].All(id => byId[id].SenderLabel is null),
            "incomplete or conflicting origin/source evidence omits the byline name without hiding restored stories");
        check(byId[ids[0]].NewsDateUtc == older.UtcDateTime && byId[ids[1]].NewsDateUtc == newer.UtcDateTime,
            "missing and explicitly null Topic dates recover the original Telegram dates after restore");
        check(ids[2..8].All(id => byId[id].NewsDateUtc is null),
            "an unknown historical date never becomes migration time, worker-claim time or a different Telegram message's date");
        var service = new CloudTopicService(target);
        var wipDates = new DateTime?[] { older.UtcDateTime, null, newer.UtcDateTime, null };
        var restored = await Task.WhenAll(ids[8..].Select(id => service.GetAsync(id)));
        check(restored.Select(t => t!.NewsDateUtc).SequenceEqual(wipDates),
            "non-null WIP Telegram inline dates require the retained message date both in Inbox and in Review");
        check(restored.All(t => t!.SenderLabel == "@nightdesk"),
            "the same retained sender is shown in Review and Inbox, even when the news date is unknown");
        check(inbox.Select(t => t.Id).SequenceEqual(new[] { ids[1], ids[0], ids[8] }.Concat(ids[2..8]).Append(ids[9])) &&
            inbox.All(t => t.Revision == 7) && (await target.ReadAsync()).Generation == before,
            "historical Inbox dates order known stories first with a stable undated tail and no read-time writes");
        foreach (var (story, expected) in restored.Zip(wipDates))
        {
            var edit = await service.SaveAsync(story!.Id, new(story.Revision, story.OriginalContent, "Edited headline", story.FinalContent));
            var snapshot = await target.ReadAsync();
            var row = (await snapshot.GetAsync<JsonObject>(CloudRecords.TopicKey(story.Id)))!;
            var stored = await snapshot.GetAsync<JsonObject>($"news-date:{story.Id:D}");
            check(!row.ContainsKey("NewsDateUtc") && edit.NewsDateUtc == expected && (await service.GetAsync(story.Id))!.NewsDateUtc == expected &&
                (expected is null ? stored is null : stored?["NewsDateUtc"]?.GetValue<DateTime>() == expected),
                $"ordinary {story.Location.Folder} edit strips the WIP inline field and persists only a verified date (expected {expected:O})");
        }
    }

    public static async Task TestWritableArchiveAsync(Func<Task<AzureWorkspace>> empty, Action<bool, string> check)
    {
        var wip = await empty();
        var old = Guid.NewGuid(); var oldDate = new DateTime(2023, 5, 6, 12, 0, 0, DateTimeKind.Utc);
        await wip.MutateAsync((tx, _) =>
        {
            var inline = JsonSerializer.SerializeToNode(new CloudTopicRecord(old, "Original", "Title", "Notes", "Fixture", null, 2, []))!.AsObject();
            inline["NewsDateUtc"] = oldDate;
            tx.Set(CloudRecords.TopicKey(old), inline);
            tx.Set(CloudRecords.LocationKey(old), new CloudLocationRecord(old, SystemFolder.Inbox, null, null));
            return Task.FromResult(true);
        });
        using var wipArchive = new MemoryStream(); await CloudBackup.ExportAsync(wip, wipArchive); wipArchive.Position = 0;
        var source = await empty(); await CloudBackup.RestoreAsync(source, wipArchive); var topics = new CloudTopicService(source);
        var before = (await source.ReadAsync()).Generation;
        var legacy = (await topics.GetAsync(old))!;
        check(legacy.NewsDateUtc == oldDate && (await source.ReadAsync()).Generation == before, "WIP inline date remains readable without migration-on-read");
        await topics.SaveAsync(old, new(legacy.Revision, legacy.OriginalContent, "Edited headline", legacy.FinalContent));
        var fresh = (await topics.CreateAsync(new("Fresh original", "Fresh", "Notes", "Fixture"))).Topic;
        var snapshot = await source.ReadAsync();
        var predecessorFields = new[] { "Id", "OriginalContent", "Title", "FinalContent", "Source", "SourceUniqueId", "Revision", "Attachments" };
        foreach (var id in new[] { old, fresh.Id })
        {
            var row = (await snapshot.GetAsync<JsonObject>(CloudRecords.TopicKey(id)))!;
            check(row.Select(p => p.Key).ToHashSet().SetEquals(predecessorFields), $"{(id == old ? "edited WIP" : "new")} Topic retains the exact strict predecessor field set");
        }
        async Task<WorkspaceArchiveEntry[]> Dates()
        {
            using var stream = new MemoryStream(); await CloudBackup.ExportAsync(source, stream); stream.Position = 0;
            await using var package = await WorkspaceArchive.OpenAsync(stream);
            return package.Manifest.Records.Where(r => r.Key!.StartsWith("news-date:", StringComparison.Ordinal)).ToArray();
        }
        var versions = await Dates();
        await topics.SaveAsync(fresh.Id, new(fresh.Revision, fresh.OriginalContent, "Renamed", fresh.FinalContent));
        var after = await Dates();
        check(versions.Length == 2 && versions.SequenceEqual(after) && (await topics.GetAsync(old))!.NewsDateUtc == oldDate &&
            fresh.NewsDateUtc is not null && (await topics.GetAsync(fresh.Id))!.NewsDateUtc == fresh.NewsDateUtc,
            "one separately versioned date survives each Topic edit without a needless immutable rewrite");

        var target = await empty(); var wrongId = Guid.NewGuid();
        foreach (var (reason, keyId, payloadId, date) in new[] { ("identity mismatch", old, fresh.Id, oldDate), ("orphan", wrongId, wrongId, oldDate),
            ("non-UTC", old, old, DateTime.SpecifyKind(oldDate, DateTimeKind.Unspecified)) })
        {
            await source.MutateAsync((tx, _) => { tx.Set($"news-date:{keyId:D}", new { TopicId = payloadId, NewsDateUtc = date }); return Task.FromResult(true); });
            using var bad = new MemoryStream(); await source.ExportArchiveAsync(bad); bad.Position = 0;
            try { await CloudBackup.RestoreAsync(target, bad); throw new Exception("Invalid news date accepted by restore"); }
            catch (InvalidDataException) { }
            var rejected = await target.ReadAsync();
            check(rejected.Generation == 0 && !rejected.Keys().Any(), $"{reason}: news date rejected before restore activation");
            await source.MutateAsync((tx, _) => { tx.Delete($"news-date:{keyId:D}"); return Task.FromResult(true); });
        }
    }
}
