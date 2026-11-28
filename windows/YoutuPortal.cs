namespace PersonalTunnel;

internal static class YoutuPortal
{
    const string Host = "youtu1.xyz";
    public static readonly Uri Login = new($"https://{Host}/login");

    public static bool Recognizes(string value) => value.Equals("youtu", StringComparison.OrdinalIgnoreCase);

    public static bool IsPortal(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.IdnHost == Host &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0;

    public static string? SubscriptionFrom(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var link) ||
            link.Scheme is not ("clash" or "clashmeta") || link.Host != "install-config" ||
            link.AbsolutePath is not ("" or "/") || link.UserInfo.Length != 0)
            return null;

        var fields = link.Query.TrimStart('?').Split('&')
            .Where(field => field.StartsWith("url=", StringComparison.Ordinal)).ToArray();
        if (fields.Length != 1) return null;

        var address = Uri.UnescapeDataString(fields[0][4..]);
        if (address.Length > 8192 || address.Any(char.IsControl) ||
            !Uri.TryCreate(address, UriKind.Absolute, out var subscription) ||
            subscription.Scheme != Uri.UriSchemeHttps || !subscription.IsDefaultPort ||
            subscription.UserInfo.Length != 0 || subscription.IsLoopback ||
            subscription.HostNameType != UriHostNameType.Dns || !subscription.IdnHost.Contains('.'))
            return null;

        return subscription.AbsoluteUri;
    }
}
