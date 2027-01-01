using System.Net;
using System.Text.Json;
using WaterReminder.Services;
using Xunit;

namespace WaterReminder.Tests;

public sealed class ClientUpdateCheckerTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "water-update-" + Guid.NewGuid().ToString("N"));
    private string CachePath => Path.Combine(_folder, "check.json");
    private DateTimeOffset _now = new(2027, 1, 1, 12, 0, 0, TimeSpan.FromHours(8));

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private sealed class Stub(Func<CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://api.github.com/repos/Liuwenyue/WaterReminder/releases/latest", request.RequestUri!.AbsoluteUri);
            Assert.StartsWith("WaterReminder.Client/", request.Headers.UserAgent.ToString());
            Assert.Null(request.Content);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            return respond(token);
        }
    }

    private static HttpResponseMessage Release(string tag = "v2027.1.1.1", bool draft = false, bool prerelease = false,
        string package = ClientUpdateChecker.Package, string state = "uploaded", int size = 100) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                tag_name = tag, draft, prerelease, html_url = "https://example.org/ignored",
                assets = new[] { new { name = package, state, size, browser_download_url = "file:///ignored" } }
            }))
        };

    private ClientUpdateChecker Create(Stub handler, string current = "2027.1.1") =>
        new(Version.Parse(current), CachePath, handler, () => _now);

    [Theory]
    [InlineData("2027.1.1", "v2027.1.1.0", false)]
    [InlineData("2027.1.1.1", "v2027.1.1", false)]
    [InlineData("2027.1.1", "v2027.1.1.1", true)]
    [InlineData("2027.1.1.9", "v2027.1.1.10", true)]
    [InlineData("2027.2.9", "2027.10.2", true)]
    [InlineData("2027.1.1.1", "v2027.1.1.1", false)]
    public async Task ComparesNumericComponentsAndPinsLinkToRepository(string current, string tag, bool available)
    {
        using var client = Create(new Stub(_ => Task.FromResult(Release(tag))), current);
        var result = await client.CheckAsync();
        Assert.Null(result.Error);
        Assert.Equal(tag, result.LatestTag);
        Assert.Equal(available ? tag : null, client.AvailableTag);
        Assert.Equal("https://github.com/Liuwenyue/WaterReminder/releases/tag/" + tag, ClientUpdateChecker.ReleasePage(tag));
        Assert.DoesNotContain("ignored", File.ReadAllText(CachePath));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("v2027.1")]
    [InlineData("v2027.1.2-rc.1")]
    [InlineData("v2027.1.1.2.3")]
    [InlineData("v2027.+1.3")]
    [InlineData("v2027.1.3\n")]
    [InlineData("v2027.1.3/../../x")]
    [InlineData("https://example.org/v2028.1.1")]
    [InlineData("file:///other.exe")]
    public void UntrustedTagsNeverBecomeLaunchTargets(string? tag)
    {
        Assert.Null(ClientUpdateChecker.ParseTag(tag));
        Assert.Equal(ClientUpdateChecker.ReleasesPage, ClientUpdateChecker.ReleasePage(tag));
    }

    [Fact]
    public async Task IgnoresUnpublishedOrUnusableReleases()
    {
        var replies = new Queue<HttpResponseMessage>([
            Release(draft: true), Release(prerelease: true), Release("v2027.2.3-beta"), Release(package: "Server.zip"),
            Release(state: "starter"), Release(size: 0), new(HttpStatusCode.OK) { Content = new StringContent("[]") },
            new(HttpStatusCode.OK) { Content = new StringContent("{") },
            new(HttpStatusCode.OK) { Content = new StringContent("""{"draft":false,"prerelease":false,"tag_name":"\ud800"}""") },
            new(HttpStatusCode.OK) { Content = new StringContent(new string('x', 524289)) },
            new(HttpStatusCode.Redirect), new(HttpStatusCode.NotFound), new(HttpStatusCode.TooManyRequests)
        ]);
        using var client = Create(new Stub(_ => Task.FromResult(replies.Dequeue())));
        while (replies.Count > 0)
        {
            var result = await client.CheckAsync(manual: true);
            Assert.NotNull(result.Error);
            Assert.Null(result.LatestTag);
            Assert.Null(client.AvailableTag);
        }
    }

    [Fact]
    public async Task AutomaticCheckIsDailyAcrossRestartsWithClockRecoveryAndManualOverride()
    {
        using (var first = Create(new Stub(_ => Task.FromResult(Release()))))
        {
            Assert.Equal("v2027.1.1", first.CurrentTag);
            Assert.True(first.IsDue);
            Assert.Null((await first.CheckAsync()).Error);
        }

        var handler = new Stub(_ => Task.FromResult(Release("v2027.1.1")));
        using var restart = Create(handler);
        Assert.Equal("v2027.1.1.1", restart.AvailableTag);
        _now = _now.AddHours(24).AddSeconds(-1);
        Assert.False(restart.IsDue);
        Assert.Equal(restart.AvailableTag, (await restart.CheckAsync()).LatestTag);
        Assert.Equal(0, handler.Calls);
        _now = _now.AddSeconds(1);
        Assert.True(restart.IsDue);
        await restart.CheckAsync();
        Assert.Null(restart.AvailableTag);
        Assert.False(restart.IsDue);
        await restart.CheckAsync(manual: true);
        Assert.Equal(2, handler.Calls);
        _now = _now.AddDays(-1);
        Assert.True(restart.IsDue);
    }

    [Fact]
    public async Task ConcurrentChecksShareOneRequestAndFailuresKeepLastKnownUpdate()
    {
        var hold = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Stub(_ => hold.Task);
        using var client = Create(handler);
        var first = client.CheckAsync();
        var manual = client.CheckAsync(manual: true);
        Assert.Same(first, manual);
        Assert.False(client.IsDue);
        hold.SetResult(Release());
        Assert.Null((await first).Error);
        Assert.Equal(1, handler.Calls);
        _now = _now.AddDays(1);
        var failing = new Stub(_ => throw new HttpRequestException("offline"));
        using var offline = Create(failing);
        Assert.NotNull((await offline.CheckAsync()).Error);
        Assert.Equal("v2027.1.1.1", offline.AvailableTag);
        Assert.False(offline.IsDue);
        await offline.CheckAsync();
        Assert.Equal(1, failing.Calls);
        using var installed = Create(new Stub(_ => throw new TaskCanceledException()), "2027.1.1.1");
        Assert.Null(installed.AvailableTag);
        Assert.False(installed.IsDue);
        Assert.Contains("超时", (await installed.CheckAsync(manual: true)).Error);
    }

    [Fact]
    public async Task CorruptCacheOrUnwritableLocationDoesNotPreventChecks()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(CachePath, "{");
        using var client = Create(new Stub(_ => Task.FromResult(Release())));
        Assert.True(client.IsDue);
        Directory.CreateDirectory(CachePath + ".tmp");
        Assert.Null((await client.CheckAsync()).Error);
        Assert.Equal("v2027.1.1.1", client.AvailableTag);
        Assert.False(client.IsDue);
    }

    [Fact]
    public async Task InvalidCachedTagCannotSuppressARealCheck()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(CachePath, JsonSerializer.Serialize(new { CheckedAt = _now, Tag = "v2029.1.1/../other" }));
        using var client = Create(new Stub(_ => Task.FromResult(Release())));
        Assert.True(client.IsDue);
        Assert.Null(client.AvailableTag);
        Assert.False(client.IsNewer(null));
        Assert.Null((await client.CheckAsync()).Error);
        Assert.Equal("v2027.1.1.1", client.AvailableTag);
    }

    [Fact]
    public async Task ExitingCancelsInFlightCheckWithoutWritingCache()
    {
        var client = Create(new Stub(async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return Release();
        }));
        var check = client.CheckAsync();
        client.Dispose();
        Assert.NotNull((await check.WaitAsync(TimeSpan.FromSeconds(3))).Error);
        Assert.False(client.IsDue);
        Assert.False(File.Exists(CachePath));
    }
}
