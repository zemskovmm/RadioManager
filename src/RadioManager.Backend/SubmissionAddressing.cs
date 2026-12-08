using System.Security.Cryptography;
using System.Text;

namespace RadioManager.Backend;

public readonly record struct AddressSpan(int Offset, int Length);

// Telegram identifies the recipient before the Topic exists. Carry only the positions that
// address it, not a second editable copy of the story or authority to send a reply.
public sealed record SubmissionAddressing(string OriginalHash, AddressSpan[] Spans)
{
    public bool HasAmbiguousAddress { get; init; }
    // Both direct Telegram readers copy the caption and assign image.jpg to the photo;
    // neither appends a separately named image. Older receipts did not record this fact.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool NoPhotoFilenameAppended { get; init; }
    public static string Key(Guid topicId) => "submission-addressing:" + topicId.ToString("D");
    public static SubmissionAddressing Capture(string original, AddressSpan[] spans) => new(Hash(original), spans);

    public string WithoutAddress(string original) => WithoutAddress(original, out _);

    public string WithoutAddress(string original, out bool safeForFallback)
    {
        // An editor may have replaced OriginalContent since intake. Never apply old offsets to it.
        safeForFallback = true;
        if (OriginalHash != Hash(original)) return original;
        safeForFallback = !HasAmbiguousAddress;
        if (Spans is not { Length: > 0 }) return original;
        var result = new StringBuilder(original.Length);
        var start = 0;
        foreach (var (offset, length) in Spans)
        {
            if (offset < start || length <= 0 || length > original.Length - offset) { safeForFallback = false; return original; }
            result.Append(original, start, offset - start);
            start = offset + length;
        }
        return result.Append(original, start, original.Length - start).ToString().Trim();
    }

    private static string Hash(string original) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(original)));
}
