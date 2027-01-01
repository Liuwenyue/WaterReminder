using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WaterReminder.Services;

public sealed record DrinkResult(bool Saved, string Message, SyncOperation? Undo = null);

/// <summary>One FIFO per endpoint and account. Never change an operation after its first send.</summary>
public sealed class DrinkOutbox
{
    private readonly string _path;
    private readonly SemaphoreSlim _serial = new(1);
    private readonly ReminderApiClient _api;
    private readonly Func<DateTime> _now;
    private List<SyncOperation> _items = [];
    private bool _unreadable;
    public int Count => _items.Count;
    public long Revision { get; private set; }
    public string? Warning { get; private set; }
    public StatusResponse? Cached { get; private set; }
    public SyncOperation? LastDrink { get; private set; }
    private long _deadline;
    public bool CanUndo => LastDrink is not null && Environment.TickCount64 <= _deadline;

    public DrinkOutbox(ReminderApiClient api, string root, string server, string token, Func<DateTime>? now = null)
    {
        _api = api;
        _now = now ?? ShanghaiClock.Now;
        var scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(server.TrimEnd('/') + "\n" + token)));
        _path = Path.Combine(root, scope, "pending.json");
        try
        {
            if (File.Exists(_path))
            {
                _items = JsonSerializer.Deserialize<List<SyncOperation>>(File.ReadAllText(_path)) ?? throw new JsonException();
                if (_items.Any(x => x is null || x.Id == Guid.Empty || x.Kind is not ("drink" or "delete")))
                    throw new JsonException();
            }
        }
        catch (Exception ex) when (StorageError(ex))
        {
            _unreadable = true;
            Warning = "待同步文件无法读取，已保留原文件";
        }
        try
        {
            if (File.Exists(_path + ".status"))
                Cached = JsonSerializer.Deserialize<StatusResponse>(File.ReadAllText(_path + ".status"));
        }
        catch (Exception ex) when (StorageError(ex)) { }
    }

    private static bool StorageError(Exception ex) => ex is IOException or UnauthorizedAccessException or JsonException;

    private static void Write(string path, object value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        using (var stream = File.Create(temp))
        {
            JsonSerializer.Serialize(stream, value);
            stream.Flush(true);
        }
        File.Move(temp, path, true);
    }

    public void Remember(StatusResponse status)
    {
        if (status.GoalMl <= 0) return;
        var changed = Cached is null || Cached.Date != status.Date || Cached.ConsumedMl != status.ConsumedMl ||
            Cached.GoalMl != status.GoalMl || Cached.WorkCupMl != status.WorkCupMl ||
            Cached.HomeCupMl != status.HomeCupMl || Cached.CurrentCupMl != status.CurrentCupMl ||
            Cached.WorkStart != status.WorkStart || Cached.WorkEnd != status.WorkEnd ||
            Cached.ChinaHolidays != status.ChinaHolidays || !(Cached.WeeklyDays ?? []).SequenceEqual(status.WeeklyDays ?? []);
        Cached = status;
        if (!changed) return;
        try { Write(_path + ".status", status); }
        catch (Exception ex) when (StorageError(ex)) { }
    }

    public StatusResponse? OfflineStatus()
    {
        if (Cached is not { } cache) return null;
        // Keep confirmed totals separate from unacknowledged operations. A lost response
        // can mean the server has already counted the drink.
        var time = _now();
        var key = time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var sameDay = key == cache.Date;
        var active = cache.WeeklyDays is not { Length: 7 } days ||
            WaterCalculator.IsActiveDay(new UserSettings { ActiveDays = days, ChinaHolidays = cache.ChinaHolidays }, time);
        return new StatusResponse
        {
            Date = key, Now = time.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
            GoalMl = cache.GoalMl, ConsumedMl = sameDay ? cache.ConsumedMl : 0,
            WorkCupMl = cache.WorkCupMl, HomeCupMl = cache.HomeCupMl,
            WorkStart = cache.WorkStart, WorkEnd = cache.WorkEnd,
            CurrentCupMl = active ? 0 : cache.HomeCupMl,
            LastDrinkAt = sameDay ? cache.LastDrinkAt : null,
            RemindersPaused = sameDay && cache.RemindersPaused
        };
    }

    private void Replace(List<SyncOperation> items)
    {
        Write(_path, items);
        _items = items;
        Revision++;
    }

    public async Task<DrinkResult> DrinkAsync(int amount, DateTime? at = null, Guid? alert = null)
    {
        var time = at ?? _now();
        if (amount is < 1 or > 5000) return new(false, "请输入 1–5000 ml");
        var operation = new SyncOperation
        {
            Kind = "drink", Id = alert ?? Guid.NewGuid(), AmountMl = amount,
            Source = alert.HasValue ? "desktop-alert" : "desktop",
            Date = time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            At = alert.HasValue ? null : time.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)
        };
        return await SubmitAsync(operation);
    }

    public Task<DrinkResult> UndoAsync(SyncOperation? drink)
    {
        if (drink is null || !CanUndo || LastDrink?.Id != drink.Id)
            return Task.FromResult(new DrinkResult(false, "撤销已过期，请到记录页修改"));
        LastDrink = null;
        return SubmitAsync(new SyncOperation { Id = Guid.NewGuid(), Kind = "delete", Date = drink.Date, EventId = drink.Id,
            Source = "desktop-undo", AmountMl = drink.AmountMl });
    }

    public async Task FlushAsync()
    {
        if (_unreadable || Count == 0 || !await _serial.WaitAsync(0)) return;
        try { await DrainAsync(null); }
        catch (Exception ex) when (StorageError(ex)) { Warning = "无法更新待同步文件"; }
        finally { _serial.Release(); }
    }

    private async Task<DrinkResult> SubmitAsync(SyncOperation op)
    {
        await _serial.WaitAsync();
        try
        {
            if (_unreadable) return new(false, Warning!);
            if (_items.All(x => x.Id != op.Id)) Replace([.. _items, op]);
            var error = await DrainAsync(op.Id);
            if (error is not null) return new(false, error);
            var pending = _items.Any(x => x.Id == op.Id);
            if (op.Kind == "delete") return new(true, pending ? "撤销待同步" : "已撤销");
            LastDrink = op;
            _deadline = Environment.TickCount64 + 10000;
            return new(true, pending ? $"已暂存 {op.AmountMl} ml" : $"已记 {op.AmountMl} ml", op);
        }
        catch (Exception ex) when (StorageError(ex))
        {
            return new(false, _items.Any(x => x.Id == op.Id) ? "同步状态待确认，请勿重复操作" : "无法保存，请检查本地存储");
        }
        finally { _serial.Release(); }
    }

    private async Task<string?> DrainAsync(Guid? submitted)
    {
        string? failure = null;
        while (_items.Count > 0)
        {
            var op = _items[0];
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var result = await _api.SyncAsync(op, timeout.Token);
            if (result.Ok && result.Value?.Results is [{ Id: var id, Duplicate: var duplicate }] && id == op.Id)
            {
                Remember(result.Value.Status);
                // Two desktop clients can receive the same reminder. A replay should
                // not offer to undo the first device's drink on the second device.
                if (duplicate && op.Id == submitted && op.Source == "desktop-alert")
                    failure = "这条提醒已记过，未重复记账。";
            }
            else if (result.StatusCode is 400 or 409)
            {
                Warning = result.Error ?? "记录冲突，请检查账本";
                Write(Path.Combine(Path.GetDirectoryName(_path)!, $"rejected-{op.Id:N}.json"), new { op, Warning });
                if (op.Id == submitted) failure = Warning;
            }
            else
            {
                Warning = result.StatusCode switch
                {
                    401 or 403 => "访问码无效，记录仅保存在本机",
                    404 => "请升级服务器后同步",
                    429 => "暂时限流",
                    _ => "离线"
                };
                break;
            }
            Replace(_items.Skip(1).ToList());
            if (result.Ok) Warning = null;
        }
        return failure;
    }
}
