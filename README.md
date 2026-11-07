# Radio Manager

A shared presenter workspace for preparing a weekly programme. Product requirements live in [.idd/intent/](.idd/intent/INDEX.md); implementation constraints live in [.idd/engineering/](.idd/engineering/INDEX.md).

## Implemented foundation

The Blazor console uses a shared C# service layer and MySQL. It supports the six folders, topic editing, sanitized Markdown preview, text/source/episode search, retained file attachments, episode composition and ordering, editable historical episodes, and current-episode rollover. Transactions enforce one location per topic, atomic external-delivery deduplication, and optimistic edit conflicts. The bounded source fetcher rejects private/service destinations and checks redirect connections without relying on DNS validation alone.

Google sign-in accepts verified, explicitly approved emails only. An optional local developer login is available only in Development and only to loopback clients. It is disabled by default. The Aspire AppHost starts MySQL, Qdrant and the Web application with persistent database/vector volumes. Qdrant is provisioned; semantic retrieval is not integrated yet.

## Run locally

Install the .NET 10 SDK and start a Docker-compatible container engine. From the repository root:

```sh
dotnet run --project src/RadioManager.AppHost
```

Use the Web application's URL shown in the Aspire dashboard. Create `src/RadioManager.Web/appsettings.Local.json` from its example file, or use user secrets/environment variables. Never commit credentials. Configure Google callback URL `/signin-google` at the chosen public HTTPS origin. Set `Authentication:Google:ClientId`, `Authentication:Google:ClientSecret`, and `Authentication:AllowedEmails` before team access. This authenticates invited accounts; it does not create public registration.

For a local preview without Google credentials, set `Development:LocalLogin` to `true`, run in Development, and open the application through a loopback address. The sign-in page offers a clearly labelled local workspace link. Do not enable this on a remotely accessible development instance or expose it through a reverse proxy.

To run the Web project without Aspire, supply `ConnectionStrings:radio` for an existing MySQL 8.4 database. Initial schema creation is idempotent and serialized with a database migration lock:

```sh
dotnet run --project src/RadioManager.Web
```

`Attachments:Path` must identify durable writable storage. Aspire sets a repository-local `.local/attachments` path. Direct Web launches resolve relative paths under the Web application's working directory. Production should set an absolute path and persist ASP.NET data-protection keys. Terminate HTTPS at a correctly configured server; configure any trusted proxy explicitly before deployment.

## Verify

Tests require an isolated MySQL database whose name ends in `_test`; they clear its editorial tables before each database scenario. Never point them at development or production data. Set `RADIOMANAGER_TEST_DATABASE` to its connection string, then:

```sh
dotnet build RadioManager.slnx
dotnet test RadioManager.slnx
```

The database scenarios cover concurrent deliveries/moves, stale edits, lazy episode creation, aired rollover, historical editing/reordering, theme races and processing edit restrictions. Additional checks reject private/service fetch destinations, including mapped IPv6 forms.

## Backups

Stop application writers before a coordinated backup. Export the MySQL database and copy the complete configured attachment directory into the same dated backup set; include deployment configuration and protected data-protection keys through the server's secret-backup procedure. Resume writers only after both database and file capture complete. Restore both components from the same set into an isolated instance and verify attachment readability before using the restored database. A live database dump plus an independently changing file directory is not a coordinated backup. Qdrant is derived and must not become the only copy of any editorial material.

## Remaining integration work

Telegram intake, durable preparation job execution, specialised Agent Framework workflows, workflow diagnostics, automatic note generation, and semantic indexing/rebuild are not implemented in this foundation. Quartz.NET is selected for background execution but has no running jobs yet. Cloud provider/model selection and spending policy were deliberately deferred; no AI credentials, generated output, or simulated processing are supplied. Live Google authentication and server deployment require real application credentials and server configuration. Coordinated backup/restore is documented above but has not been exercised on a deployed server.
