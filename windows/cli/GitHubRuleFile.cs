using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace PersonalTunnel;

internal static class GitHubRuleFile
{
    const string RulePath = "rules/ikerRule.yaml";
    const string Branch = "main";
    const string Repository = "wyixiang/ikerRule";
    const string Source = "https://api.github.com/repos/" + Repository + "/contents/" + RulePath;
    const string ReadSource = "https://raw.githubusercontent.com/" + Repository + "/" + Branch + "/" + RulePath;
    const int MaxConfigBytes = 256 * 1024;
    const int MaxMetadataBytes = 512 * 1024;

    public static async Task<(string? Content, string? Error)> Download()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var client = CreateClient(null, "text/plain");
        try
        {
            using var response = await client.GetAsync(ReadSource, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
                return (null, $"GitHub 返回 HTTP {(int)response.StatusCode}，无法获取 ikerRule。");

            var data = await ReadResponse(response, MaxConfigBytes, timeout.Token);
            if (data is null) return (null, "ikerRule 配置超过 256 KiB。");
            if (data.Length == 0) return (null, "GitHub 返回的 ikerRule 配置为空。");
            return (Convert.ToBase64String(data), null);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return (null, "读取 GitHub 配置超时。");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return (null, "无法连接 GitHub 读取 ikerRule 配置。");
        }
    }

    public static async Task<CommandResult> Publish(string token, string validatedContent, string? expectedSha)
    {
        bool submitted = false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var client = CreateClient(token, "application/vnd.github+json");
        try
        {
            using var lookup = await client.GetAsync(Source + "?ref=" + Branch,
                HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (AccessDenied(lookup.StatusCode))
                return new(false, "无法读取 GitHub 上现有的 ikerRule。请检查仓库路径和令牌权限。");
            if (!lookup.IsSuccessStatusCode)
                return new(false, $"GitHub 返回 HTTP {(int)lookup.StatusCode}，无法确认现有版本。");

            var metadata = await ReadResponse(lookup, MaxMetadataBytes, timeout.Token);
            if (metadata is null) return new(false, "GitHub 返回的规则文件元数据过大。");
            using var document = JsonDocument.Parse(metadata);
            var file = document.RootElement;
            var sha = ReadText(file, "sha");
            if (ReadText(file, "type") != "file" || ReadText(file, "path") != RulePath ||
                sha is null || !IsBlobSha(sha))
                return new(false, "GitHub 未返回有效的现有规则文件版本。");

            var encoded = ReadText(file, "content");
            if (ReadText(file, "encoding") != "base64" || encoded is null)
                return new(false, "GitHub 未返回现有规则文件内容。");
            if (Convert.ToBase64String(Convert.FromBase64String(encoded)) == validatedContent)
                return new(true, "GitHub 的 ikerRule 已是此版本。");
            if (expectedSha is not null && !sha.Equals(expectedSha, StringComparison.OrdinalIgnoreCase))
                return new(false, "GitHub 上的 ikerRule 已更新。请合并远端改动后再发布。");

            var body = JsonSerializer.Serialize(new
            {
                message = "Update ikerRule configuration",
                content = validatedContent,
                sha,
                branch = Branch
            });
            using var update = new HttpRequestMessage(HttpMethod.Put, Source)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            submitted = true;
            using var response = await client.SendAsync(update, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.Conflict)
                return new(false, "发布冲突。请读取 GitHub 最新版本并合并修改后再发布。");
            if (AccessDenied(response.StatusCode))
                return new(false, "GitHub 拒绝写入 ikerRule。请检查令牌的 Contents 写入权限和分支保护。");
            if (!response.IsSuccessStatusCode)
                return new(false, $"GitHub 返回 HTTP {(int)response.StatusCode}，发布 ikerRule 失败。");
            return new(true, "ikerRule 已发布到 wyixiang/ikerRule 的 main 分支。");
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return new(false, "无法解析 GitHub 上现有的规则文件。");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return new(false, submitted ? "未能确认 GitHub 发布结果。请先查看远端文件。"
                : "无法连接 GitHub 确认现有规则文件。");
        }
    }

    public static Task<byte[]?> ReadConfig(Stream file) => ReadLimited(file, MaxConfigBytes, CancellationToken.None);

    public static bool IsBlobSha(string value) => value.Length == 40 && value.All(Uri.IsHexDigit);

    static HttpClient CreateClient(string? token, string accept)
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PersonalTunnel-CLI");
        client.DefaultRequestHeaders.Accept.ParseAdd(accept);
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    static bool AccessDenied(HttpStatusCode code) =>
        code is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound;

    static string? ReadText(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    static async Task<byte[]?> ReadResponse(HttpResponseMessage response, int maxBytes, CancellationToken cancellation)
    {
        if (response.Content.Headers.ContentLength > maxBytes) return null;
        await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
        return await ReadLimited(stream, maxBytes, cancellation);
    }

    static async Task<byte[]?> ReadLimited(Stream stream, int maxBytes, CancellationToken cancellation)
    {
        using var content = new MemoryStream();
        var buffer = new byte[8192];
        int length;
        while ((length = await stream.ReadAsync(buffer, cancellation)) > 0)
        {
            if (content.Length + length > maxBytes) return null;
            content.Write(buffer, 0, length);
        }
        return content.ToArray();
    }
}
