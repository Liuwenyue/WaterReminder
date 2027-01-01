using System.Globalization;
using System.Text;

namespace WaterReminder.Services;

public sealed record DrinkStats(int Recorded, int AverageMl, int Achieved, int Known)
{
    public string Rate => Known == 0 ? "—" : $"{Achieved * 100.0 / Known:0}%";

    private static bool Done(HistoryDayResponse day) =>
        day.GoalKnown && day.GoalMl > 0 && day.ConsumedMl >= day.GoalMl;

    public static DrinkStats Calculate(IEnumerable<HistoryDayResponse> history, DateOnly today, int days)
    {
        if (days < 1) throw new ArgumentOutOfRangeException(nameof(days));
        var list = history.Where(d => DateOnly.TryParseExact(d.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date) && date <= today && date > today.AddDays(-days) && d.EventCount > 0).ToList();
        return new(list.Count, list.Count == 0 ? 0 : (int)Math.Round(list.Average(d => d.ConsumedMl)),
            list.Count(Done), list.Count(d => d.GoalKnown && d.GoalMl > 0));
    }

    public static int Streak(IEnumerable<HistoryDayResponse> history, DateOnly today)
    {
        var completed = history.Where(Done).Select(d => d.Date).ToHashSet();
        bool Has(DateOnly d) => completed.Contains(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        var day = Has(today) ? today : today.AddDays(-1);
        var count = 0;
        while (Has(day)) { count++; day = day.AddDays(-1); }
        return count;
    }

    public static string Csv(IEnumerable<HistoryDayResponse> days)
    {
        var text = new StringBuilder("日期,饮水量(ml),目标(ml),记录数,是否达标\r\n");
        foreach (var day in days.OrderBy(d => d.Date, StringComparer.Ordinal))
        {
            if (!DateOnly.TryParseExact(day.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) continue;
            var goal = day.GoalKnown ? day.GoalMl.ToString(CultureInfo.InvariantCulture) : "";
            var done = day.GoalKnown ? (Done(day) ? "是" : "否") : "未知";
            text.Append(CultureInfo.InvariantCulture, $"{day.Date},{day.ConsumedMl},{goal},{day.EventCount},{done}\r\n");
        }
        return text.ToString();
    }
}
