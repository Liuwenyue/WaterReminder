using System.Globalization;
using System.Text.Json;

namespace WaterReminder.Services;

public sealed partial class StorageService
{
    private string ArchiveDirectory => Path.Combine(_directory, "backups");
    private string ArchivePath(string key) => Path.Combine(ArchiveDirectory, key + ".json");

    // One event archive per Shanghai date. Removed events survive subsequent saves.
    private void ArchiveDay(DailyRecord day, string key)
    {
        if (day.Events.Count == 0) return;
        var path = ArchivePath(key);
        var copy = File.Exists(path) ? ReadWithBackup<DailyRecord>(path) : new DailyRecord { Date = key };
        var byId = copy.Events.ToDictionary(item => item.Id);
        var changed = day.GoalSnapshotMl.HasValue && copy.GoalSnapshotMl != day.GoalSnapshotMl;
        foreach (var item in day.Events)
        {
            if (byId.TryGetValue(item.Id, out var old) && old.AmountMl == item.AmountMl &&
                old.At == item.At && old.Source == item.Source) continue;
            byId[item.Id] = item;
            changed = true;
        }
        if (!changed) return;
        copy.GoalSnapshotMl = day.GoalSnapshotMl ?? copy.GoalSnapshotMl;
        copy.Events = byId.Values.ToList();
        AtomicWrite(path, JsonSerializer.Serialize(copy, _options));
    }

    internal void EnsureDayBackup(DateOnly date)
    {
        var key = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        try { ArchiveDay(LoadDailyRecord(date), key); }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.Warning($"Cannot archive {key}: {error.GetType().Name}");
        }
    }

    internal DailyRecord Archive(DateOnly date)
    {
        var key = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var path = ArchivePath(key);
        return File.Exists(path) ? ReadWithBackup<DailyRecord>(path) : new DailyRecord { Date = key };
    }
}
