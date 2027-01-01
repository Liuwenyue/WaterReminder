using System.Globalization;

namespace WaterReminder.Services;

public sealed partial class ReminderEngine
{
    private DateOnly? _backedUp;

    private void BackupDaily(DateTime now)
    {
        var today = DateOnly.FromDateTime(now);
        if (_backedUp == today) return;
        _storage.EnsureDayBackup(today.AddDays(-1));
        _storage.EnsureDayBackup(today);
        _backedUp = today;
    }

    // Only restore missing events. Never replace a live ledger, replay receipts, or copy settings.
    public TodayRecordsResponse? Recover(string key, Guid? eventId = null)
    {
        lock (_gate)
        {
            EnsureActiveLocked();
            var now = RefreshLocked();
            var today = DateOnly.FromDateTime(now);
            if (!DateOnly.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                || date > today || date <= today.AddDays(-StorageService.MaxRecordDays)) return null;
            var saved = _storage.Archive(date);
            var live = _storage.LoadDailyRecord(date);
            var active = live.Events.Select(e => e.Id).ToHashSet();
            saved.Events.RemoveAll(e => active.Contains(e.Id));
            if (eventId is null) return MapRecords(saved, false);
            if (saved.Events.SingleOrDefault(e => e.Id == eventId) is not { } item) return null;
            var sum = live.Events.Sum(e => (long)e.AmountMl) + item.AmountMl;
            if (sum is < 0 or > WaterCalculator.MaxDailyTotalMl) return null;
            live.Events.Add(item);
            live.GoalSnapshotMl ??= saved.GoalSnapshotMl;
            if (today == date) live.CancelAlert();
            _storage.SaveDailyRecord(live);
            if (today == date)
            {
                ClearDesktop();
                _push.RetractRemindersBestEffort();
                _progress.Reload();
            }
            return MapRecords(live, today == date);
        }
    }
}
