using System.Text.Json;

namespace WaterReminder.Services;

public sealed partial class StorageService
{
    private sealed record CachedReceipts(DateTime Modified, long Length, Dictionary<Guid, SyncOperationReceipt> Values);
    private readonly Dictionary<string, CachedReceipts> _receipts = new();

    // Called under the owning engine lock. Other days matter only for detecting
    // a reused operation ID. Don't load all historical events on every desktop click.
    internal Dictionary<Guid, SyncOperationReceipt> PriorReceipts(IReadOnlyDictionary<string, DailyRecord> requested)
    {
        var result = new Dictionary<Guid, SyncOperationReceipt>();
        void Include(Dictionary<Guid, SyncOperationReceipt>? values)
        {
            if (values is null) return;
            foreach (var pair in values) result[pair.Key] = pair.Value;
        }

        foreach (var day in requested.Values) Include(day.SyncReceipts);
        var found = new HashSet<string>();
        if (Directory.Exists(RecordsDirectory))
        {
            foreach (var path in Directory.EnumerateFiles(RecordsDirectory, "*.json"))
            {
                var key = Path.GetFileNameWithoutExtension(path);
                if (!IsDayName(key) || requested.ContainsKey(key)) continue;
                found.Add(key);
                var file = new FileInfo(path);
                try
                {
                    if (!_receipts.TryGetValue(key, out var entry) ||
                        entry.Modified != file.LastWriteTimeUtc || entry.Length != file.Length)
                    {
                        var day = ReadWithBackup<DailyRecord>(path);
                        entry = new(file.LastWriteTimeUtc, file.Length, day.SyncReceipts ?? []);
                        _receipts[key] = entry;
                    }
                    Include(entry.Values);
                }
                catch (JsonException)
                {
                    // ReadWithBackup has already logged the damage. A different
                    // unreadable day must not prevent recording today's water.
                    if (_receipts.TryGetValue(key, out var last)) Include(last.Values);
                }
            }
        }
        foreach (var stale in _receipts.Keys.Where(k => !found.Contains(k)).ToArray()) _receipts.Remove(stale);
        foreach (var day in ReadLegacyDays(LegacyRecordsPath))
            if (!found.Contains(day.Date) && !requested.ContainsKey(day.Date)) Include(day.SyncReceipts);
        return result;
    }
}
