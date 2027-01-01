namespace WaterReminder.Services;

// 国办发明电〔2025〕7号、〔2026〕10号。未列出的日期沿用个人每周设置。
public static class ChinaCalendar
{
    public static bool? Override(DateTime date) => (date.Year * 10000 + date.Month * 100 + date.Day) switch
    {
        20260104 or 20260214 or 20260228 or 20260509 or 20260920 or 20261010
            or 20270131 or 20270214 or 20270508 or 20270926 or 20271009 => true,
        >= 20260101 and <= 20260103 or >= 20260215 and <= 20260223 or >= 20260404 and <= 20260406
            or >= 20260501 and <= 20260505 or >= 20260619 and <= 20260621 or >= 20260925 and <= 20260927
            or >= 20261001 and <= 20261007 => false,
        >= 20270101 and <= 20270103 or >= 20270205 and <= 20270213 or >= 20270403 and <= 20270405
            or >= 20270501 and <= 20270505 or 20270609 or 20270915 or >= 20271001 and <= 20271007 => false,
        _ => null
    };
}
