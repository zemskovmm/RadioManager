using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using RadioManager.Storage;

namespace RadioManager.Backend;

public class CloudTeamAccessStore(AzureWorkspace workspace, TeamAccess seed) : ITeamAccessStore
{
    // Editorial imports are not authorized to set ACLs. Neither logical archive
    // imports nor their workspace namespace inventory can address this blob.
    private readonly BlobClient state = workspace.GetTeamAccessBlob();
    private readonly TeamAccess bootstrap = TeamAccessPolicy.CopySeed(seed);

    public async Task<TeamAccess> ReadAsync(CancellationToken ct = default)
    {
        var (deltas, _) = await ReadDeltasAsync(ct);
        return TeamAccessPolicy.Merge(bootstrap, deltas);
    }

    public async Task ChangeAsync(string actorEmail, string channel, string identifier, string? internalName, bool grant, CancellationToken ct = default)
    {
        var edit = TeamAccessPolicy.Parse(channel, identifier, internalName, grant);
        for (var attempt = 0; ; attempt++)
        {
            var (deltas, tag) = await ReadDeltasAsync(ct);
            if (!TeamAccessPolicy.Change(bootstrap, deltas, actorEmail, edit)) return;
            var conditions = tag is ETag existing ? new BlobRequestConditions { IfMatch = existing } : new() { IfNoneMatch = ETag.All };
            try
            {
                await state.UploadAsync(BinaryData.FromString(TeamAccessPolicy.Encode(deltas)), new BlobUploadOptions
                {
                    Conditions = conditions,
                    HttpHeaders = new() { ContentType = "application/json" },
                }, ct);
                return;
            }
            catch (RequestFailedException ex) when (ex.Status == 412 || (tag is null && ex.ErrorCode == BlobErrorCode.BlobAlreadyExists.ToString()))
            {
                // The write cannot commit using an obsolete authorization check. Retry
                // against the new state, including both the actor and last-member guards.
                if (attempt == 7) throw new InvalidOperationException("Team access changed concurrently. Reload and try again.");
                await Task.Delay(Random.Shared.Next(10, 41) * (attempt + 1), ct);
            }
        }
    }

    private async Task<(TeamAccessDeltas Deltas, ETag? Tag)> ReadDeltasAsync(CancellationToken ct)
    {
        try
        {
            var data = (await state.DownloadStreamingAsync(cancellationToken: ct)).Value;
            await using var source = data.Content;
            const int maxStateBytes = 8 * 1024 * 1024;
            if (data.Details.ContentLength is < 1 or > maxStateBytes) throw new InvalidDataException("Invalid stored team access size.");
            using var bytes = new MemoryStream((int)data.Details.ContentLength);
            await WorkspaceArchive.CopyBoundedAsync(source, bytes, maxStateBytes, ct);
            if (bytes.Length != data.Details.ContentLength) throw new InvalidDataException("Incomplete stored team access.");
            return (TeamAccessPolicy.Decode(BinaryData.FromBytes(bytes.GetBuffer().AsMemory(0, (int)bytes.Length)).ToString()), data.Details.ETag);
        }
        catch (RequestFailedException ex) when (ex.Status == 404 && ex.ErrorCode == BlobErrorCode.BlobNotFound.ToString())
        {
            return (TeamAccessDeltas.Empty(), null);
        }
    }
}
