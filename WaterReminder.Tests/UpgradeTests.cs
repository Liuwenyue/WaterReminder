using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using WaterReminder.Services;
using Xunit;

namespace WaterReminder.Tests;

public sealed class UpgradeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("water-upgrade-").FullName;
    private DateTime _now = new(2026, 11, 3, 11, 0, 0);
    private StorageService Store => new(_dir);
    private string DateKey => _now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private ReminderEngine Open(HttpClient? http = null) => new(new ReminderEngineOptions
    {
        DataDirectory = _dir, Clock = () => _now, PollAnswers = false, Http = http,
        PushWardToken = () => http == null ? null : "test-only"
    });
    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class Phone : HttpMessageHandler
    {
        public string? Body;
        public HttpStatusCode Code = HttpStatusCode.Created;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.AbsoluteUri == PushWardMessageBuilder.Endpoint)
                Body = await request.Content!.ReadAsStringAsync(ct);
            return new(Code) { Content = new StringContent("""{"id":"123","answer_cursor":"first"}""") };
        }
    }

    private SyncOperation Tap(DesktopAlertResponse alert) => new()
    {
        Kind = "drink", Id = alert.Key!.Value, Date = DateKey,
        AmountMl = alert.SuggestedMl, Source = "desktop-alert"
    };

    [Theory]
    [InlineData(1500, 200)]
    [InlineData(1600, 100)]
    public async Task DesktopAndPhoneAgreeOnLastWorkPortion(int already, int suggestion)
    {
        var phone = new Phone();
        using var http = new HttpClient(phone);
        Store.SaveDailyRecord(new DailyRecord
        {
            Date = DateKey, Events = [new WaterEvent { At = _now.Date.AddHours(9), AmountMl = already }]
        });
        _now = _now.Date.AddHours(17);
        using var engine = Open(http);
        await engine.TickAsync();
        var alert = engine.Status().DesktopAlert!;
        Assert.Equal(suggestion, alert.SuggestedMl);
        using var json = JsonDocument.Parse(phone.Body!);
        var action = json.RootElement.GetProperty("actions")[0].GetProperty("id").GetString()!;
        Assert.EndsWith("-" + suggestion, action);
        Assert.True(engine.AcknowledgeDesktop(alert.Id));
        var batch = new SyncOperationsRequest { Operations = [Tap(alert)] };
        Assert.True(engine.TrySyncOperations(batch, out var applied, out _, out _));
        Assert.Equal(1700, applied!.Status.ConsumedMl);
        Assert.True(engine.TrySyncOperations(batch, out var retry, out _, out _));
        Assert.True(retry!.Results[0].Duplicate);
        Assert.True(((IPushWardReplies)engine).Accept("test-only", "first", new("second", [new("123", action)])));
        Assert.Equal(1700, engine.TodayRecords().ConsumedMl);
    }

    [Fact]
    public async Task PhoneDrinkInvalidatesQueuedDesktopClickAcrossRestart()
    {
        var phone = new Phone();
        using var http = new HttpClient(phone);
        using var engine = Open(http);
        await engine.TickAsync();
        var alert = engine.Status().DesktopAlert!;
        using var json = JsonDocument.Parse(phone.Body!);
        var action = json.RootElement.GetProperty("actions")[0].GetProperty("id").GetString()!;
        Assert.True(((IPushWardReplies)engine).Accept("test-only", "first", new("second", [new("123", action)])));
        Assert.Null(engine.Status().DesktopAlert);
        using var restart = Open(http);
        Assert.False(restart.TrySyncOperations(new() { Operations = [Tap(alert)] }, out _, out _, out var conflict));
        Assert.True(conflict);
        Assert.Equal(300, restart.TodayRecords().ConsumedMl);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(10)]
    [InlineData(15)]
    public async Task SnoozeSurvivesRestartAndReturnsOnlyOnce(int minutes)
    {
        using (var engine = Open())
        {
            await engine.TickAsync();
            Assert.True(engine.AcknowledgeDesktop(engine.Status().DesktopAlert!.Id));
            Assert.True(engine.Snooze(minutes));
            Assert.Null(engine.Status().DesktopAlert);
        }
        using var restart = Open();
        _now = _now.AddMinutes(minutes).AddSeconds(-1);
        await restart.TickAsync();
        Assert.Null(restart.Status().DesktopAlert);
        _now = _now.AddSeconds(1);
        await restart.TickAsync();
        var alert = restart.Status().DesktopAlert!;
        Assert.True(restart.AcknowledgeDesktop(alert.Id));
        await restart.TickAsync();
        Assert.Null(restart.Status().DesktopAlert);
    }

    [Fact]
    public void SnoozeHonorsLunchCutoffAndCancellation()
    {
        using var engine = Open();
        _now = _now.Date.AddHours(11).AddMinutes(48);
        Assert.True(engine.Snooze(5));
        Assert.EndsWith("13:30:00", engine.Status().NextReminder);
        engine.LogDrink(200, "cup");
        Assert.Null(Store.LoadDailyRecord(DateOnly.FromDateTime(_now)).SnoozeUntil);
        _now = _now.Date.AddHours(17).AddMinutes(26);
        Assert.False(engine.Snooze(10));
        Assert.False(engine.Snooze(-1));
    }

    [Theory]
    [InlineData(2026, 10, 1, false)]
    [InlineData(2026, 10, 10, true)]
    [InlineData(2027, 1, 31, true)]
    [InlineData(2027, 2, 8, false)]
    [InlineData(2027, 2, 14, true)]
    [InlineData(2027, 9, 15, false)]
    [InlineData(2027, 10, 9, true)]
    [InlineData(2028, 1, 3, true)]
    public void HolidayOverridesAreOptInAndSurviveOlderClients(int y, int m, int d, bool expected)
    {
        var at = new DateTime(y, m, d, 10, 0, 0);
        var settings = new UserSettings();
        Assert.Equal(at.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday), WaterCalculator.IsActiveDay(settings, at));
        settings.ChinaHolidays = true;
        Store.SaveSettings(settings);
        using var engine = Open();
        var older = SettingsEditor.FromResponse(engine.ClientSettings());
        older.ChinaHolidays = null;
        Assert.True(engine.TryUpdateSettings(older, out _));
        Assert.True(engine.ClientSettings().ChinaHolidays);
        Assert.Equal(expected, WaterCalculator.ShouldShowDesktop(Store.LoadSettings(), at));
        Assert.Equal(expected, WaterCalculator.ShouldSendMobilePush(Store.LoadSettings(), at));
    }

    [Fact]
    public void RecoverMissingEventWithoutReplacingLaterDataOrReceipt()
    {
        using var engine = Open();
        var op = new SyncOperation { Id = Guid.NewGuid(), Date = DateKey, Kind = "drink", AmountMl = 300 };
        Assert.True(engine.TrySyncOperations(new() { Operations = [op] }, out _, out _, out _));
        Assert.True(engine.TryClearToday());
        engine.LogDrink(180, "manual");
        using var restart = Open();
        Assert.Equal(op.Id, Assert.Single(restart.Recover(DateKey)!.Events).Id);
        Assert.Equal(480, restart.Recover(DateKey, op.Id)!.ConsumedMl);
        Assert.Null(restart.Recover(DateKey, op.Id));
        Assert.True(restart.TrySyncOperations(new() { Operations = [op] }, out var retry, out _, out _));
        Assert.True(retry!.Results.Single().Duplicate);
        Assert.Equal(480, restart.Status().ConsumedMl);
        Assert.Null(restart.Recover("../settings"));
    }

    [Fact]
    public void StatsRespectUnknownGoalsMissingDaysAndStreakEndingYesterday()
    {
        var day = DateOnly.FromDateTime(_now);
        HistoryDayResponse Row(int offset, int amount, bool known = true) => new()
        {
            Date = day.AddDays(offset).ToString("yyyy-MM-dd"), EventCount = 1, GoalKnown = known,
            ConsumedMl = amount, GoalMl = known ? 2000 : 0
        };
        HistoryDayResponse[] days = [Row(0, 1000), Row(-1, 2200), Row(-2, 2000), Row(-4, 2000, false), Row(-7, 2000)];
        var stats = DrinkStats.Calculate(days, day, 7);
        Assert.Equal(new DrinkStats(4, 1800, 2, 3), stats);
        Assert.Equal(2, DrinkStats.Streak(days, day));
        var csv = DrinkStats.Csv(days);
        Assert.Contains("2000,,1,未知", csv);
        Assert.Contains("2200,2000,1,是", csv);
        Assert.Equal(5, DrinkStats.Calculate(days, day, 30).Recorded);
    }

    [Fact]
    public async Task NudgeRespectsPersonalScheduleAndDoesNotLogWater()
    {
        var phone = new Phone();
        using var http = new HttpClient(phone);
        using var engine = Open(http);
        Assert.Equal("accepted", (await engine.NudgeAsync()).State);
        Assert.Equal("limited", (await engine.NudgeAsync()).State);
        Assert.Equal(0, engine.TodayRecords().ConsumedMl);
        _now = _now.Date.AddHours(12);
        Assert.Equal("skipped", (await engine.NudgeAsync()).State);
        _now = _now.Date.AddHours(15);
        phone.Code = HttpStatusCode.Unauthorized;
        var result = await engine.NudgeAsync();
        Assert.Equal("failed", result.State);
        Assert.Contains("认证", result.Message);
        Assert.Equal(_now.Date.AddHours(11), result.ChannelAcceptedAt);
        Assert.DoesNotContain("test-only", File.ReadAllText(Path.Combine(_dir, "delivery.json")));
    }

    [Fact]
    public void OfflineCacheRollsDayAndUsesHomeCupOnHoliday()
    {
        _now = new DateTime(2026, 12, 31, 14, 0, 0);
        Store.SaveSettings(new UserSettings { ChinaHolidays = true, WorkCupCapacityMl = 250, HomeCupCapacityMl = 450 });
        using var engine = Open();
        engine.LogDrink(250, "manual");
        using var api = new ReminderApiClient("http://localhost", "cache-test");
        DrinkOutbox Cache() => new(api, _dir, "http://localhost", "cache-test", () => _now);
        Cache().Remember(engine.Status());
        var today = Cache().OfflineStatus()!;
        Assert.Equal(250, today.ConsumedMl);
        Assert.Equal(250, FloatingWidgetView.CurrentCupMl(today));
        _now = _now.AddDays(1);
        var holiday = Cache().OfflineStatus()!;
        Assert.Equal("2027-01-01", holiday.Date);
        Assert.Equal(0, holiday.ConsumedMl);
        Assert.Null(holiday.LastDrinkAt);
        Assert.Equal(450, FloatingWidgetView.CurrentCupMl(holiday));
    }

    [Fact]
    public async Task UnreadableQueueIsNeverSilentlyReplaced()
    {
        using var engine = Open();
        var network = new Network(engine) { Offline = true };
        using var http = new HttpClient(network);
        using var api = new ReminderApiClient("http://localhost", "test", http);
        DrinkOutbox Queue() => new(api, _dir, "http://localhost", "alpha", () => _now);
        await Queue().DrinkAsync(100);
        var path = Directory.GetFiles(_dir, "pending.json", SearchOption.AllDirectories).Single();
        File.WriteAllText(path, "{damaged");
        Assert.False((await Queue().DrinkAsync(300)).Saved);
        Assert.Equal("{damaged", File.ReadAllText(path));
    }

    [Fact]
    public async Task DamagedYesterdayDoesNotDisableTodaysScheduler()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "records"));
        File.WriteAllText(Path.Combine(_dir, "records", "2026-11-02.json"), "{damaged");
        using var engine = Open();
        await engine.TickAsync();
        Assert.NotNull(engine.Status().DesktopAlert);
        var op = new SyncOperation { Id = Guid.NewGuid(), Date = DateKey, Kind = "drink", AmountMl = 220 };
        Assert.True(engine.TrySyncOperations(new() { Operations = [op] }, out _, out _, out _));
        Assert.Equal(220, engine.TodayRecords().ConsumedMl);
        Assert.Equal("{damaged", File.ReadAllText(Path.Combine(_dir, "records", "2026-11-02.json")));
    }

    [Fact]
    public void PriorReceiptCacheRejectsCrossDateReplay()
    {
        using var engine = Open();
        var op = new SyncOperation { Id = Guid.NewGuid(), Date = DateKey, Kind = "drink", AmountMl = 123 };
        Assert.True(engine.TrySyncOperations(new() { Operations = [op] }, out _, out _, out _));
        _now = _now.AddDays(1);
        op.Date = DateKey;
        for (var repeat = 0; repeat < 2; repeat++)
        {
            Assert.False(engine.TrySyncOperations(new() { Operations = [op] }, out _, out _, out var conflict));
            Assert.True(conflict);
        }
        Assert.Equal(0, engine.Status().ConsumedMl);
    }

    [Fact]
    public void ManualCupsMayExceedGoalWithoutStartingNewReminders()
    {
        using var engine = Open();
        Assert.Equal(1900, engine.LogDrink(1900, "custom"));
        Assert.Equal(300, engine.LogDrink(null, "desktop"));
        Assert.Equal(2200, engine.Status().ConsumedMl);
        Assert.Null(engine.Status().NextReminder);
    }

    private sealed class Network(ReminderEngine engine) : HttpMessageHandler
    {
        public bool Offline, LoseReply;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Offline) throw new HttpRequestException("offline");
            var batch = await request.Content!.ReadFromJsonAsync<SyncOperationsRequest>(ct);
            var ok = engine.TrySyncOperations(batch, out var result, out var error, out _);
            if (LoseReply) { LoseReply = false; throw new HttpRequestException("lost"); }
            return ok ? new(HttpStatusCode.OK) { Content = JsonContent.Create(result) }
                : new(HttpStatusCode.Conflict) { Content = JsonContent.Create(new { error }) };
        }
    }

    [Fact]
    public async Task OutboxRecoversAfterCommitWithLostResponseAndAllowsOverGoal()
    {
        using var engine = Open();
        var network = new Network(engine) { LoseReply = true };
        using var http = new HttpClient(network);
        using var api = new ReminderApiClient("http://localhost", "test", http);
        DrinkOutbox Queue(string token) => new(api, _dir, "http://localhost", token, () => _now);
        var queue = Queue("alpha");
        Assert.True((await queue.DrinkAsync(2100)).Saved);
        Assert.Equal(1, queue.Count);
        Assert.Equal(0, Queue("beta").Count);
        var restart = Queue("alpha");
        await restart.FlushAsync();
        Assert.Equal(0, restart.Count);
        Assert.Single(engine.TodayRecords().Events);
        Assert.Equal(2100, engine.Status().ConsumedMl);
        Assert.Null(engine.Status().NextReminder);
        Assert.True((await restart.DrinkAsync(100)).Saved);
        Assert.Equal(2200, engine.Status().ConsumedMl);
        Assert.True((await restart.UndoAsync(restart.LastDrink)).Saved);
        Assert.Equal(2100, engine.Status().ConsumedMl);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UndoAfterConcurrentChangeKeepsTheUpdatedLedger(bool edit)
    {
        using var engine = Open();
        using var http = new HttpClient(new Network(engine));
        using var api = new ReminderApiClient("http://localhost", "test", http);
        var queue = new DrinkOutbox(api, _dir, "http://localhost", "alpha", () => _now);
        var drink = (await queue.DrinkAsync(300)).Undo!;
        if (edit) Assert.True(engine.TryEditRecord(drink.Id, 450, out _));
        else Assert.True(engine.TrySetTodayTotal(0, out _, out _));
        Assert.False((await queue.UndoAsync(drink)).Saved);
        Assert.Contains(engine.TodayRecords().Events, e => e.Id == drink.Id);
        engine.LogDrink(100, "desktop");
        Assert.Equal(edit ? 550 : 100, engine.Status().ConsumedMl);
    }

    [Fact]
    public async Task DuplicateNotificationOnSecondDesktopHasNoUndo()
    {
        using var engine = Open();
        await engine.TickAsync();
        var alert = engine.Status().DesktopAlert!;
        using var http = new HttpClient(new Network(engine));
        using var api = new ReminderApiClient("http://localhost", "test", http);
        DrinkOutbox Device(string root) => new(api, Path.Combine(_dir, root), "http://localhost", "alpha", () => _now);
        Assert.True((await Device("one").DrinkAsync(alert.SuggestedMl, alert: alert.Key)).Saved);
        var other = Device("two");
        var response = await other.DrinkAsync(alert.SuggestedMl, alert: alert.Key);
        Assert.Null(response.Undo);
        Assert.False(other.CanUndo);
        Assert.Single(engine.TodayRecords().Events);
    }

    [Fact]
    public async Task OfflineBackfillAndUndoKeepOriginalDateAndTarget()
    {
        using var engine = Open();
        var network = new Network(engine) { Offline = true };
        using var http = new HttpClient(network);
        using var api = new ReminderApiClient("http://localhost", "test", http);
        var queue = new DrinkOutbox(api, _dir, "http://localhost", "alpha", () => _now);
        var backfill = _now.AddDays(-1);
        await queue.DrinkAsync(200, backfill);
        var drink = await queue.DrinkAsync(500);
        Assert.True((await queue.UndoAsync(drink.Undo)).Saved);
        Assert.Equal(3, queue.Count);
        network.Offline = false;
        _now = _now.AddDays(1);
        await queue.FlushAsync();
        Assert.Equal(0, queue.Count);
        Assert.Empty(engine.TodayRecords().Events);
        Assert.Empty(engine.RecordsFor(_now.AddDays(-1).ToString("yyyy-MM-dd"))!.Events);
        var item = Assert.Single(engine.RecordsFor(backfill.ToString("yyyy-MM-dd"))!.Events);
        Assert.Equal(200, item.AmountMl);
        Assert.Equal(backfill, DateTime.Parse(item.At, CultureInfo.InvariantCulture));
    }
}
