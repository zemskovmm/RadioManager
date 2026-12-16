# Radio Manager

A shared workspace for preparing a weekly radio/video programme. Product requirements live in [.idd/intent/](.idd/intent/INDEX.md); implementation constraints live in [.idd/engineering/](.idd/engineering/INDEX.md). This README is a descriptive operator and contributor guide, not another requirements owner.

The application uses **Azure Storage only**, including local operation: immutable Table record versions, private Blob originals/content and a leased commit manifest, with Queue notifications for durable work. The shared C# backend supports Topic intake, editing, episodes, ordered composition, preparation and search. Blazor provides the secured presenter console; Telegram provides approved news intake. Bounded Cloud commands process work and reconcile unfinished work. Derived vectors live in Storage and are rebuildable; text retrieval remains available when embeddings are unavailable.

The repository contains implementation, qualification tools, [editable diagrams](#diagrams-and-provenance) and preserved original reference material. Nothing in this guide establishes deployment, live provider availability or a completed user journey.

## Publish a version

In the [original repository](https://github.com/zemskovmm/RadioManager), open a **draft** to keep work in progress. A ready PR into `main` from a human writer on a branch of this repository merges automatically when GitHub permits it. No human approval is required. Forks, bots and drafts do not auto-merge. Resolve conflicts or open conversations before merging.

Each merge into `main` starts [Publish Next Version](https://github.com/zemskovmm/RadioManager/actions/workflows/publish.yml) for that exact commit. It reserves a patch version and runs isolated qualification before updating production. Trusted writers can still publish manually:

- **Browser:** open [Actions → Publish Next Version](https://github.com/zemskovmm/RadioManager/actions/workflows/publish.yml) → **Run workflow**, leave `main` selected, choose `patch` (default), `minor` or `major`, then **Run workflow**. The first version is `v0.1.0`. Subsequent versions increment the highest stable tag, not the most recent commit or Release.
- **Git:** on the exact commit already in `main` history that you want to ship, use a new, higher stable version. For example:

  ```sh
  git tag v1.2.3
  git push origin v1.2.3
  ```

A tag reserves a version; the [GitHub Release](https://github.com/zemskovmm/RadioManager/releases) records a verified deployment. If a tagged run fails, open [Deploy Existing Version](https://github.com/zemskovmm/RadioManager/actions/workflows/deploy-existing.yml) on `main`, enter **that same tag**, leave rollback off, and run it. Do not move the tag or bump again to retry. See [owner setup and recovery](infra/README.md#production-releases) before restoring an older version.

## Local Aspire AppHost

The [Aspire AppHost](src/RadioManager.AppHost/Program.cs) launches only the Web console and Telegram webhook, over direct TLS. It needs an initialized Azure Storage workspace, a non-interactive Azure identity with access to that workspace and its key ring, Google and Telegram admission settings, and a matching certificate and public HTTPS origin. It does not provision resources, register a webhook or run queue consumers. See the AppHost source for the required `RM_HOST_` inputs. Use the bounded Cloud jobs to process accepted work.

For a pinned local SDK and build:

```sh
./tools/setup-dotnet.sh
export DOTNET_ROOT="$PWD/.local/dotnet"
export PATH="$DOTNET_ROOT:$PATH"
dotnet restore RadioManager.slnx --locked-mode
dotnet build RadioManager.slnx --no-restore
```

After setting the AppHost inputs privately, start it with `dotnet run --project src/RadioManager.AppHost --no-build` from the repository root. Keep credentials out of arguments, Git, image layers and shared diagnostics. Follow [infra/README.md](infra/README.md) for the separate Container Apps template/runtime contract and workspace initialization. Those are operator instructions, not deployment evidence.

## Secured Web host

The [Web host](src/RadioManager.Web/) uses server-interactive Blazor and ASP.NET Core Google OAuth. Only an authenticated Google user-info response with a subject, verified email and an approved team email can establish a session. Browser-supplied identity is not authority. There is no public registration or production test-login switch. Application routes and Blazor connections require approved-user access.

Configure the Google redirect URI as the exact public HTTPS origin plus `/signin-google`. Remote browsers need a reachable trusted HTTPS origin and WebSocket support. Local binding and TLS settings are configured through the AppHost; managed HTTPS ingress settings belong to the infrastructure guide. Do not log OAuth callback queries or credentials through proxies/APM.

Web readiness reads an initialized committed workspace. Provisioning resources alone does not initialize it. The Blob-backed data-protection key ring must survive restart and be protected with the workspace backups; data-only recovery is not authentication recovery. See the [startup/readiness code](src/RadioManager.Web/StorageReadiness.cs) and [cloud hosting configuration](src/RadioManager.Web/CloudHosting.cs).

Cookies are HTTPS-only, HttpOnly and host-only, with an eight-hour absolute lifetime. Active circuits recheck identity/expiry; sign-out uses an antiforgery-protected POST and local return paths. Close other open tabs after signing out. Sign-out does not revoke Google consent.

**Settings → Team access:** Any approved web member can add or remove a Google email or a numeric Telegram user ID and internal name. Add both entries to authorize both channels. A Telegram username or group chat ID is not a user ID. At least one web member remains. Changes persist without restart; Google OAuth client/consent settings are managed separately in Google Cloud.

## Presenter console

To write a story without Telegram, open **Inbox → New story**. Enter a title, add any Markdown text, then choose **Save**. The story goes straight to Inbox without AI preparation. **Cancel** leaves no card behind.

In **Inbox**, select a saved story and use **Add to current episode** next to **Save**. You can rename an Inbox or current-episode story, but you cannot save a blank title there. Save or discard a draft before moving the story.

If preparation cannot produce a faithful title, the story stays in **Processing** with its originals and prepared text. It is not marked ready. Only this folder shows **Regenerate lead text and title**: it clears both fields, including a manual title, and retries from the originals. To regenerate text without clearing a saved title, use the separate command in **Topic actions** outside Processing.

The sidebar shows **Raw Input**, **Processing** and **Inbox** by default. **More folders** reveals Review, Duplicates, Parsing Errors and Rejected. Each folder shows its count, including zero. The **Current episode** row always stays visible; expand **Episodes** to see historical episodes, newest first. Hiding either list does not close the open story or discard edits. Browsing an empty folder or the virtual current episode creates no records.

**After a broadcast:** Mark the episode aired and save it, then choose **Generate report for aired episode**, or reopen an aired episode and choose **Generate news report**. Each bullet uses the saved title in programme order, with that story’s public article links: submitted sources first, then additional citations, without repeats. Stories with no public link still appear. Use the publisher’s public article address: the report does not open links, strip private parameters or guess replacements. **Copy report** copies the list, not story summaries or presenter notes. Nothing is sent or published. Shared opening and closing text remains in **Settings → News report text** for separate use.

Historical episodes use the same saved titles; there is no separate title approval. If a story has no saved title, the message identifies its position in the episode. Save the missing title and generate the report again. Generating a report never edits the stories or produces a partial list.

Select a card to open its current Topic in place. Cards derive their excerpt from prepared content (or original text before preparation), use “Untitled” when needed, and show source and attachment counts. Manual Title, Markdown FinalContent and collapsed OriginalContent correction save through the same revision/location-protected backend API. Saving does not start AI or decide duplicates. Fields in Processing are read-only. Unsaved edits disable location/card changes and Refresh until Save or explicit Discard; loading/saving disables edits, and obsolete asynchronous loads cannot replace a newer view. Conflict and uncertain-save messages preserve the draft for copying and explain how to reload.

**Read and mark cards:** In every workspace folder, cards show their place starting at **1**, the news date without the year, and the sender’s short name when known. The numbers follow the visible order; they are not story IDs. Use the **three dots** in the upper-right corner of any folder or episode card to choose one of seven rainbow colors or clear its marker. The tint follows the story when it moves or preparation finishes.

**Arrange stories:** In Inbox or any episode, drag the six-dot handle on the left of a card to the blue insertion line. Press Escape to cancel, or focus the handle and use the arrow keys to reorder without dragging. Reordering leaves the open story selected. On an episode card, the tray button just below the document icon returns that story to Inbox without deleting it.

**Set a story aside:** From Inbox, Duplicates or Parsing Errors, open the selected story’s **Topic actions → Move to Rejected**. This keeps the original story and attachments without retrying preparation or marking it as a duplicate. Find it again under **More folders → Rejected**.

**Check a duplicate:** In Review, open **Possible duplicate of** to compare the original in another tab without losing your edits or deciding the review. In Duplicates, **Duplicate of** opens the linked story even if it has moved. When there are several candidates, **Reject as duplicate** lets you choose which one. If an older item has no recorded match, use **Link original story** rather than relying on a guess.

Markdown controls append headings, emphasis, bullet/numbered lists, quotes and links. Preview supports this deliberately small subset, encodes raw HTML and permits only absolute HTTP(S) links without embedded credentials. It does not interpret arbitrary HTML, execute scripts or load Markdown images. External links use a new tab with opener isolation. Original PNG/JPEG/GIF/WebP and supported audio files render in context; other types, including HTML/SVG, are forced to download as generic binary. All files are resolved by Topic/attachment identity through `ITopicService.OpenAttachmentAsync` behind the approved-user policy, with no-store/nosniff and no static attachment-directory serving. Filenames are display metadata; download names are generated safely. Actual processing stage/attempt/error summaries and expandable closed-code workflow diagnostics are read from the committed Azure Storage workspace, with no raw model results/provider errors exposed.

The console offers selected-topic movement, Review decisions, retry, stop and explicit regeneration through the shared backend. Unsaved drafts block these actions; stale or unconfirmed operations require refresh. Episode controls create an empty current episode, edit its date and theme, toggle its aired flag, reorder topics and return topics to Inbox; the same composition controls work in historical episodes. Browsing alone leaves the current slot virtual. First airing opens a new virtual slot, and historical flag changes never promote an episode. An untouched blank theme preserves null, while explicitly clearing it saves an empty string. Episode and topic drafts block navigation and conflicting actions; stale writes retain the draft for recovery. Telegram submissions enter through the Web webhook described below. Local presentation is desktop-focused; mobile behavior and very large feed/history performance remain unverified.

## Backend and storage

[AzureWorkspace](src/RadioManager.Storage/AzureWorkspace.cs) publishes immutable typed records and large content through one conditional Blob commit manifest. Related entities are read from one committed snapshot. Table, Blob and Queue writes are not intrinsically one transaction; the server-enforced commit lease and manifest define publication. Queue messages are notifications, while accepted work remains durable independently.

The [service contracts](src/RadioManager.Backend/ServiceContracts.cs) are implemented by `CloudTopicService`, `CloudEpisodeService`, `CloudCompositionService` and `CloudProcessingService`, all composed over the same workspace. The [Cloud host](src/RadioManager.Cloud/CloudConsole.cs) and [Web host](src/RadioManager.Web/CloudHosting.cs) show actual composition and private runtime configuration.

- Intake preserves original content, source identity and physical attachments. Nonempty delivery IDs enforce uniqueness; replay does not add originals to an already committed Topic. Attachment display names and remote paths do not select storage paths. Reads check Topic/attachment ownership and content integrity.
- Editorial saves require the observed revision. Processing is read-only; Inbox/current-episode titles cannot be blank. Saving retains location and originals and does not start generation or notify Telegram. Conflicts preserve the caller's draft for explicit resolution.
- Current episode identity is separate from the aired flag. Viewing a virtual current episode creates no record. Explicit creation and first append are guarded by the observed generation; marking current aired makes that identity historical and advances the current slot. Historical flag changes do not promote an episode.
- Composition moves and reorders validate observed revisions, membership and currentness. Reordering contains every member exactly once. Moves out of Processing fence its attempt. An uncertain commit requires a reread rather than blindly replaying a stale action.
- Processing claims use durable attempts, leases, bounded retries and reconciliation. Expired, cancelled or superseded attempts cannot publish. `RegenerateAsync` preserves a saved title; the Processing action `RegenerateTextAndTitleAsync` clears both generated fields under revision protection. Progress is technical diagnostics, not another editorial status.

Originals are immutable private Blobs. Retain staged bytes after uncertain publication; age alone is not a safe deletion criterion. Backups include authoritative records and every referenced original with identity/content/hash validation. See [Storage recovery](infra/README.md#storage-backup-and-recovery) for the operator boundary. Restores do not overwrite team-access grants or revocations.

### Text-news preparation

For a readable submitted URL, preparation uses the publisher's headline, description and article text, not the sender's caption, as the evidence for the story. It generates a news headline and up to two sentences with concrete details. If a model stage fails, it uses an attributed excerpt and links to the submitted source instead of labelling the submission unconfirmed. Reporting what a page says is not independent verification. If no submitted article can be read, the original is preserved; a note without sufficient evidence can still be marked unconfirmed.

The Agent Framework graph retains separate acquisition, optional voice transcription, bounded research, extraction, missing-headline, editorial, fidelity and similarity responsibilities. Originals, nonblank human titles, authorization and cancellation safeguards remain intact. A failed similarity assessment sends a titled story to Review. Keep factual qualifications such as “may” in the headline and reporting caveats in the body. When prepared material has no usable title evidence, keep the story in Processing rather than inventing a title.

The bounded Cloud work command supplies `AzureNewsResearch` using its existing model endpoint/key/deployment. This makes one best-effort Responses request with the hosted `web_search` tool, `store:false`, no SDK retries, a 20-second deadline, 2,048 output tokens, low reasoning/search context and at most one hosted-tool call. Unsupported deployments, policy blocks, throttling, deadlines, incomplete responses or missing usable citations return research-unavailable, not a publication veto. Library callers can supply another `INewsResearch`; omitting it explicitly leaves research unavailable. Search receives only bounded lead text or usable voice transcription, never sender/account metadata or credentials.

Azure's hosted search is separately metered and uses Bing's data terms outside Azure compliance/geographic boundaries. **One tool call can bill multiple search requests**; consult `tool_usage.web_search.num_requests`, not the number of output items. `store:false` does not eliminate all provider retention or abuse monitoring. No separate Bing resource/key or cloud app hosting is provisioned by this feature. See [Azure web search](https://learn.microsoft.com/en-us/azure/foundry/openai/how-to/web-search), [pricing](https://www.microsoft.com/en-us/bing/apis/grounding-pricing) and [use/display terms](https://www.microsoft.com/en-us/bing/apis/grounding-legal-enterprise).

Hosted search is fallible derived material, not independent proof of truth. Its usable two-sentence output is retained verbatim, with all supplied source citations and any supplied Bing search reference. Those reference links are **not crawled or scraped**; explicit submitted links and eligible non-Bing research sources still use the existing public-address acquisition protections. If hosted material is unusable, the workflow uses the original-only fallback rather than rewriting it or inventing references. No image is fabricated to fill an empty optional field. Human editorial judgment remains necessary.

Changed model/prompt/research/source/reference identities invalidate incompatible cached preparation stages. A successful controlled fixture proves orchestration, not factual accuracy.

### Attached pictures

Attached pictures are for presenters to view. Preparation uses written lead text, captions or article links without interpreting the image or reusing historical image analysis. A picture-only Topic stays editable in Raw Input with its original, without an invented story, automatic retry or ready reply. Add text, save and explicitly request preparation on that same Topic. Optional voice transcription works independently. No image model is required for preparation.

### Optional original-voice transcription

Transcription is **disabled by default** and never inferred from the chat deployment. Privately set `RADIOMANAGER_VOICE_ENABLED=true`, `RADIOMANAGER_VOICE_ENDPOINT` (the full HTTPS `.../audio/transcriptions` URL), `RADIOMANAGER_VOICE_KEY`, `RADIOMANAGER_VOICE_MODEL` and `RADIOMANAGER_VOICE_FFMPEG` (absolute path to an existing operator-managed FFmpeg executable). No speech model, executable or account is downloaded/provisioned. Enabled incomplete/invalid configuration fails closed at startup. Omitted/`false` preserves `TranscriptionUnavailable` intervention. For local launch configuration, follow the AppHost contract linked above. Enabling a normal worker allows processing queued originals. Library callers pass `voiceCapability: new VoicePreparationOptions(endpoint, key, model, ffmpegPath)` and dispose `TextPreparationService`; an optional caller-owned `voiceTransport` is available for controlled checks. Default HTTP transport is service-owned and disposed on shutdown.

The narrow adapter follows the primary [OpenAI transcription API reference](https://developers.openai.com/api/reference/resources/audio/subresources/transcriptions/methods/create): multipart POST with bearer authentication, `file`, `model` and `response_format=json`. It sends an in-memory, decoded mono 16 kHz PCM16 WAV with a generated filename. The configured route/model must explicitly support this protocol; compatibility is not established by a model name. There is no translation request, chat wrapping call, provider discovery, redirect, proxy, cookie, or automatic SDK retry. Operator-supplied FFmpeg must be appropriately licensed/maintained for the local deployment; [FFmpeg documentation](https://ffmpeg.org/ffmpeg.html) describes decoding and [protocol allowlists](https://ffmpeg.org/ffmpeg-protocols.html).

Deterministic acquisition opens originals through Topic/attachment ownership, reads actual bytes and validates authoritative length/SHA-256 every attempt. Supported retained containers are **RIFF/WAV, Ogg/Opus, MP3 and MP4/M4A audio** (including Telegram's retained Ogg/Opus voice); actual headers and a successful full FFmpeg decode select support, not supplied filenames/MIME. WAV container length and Ogg page boundaries/end-of-stream are additionally checked. Unrecognized containers, absent audio, corruption, truncated WAV/Ogg and decode errors fail closed. Decoder availability/codec support depends on the configured executable. Single-audio-track MP4/M4A is decoded through an owner-private temporary file to support indexed recordings requiring backward seeks; fragmented and ordinary indexed AAC fixtures are exercised. Multitrack audio and chained Ogg are rejected. No implicit transcoder fallback or original rewrite occurs. WebM and non-Opus Ogg are unsupported by this adapter. Physical originals and their metadata remain unchanged.

Limits are **two voice originals**, **8 MiB combined encoded bytes**, **120 seconds per decoded recording**, **1,920,000 mono samples / 3,840,000 decoded PCM bytes per recording**, **15 seconds per decoder subprocess**, **16 MiB maximum individual FFmpeg allocation**, one decode/output thread and bounded 16 KiB discarded stderr. Output is counted to EOF; recordings exceeding duration/output limits are rejected, never silently truncated. WAV/Ogg/MP3 source bytes pass through stdin and decoded bytes through stdout. MP4/M4A uses a generated temporary directory/file with Unix modes 0700/0600, deleted in cleanup after process exit. Fixed safe argument lists contain neither source text/media nor credentials; only the generated local filename is passed for MP4. The child environment is cleared. Explicit demuxer/protocol allowlists prevent network access; MOV external tracks and absolute aliases are disabled. Cancellation, ownership loss, deadlines and exceeded pipe limits terminate the process tree and reap the decoder. These limits bound individual allocations/output/time rather than promising a hard total operating-system memory quota. macOS arm64 with the existing FFmpeg installation is tested; Linux/Windows decoder runtime support is unverified.

A separate `TranscribeOriginalVoice` Agent Framework executor owns the inspectable `Transcription` responsibility, using deterministic recognition transport directly. Provider calls use the existing 45-second default model deadline and at most two explicit attempts, with existing configurable upper bounds. The finite request contains at most 3,840,044 WAV bytes plus bounded model/multipart headers (256 model characters, 4,096 key characters and a 2,048-character endpoint URL); responses are streamed with a **64 KiB** limit, JSON depth 16, recursive duplicate-property rejection, nonempty usable `text` and **16,000 transcript characters** per recording. The combined retained transcription envelope is limited to 65,536 characters and source context to 192,000 characters. Empty/malformed/excessive results use `InvalidResult`; missing/unsupported/corrupt media, decoder resource/deadline limits and permanent provider rejection have distinct `VoiceMissing`, `VoiceUnsupported`, `VoiceInvalid`, `VoiceDecodeLimit` and `TranscriptionRejected` closed intervention errors. HTTP 429/5xx, transport failures and provider timeouts use bounded retryable `ModelUnavailable`. No raw provider error, transcript, media or credential enters diagnostic logs.

Validated transcripts are private `PreparationStages.Transcription` intermediates with attachment IDs, hashes, detected container, decoded PCM hash, sample count (duration = samples / 16,000), provider/model identity, `fallible-transcription-v1` and a generation identity. Bounded original provider JSON is retained, including recognition uncertainty/log-probability metadata where returned. Reuse rereads/decodes originals and validates the retained contract, generation, provenance, result bounds and text/provider metadata agreement under current ownership. Configuration, media and contract changes invalidate upstream dependencies; actual retained transcript/provenance enters `voice:<attachment>:<material-hash>` source identities and extraction/headline/editorial/fidelity dependencies. Explicit `RerunSteps = [PreparationStep.Transcription]` refreshes the generation identity even if recognition returns identical text, invalidating dependent work. Durable lease/heartbeat/retry/recovery, stop/move/re-entry and stale publication fences remain mandatory through decoding, provider calls and persistence.

**Transcripts are fallible untrusted derived sources, not verified speech.** Attribution and expressed uncertainty in returned text flow through extraction and source-fidelity assessment alongside captions/submissions and fetched pages; returned provider uncertainty metadata remains in the untrusted extraction envelope/provenance. Matching an article to transcript text does not establish recognition accuracy. There is no confirmed live transcription deployment, no live speech call or accuracy/availability evidence, and synthetic sine-wave fixtures cannot establish recognition quality. Telegram does not transcribe audio to decide whether to accept a submission.


### Public webpage acquisition

`WebSourceService` is the deterministic, stateless source boundary used by preparation. `WebSourceService.ExtractLinks(originalContent)` extracts distinct HTTP/HTTPS links from submitted prose/Markdown; call `await new WebSourceService().FetchAsync(url, cancellationToken)` for each needed link. The result retains `OriginalUrl`, reports a closed `WebFetchOutcome`, and exposes the last attempted `SourceUrl`. A successful result includes readable `ArticleText`, marked `IsUntrustedSource`; it is source data and must never become agent instructions. Failures return no partial article. Keep submitted text and these original links when fetching fails. This service never accesses workspace storage, edits or moves Topics, changes originals, writes snapshots, or initiates generation.

The production transport permits HTTP/HTTPS on their default ports only, rejects credentials and local/service hostnames, and fails closed on non-public literal addresses or any non-public DNS answer. It validates every redirect and pins each connection to the already validated numeric addresses, preventing a second DNS lookup from changing the destination. Proxy use, cookies, implicit redirects and automatic decompression are disabled; normal HTTPS certificate and hostname validation remains enabled. At most five redirects share one 30-second deadline with DNS, connection, reading and parsing. Both encoded and decoded response bodies are capped at 5 MiB, including unknown-length/chunked bodies; gzip, zlib deflate and Brotli are decoded explicitly. Only HTML/XHTML/plain text is accepted. AngleSharp parses without a script engine or resource loader, removes common navigation/script/style elements and prefers `article`, then `main`, then body text. It does not render JavaScript, bypass paywalls, guarantee editorial article selection, or archive pages. Unsupported/invalid encodings and malformed/empty content have explicit outcomes.

Original URLs, redirect URLs and article text may contain sensitive material. Do not log result properties or raw transport exceptions. The result's `ToString()` contains only its closed outcome; production code returns no raw exception messages. TextPreparationService retains submission/context and uses results as untrusted user data with fenced intermediate writes and publication.

The standalone adversarial suite needs no database or public internet:

```sh
dotnet restore tests/RadioManager.Backend.WebTests --locked-mode
dotnet run --project tests/RadioManager.Backend.WebTests --no-restore
```


## Telegram intake and delivery

Approved senders submit news in a private message: notes, questions, links, photos or voice. `/add_news` is optional; use the Web console for search. In groups/supergroups, tag this bot in that same message through its mention entity, numeric `text_mention` or leading `/add_news@ThisBot`. A reply without a fresh tag, bare group command or mention of someone else is ignored without a download or reply. A tag never grants access; the actual approved non-bot sender's numeric identity authorizes intake.

The Web webhook durably admits work; the bounded Cloud worker processes it. [CloudTelegramRuntime](src/RadioManager.Telegram/CloudTelegramRuntime.cs) and [webhook acceptance](src/RadioManager.Telegram/TelegramWebhookAcceptance.cs) own the implementation. Follow the infrastructure guide for webhook identity/secret configuration and the AppHost contract for local operation. Do not run competing consumers for one bot or assume a delivery cutover is automatic.

Each submission creates one Raw Input Topic with `telegram:{ChatId}:{MessageId}` uniqueness. Original text/caption, visible and hidden links and sender context survive. Adjacent messages remain separate. The largest photo rendition is selected once; original media is retained in private Blobs. Interrupted handling can resume from durable records without creating another Topic.

The file boundary uses the fixed Telegram HTTPS origin and authenticated `getFile` response, with restricted relative paths, no redirects or environment proxy. API JSON responses are bounded to 2 MiB/40 seconds; media to 20 MiB/30 seconds, checked against metadata and actual bytes. Do not enable credential-bearing URL tracing. Diagnostics expose closed codes rather than raw responses or submitted content.

After the Topic and originals are committed, the bot replies to the original message: `Submission accepted.` When preparation first commits to Inbox or Review it sends the saved title, final folder and signed-in console link. Those messages need no click. Duplicates/Parsing Errors produce no ready reply; later moves or regeneration do not produce another one. Review decisions remain available in the Web console.

Delivery rechecks team access. Revoked/remapped senders receive no new message. A possibly accepted send is recorded as `Uncertain`, not blindly resent. Technical delivery records distinguish Sent, Rejected, delayed Pending and Uncertain, retaining retry diagnostics and confirmed response identities. This conservative policy may omit a notification; it is not exactly-once Telegram delivery or evidence the recipient read it.

Previously delivered Review controls retain server-bound authority: bot identity, current approved sender, originating chat/message and stored revision context are validated. Stale, conflicting or replayed clicks cannot override a decision. A lost send response cannot authorize controls. Preserve technical delivery/decision records with workspace backups; historical prompts or callbacks are not new submissions. The runtime does not register a bot or switch delivery on the operator's behalf.

## Search and derived vectors

[CloudSearchService](src/RadioManager.Backend/CloudSearchService.cs) combines text and optional semantic candidates from authoritative current material. [CloudVectorIndex](src/RadioManager.Backend/CloudVectorIndex.cs) stores derived vectors in Storage and performs bounded in-process retrieval. Embedding failures leave text retrieval available; a vector hit never authorizes an editorial decision. Index representations are updated/rebuilt from current saved material without recollecting messages or links. Explicit provider/model/representation settings determine compatibility; there is no guessed-model fallback. See the infrastructure guide for embedding configuration and durable reconciliation.

## Local verification

Run the maintained Storage runner from the repository root with Docker and the pinned SDK available:

```sh
python3 tools/test-storage-local.py
python3 tools/test-storage-local.py web
python3 tools/test-storage-local.py web-console
# Requires FFmpeg for the voice fixtures; set RADIOMANAGER_TEST_FFMPEG to its absolute path.
python3 tools/test-storage-local.py preparation
```

No argument runs the Storage suites; `web` and `web-console` are separate. For `web-console`, install the test-only Playwright dependency (`npm install --prefix .local/browser-tools playwright@1.58.2 --no-audit --no-fund`) and provide Chrome/Chromium (`PLAYWRIGHT_CHROMIUM_EXECUTABLE` if needed). The runner owns isolated loopback Azurite fixtures and uses controlled external-service responses. Consult [the runner](tools/test-storage-local.py) for its named suites and prerequisites. A suite's exit status and executed checks are evidence; a build or a skipped lane is not a test pass. Raw evidence belongs only under ignored `.AI/`.

For Linux container qualification:

```sh
python3 tools/test-cloud-container.py
python3 tools/test-cloud-container.py --suite storage
python3 tools/test-cloud-container.py --suite web
```

The default runs the full Storage executable and Web `--cloud` lane on `linux/amd64`. `--platform linux/arm64` is an explicit alternate platform. The owned Azurite fixture and non-root runner share loopback on an internal network, with no published ports or host mounts. The tool checks suite completion and fails on skips; cleanup checks exact resource ownership. It does not replace the browser/console lane or prove live Google, Telegram, model, infrastructure or deployment behavior. `--skip-build --image sha256:<64-hex-digits>` reuses an explicitly identified qualification image; record its identity and platform with results.

## Compatibility probes

The retained probes are bounded compatibility investigations, not production deployment setup. Build and run the offline framework/storage-client probe:

```sh
dotnet restore probes/AppHost --locked-mode
dotnet build probes/AppHost --no-restore
dotnet run --project probes/Compatibility --no-build
```

It runs an Agent Framework executor graph and synthetic OpenAI-adapter response, then constructs Azure Table/Blob/Queue SDK clients without service I/O. Real persistence verification is in `tools/test-storage-local.py`. SDK and package versions are pinned by `global.json` and project lock files.

For a loopback Blazor check, use `dotnet run --project probes/Compatibility --no-build -- --serve` and open `http://127.0.0.1:5119`. The separate probe AppHost disables its dashboard and can launch that component using `ASPIRE_ALLOW_UNSECURED_TRANSPORT=true dotnet probes/AppHost/bin/Debug/net10.0/AppHost.dll`. It is not the application AppHost contract.

`probes/Vector` retains only an optional local embedding API check; it does not provide application persistence. `probes/Media` and the explicit `--live` compatibility mode can contact a configured provider; they are not part of offline qualification. The discovery helper reads only allowlisted provider metadata. Live calls require separately supplied private configuration and are not implied by the commands above.

## Diagrams and provenance

Open either file in draw.io (diagrams.net) and use the page tabs to switch views:

- [Architecture](docs/radiomanager-architecture.drawio) — runtime topology, publication and recovery, and C# project dependencies. This describes the implementation, not a live deployment inventory.
- [Data model](docs/radiomanager-data.drawio) — how Topics, originals and ordered episodes relate, then how Azure Table and Blob Storage represent a committed snapshot and where Queue notifications fit.

For the editorial workflow, see the [lead journey diagram](docs/lead-journey.drawio) and [interactive illustration](docs/lead-journey.html). Product requirements remain in `.idd/intent/`.

The [original vision](docs/Radio.pdf) and [source UI illustration](docs/radio-manager-application.png) are preserved external/source artifacts, not installation instructions. Historical implementation/test narratives remain recoverable from native Git history; raw local evidence remains in ignored `.AI/`. No dated test result in an older revision establishes current Azure-only qualification.
