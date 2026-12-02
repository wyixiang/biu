namespace PersonalTunnel;

internal static class YoutuPortal
{
    const string Host = "youtu1.xyz";
    public static readonly Uri Login = new($"https://{Host}/login");
    public const string MessagePrefix = "personal-tunnel-subscription:";

    // The dashboard writes subscribe_url when its account subscription request completes.
    // Observe that write so an older value in storage cannot complete a new sign-in.
    public static readonly string ObserveDashboard = $$"""
        (() => {
            if (window !== window.top || location.origin !== "{{Login.GetLeftPart(UriPartial.Authority)}}") return;
            const setItem = Storage.prototype.setItem;
            Storage.prototype.setItem = function (key, value) {
                const result = setItem.apply(this, arguments);
                if (key === 'subscribe_url' && location.pathname === '/dashboard' &&
                    this === window.localStorage && typeof value === 'string' &&
                    value.length > 0 && value.length <= 8192) {
                    try { window.chrome.webview.postMessage('{{MessagePrefix}}' + value); } catch {}
                }
                return result;
            };
        })();
        """;

    public static bool Recognizes(string value) => value.Equals("youtu", StringComparison.OrdinalIgnoreCase);

    public static bool IsPortal(string? value, string? path = null) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.IdnHost == Host &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 && (path is null || uri.AbsolutePath == path);

    public static bool IsDashboard(string? value) => IsPortal(value, "/dashboard");

    public static string? SubscriptionFrom(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var link) ||
            link.Scheme is not ("clash" or "clashmeta") || link.Host != "install-config" ||
            link.AbsolutePath is not ("" or "/") || link.UserInfo.Length != 0 ||
            !link.IsDefaultPort || link.Fragment.Length != 0)
            return null;

        var fields = link.Query.TrimStart('?').Split('&')
            .Where(field => field.StartsWith("url=", StringComparison.Ordinal)).ToArray();
        if (fields.Length != 1) return null;

        return SubscriptionAddress(Uri.UnescapeDataString(fields[0][4..]));
    }

    public static string? SubscriptionAddress(string address)
    {
        if (address.Length is 0 or > 8192 || address.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\') ||
            !Uri.TryCreate(address, UriKind.Absolute, out var subscription) ||
            subscription.Scheme != Uri.UriSchemeHttps || !subscription.IsDefaultPort ||
            subscription.UserInfo.Length != 0 || subscription.IsLoopback ||
            subscription.HostNameType != UriHostNameType.Dns)
            return null;

        var host = subscription.IdnHost.TrimEnd('.');
        if (!host.Contains('.') || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            return null;

        return subscription.AbsoluteUri;
    }
}
