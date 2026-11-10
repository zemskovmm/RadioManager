using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace RadioManager.Backend;

// The root must be private to this application, on a local durable Unix filesystem (not a shared/symlinked directory).
public sealed class ManagedAttachmentStore
{
    private readonly string root;
    public ManagedAttachmentStore(string rootDirectory)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Durable directory flushing currently supports macOS and Linux.");
        root = Path.GetFullPath(rootDirectory);
        // Provision the root beforehand: its parent must already have durably persisted the directory entry.
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Provision the private attachment directory first.");
        EnsureRegular(root);
    }

    internal async Task<AttachmentInfo> WriteAsync(Guid id, IncomingAttachment input, CancellationToken cancellationToken)
    {
        EnsureRegular(root);
        var path = GetPath(id);
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long count = 0;
        int read;
        while ((read = await input.Content.ReadAsync(buffer, cancellationToken)) != 0)
        {
            await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            hash.AppendData(buffer, 0, read); count = checked(count + read);
        }
        await file.FlushAsync(cancellationToken);
        file.Flush(flushToDisk: true);
        FlushDirectory();
        return new(id, input.FileName, input.MediaType, input.Kind, count, Convert.ToHexString(hash.GetHashAndReset()));
    }

    internal Stream Open(Guid id)
    {
        EnsureRegular(root);
        var path = GetPath(id);
        EnsureRegular(path);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }
    private string GetPath(Guid id) => Path.Combine(root, id.ToString("N") + ".blob");
    private static void EnsureRegular(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Symbolic links are not supported in the managed attachment store.");
    }
    private void FlushDirectory()
    {
        var fd = open(root, 0);
        if (fd < 0) throw new IOException("Cannot open attachment directory for durable flush.");
        try { if (fsync(fd) != 0) throw new IOException("Cannot durably flush attachment directory."); }
        finally { close(fd); }
    }
    [DllImport("libc", SetLastError = true)] private static extern int open(string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int fsync(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
}
