using System.Net;
using System.Text.Json;

namespace WaterReminder.Services;

public sealed record UpdateCheck(string? LatestTag, string? Error);

/// <summary>Read-only public GitHub release check. Never shares the ledger HTTP client.</summary>
public sealed class ClientUpdateChecker : IDisposable
{
    public const string ReleasesPage = "https://github.com/Liuwenyue/WaterReminder/releases";
    public const string LatestEndpoint = "https://api.github.com/repos/Liuwenyue/WaterReminder/releases/latest";
    public const string Package = "WaterReminder.Client-win-x64.zip";
    private static readonly TimeSpan Interval = TimeSpan.FromDays(1);
    private readonly HttpClient _http;
    private readonly string _cachePath;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _gate = new();
    private Task<UpdateCheck>? _pending;
    private sealed record Cache(DateTimeOffset CheckedAt, string? Tag);
    private Cache? _cache;
    private bool _disposed;

    public Version Current { get; }
    public string CurrentTag => "v" + Current.ToString(Current.Revision == 0 ? 3 : 4);

    public ClientUpdateChecker(Version current, string cachePath, HttpMessageHandler? handler = null,
        Func<DateTimeOffset>? clock = null)
    {
        Current = Normalize(current);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _cachePath = cachePath;
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize = 512 * 1024
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("WaterReminder.Client/" + CurrentTag[1..]);
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        try
        {
            if (new FileInfo(cachePath) is { Exists: true, Length: <= 4096 })
            {
                var saved = JsonSerializer.Deserialize<Cache>(File.ReadAllText(cachePath));
                if (saved is not null && (saved.Tag is null || ParseTag(saved.Tag) is not null)) _cache = saved;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));

    // Accept vYYYY.M.D and vYYYY.M.D.revision, comparing numbers rather than strings.
    public static Version? ParseTag(string? tag)
    {
        if (tag is not { Length: >= 5 and <= 32 }) return null;
        var text = tag[0] is 'v' or 'V' ? tag[1..] : tag;
        if (text.Any(c => !char.IsAsciiDigit(c) && c != '.') ||
            !Version.TryParse(text, out var version) || version.Build < 0) return null;
        return Normalize(version);
    }

    public bool IsNewer(string? tag) => ParseTag(tag) is { } version && version > Current;

    public string? AvailableTag
    {
        get
        {
            lock (_gate)
                return _cache?.Tag is { } tag && IsNewer(tag) ? tag : null;
        }
    }

    // Construct browser links locally. Neither the response nor the cache can supply a launch target.
    public static string ReleasePage(string? tag) =>
        ParseTag(tag) is null ? ReleasesPage : $"{ReleasesPage}/tag/{tag}";

    public bool IsDue
    {
        get
        {
            lock (_gate)
            {
                if (_disposed || _pending is { IsCompleted: false }) return false;
                if (_cache is null) return true;
                var age = _clock() - _cache.CheckedAt;
                return age < TimeSpan.Zero || age >= Interval;
            }
        }
    }

    public Task<UpdateCheck> CheckAsync(bool manual = false)
    {
        lock (_gate)
        {
            if (_disposed) return Task.FromResult(new UpdateCheck(null, "客户端正在退出。"));
            if (_pending is { IsCompleted: false }) return _pending;
            if (!manual && !IsDue) return Task.FromResult(new UpdateCheck(_cache?.Tag, null));
            return _pending = FetchAsync();
        }
    }

    private async Task<UpdateCheck> FetchAsync()
    {
        UpdateCheck result;
        try
        {
            using var response = await _http.GetAsync(LatestEndpoint).ConfigureAwait(false);
            result = response.StatusCode switch
            {
                HttpStatusCode.OK => ReadRelease(await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false)),
                HttpStatusCode.NotFound => new(null, "暂时找不到正式发布版本。"),
                HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests => new(null, "GitHub 暂时限制了访问，请稍后重试。"),
                _ => new(null, $"GitHub 返回 HTTP {(int)response.StatusCode}，请稍后重试。")
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException
            or JsonException or InvalidOperationException)
        {
            result = new(null, ex switch
            {
                OperationCanceledException => "检查更新超时，请稍后重试。",
                JsonException or InvalidOperationException => "无法识别 GitHub 的版本信息。",
                _ => "无法连接 GitHub，请检查网络后重试。"
            });
        }

        lock (_gate)
        {
            if (_disposed) return result;
            _cache = new Cache(_clock(), result.LatestTag ?? _cache?.Tag);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_cachePath))!);
                File.WriteAllText(_cachePath + ".tmp", JsonSerializer.Serialize(_cache));
                File.Move(_cachePath + ".tmp", _cachePath, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return result;
    }

    private static UpdateCheck ReadRelease(byte[] body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        static bool FlagOff(JsonElement e, string name) =>
            e.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.False;
        static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (root.ValueKind != JsonValueKind.Object || !FlagOff(root, "draft") || !FlagOff(root, "prerelease") ||
            Text(root, "tag_name") is not { } tag || ParseTag(tag) is null)
            return new(null, "未找到可识别的正式版本。");
        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array ||
            !assets.EnumerateArray().Any(a => a.ValueKind == JsonValueKind.Object && Text(a, "name") == Package &&
                Text(a, "state") == "uploaded" && a.TryGetProperty("size", out var size) &&
                size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out var bytes) && bytes > 0))
            return new(null, "该版本暂时没有可下载的 Windows x64 客户端。");
        return new(tag, null);
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        _http.Dispose();
    }
}
