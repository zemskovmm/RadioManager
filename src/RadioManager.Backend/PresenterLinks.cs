namespace RadioManager.Backend;

public static class PresenterLinks
{
    public static Uri? ReadOrigin(string? value) => !string.IsNullOrWhiteSpace(value)
        && !value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
        && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.Length != 0 && uri.UserInfo.Length == 0 && uri.AbsolutePath == "/"
        && uri.Query.Length == 0 && uri.Fragment.Length == 0 ? uri : null;

    public static Uri Topic(Uri origin, Guid id) => new(origin, $"/?topic={id:D}");
}
