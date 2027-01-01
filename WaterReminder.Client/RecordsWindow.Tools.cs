using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using WaterReminder.Services;

namespace WaterReminder.Client;

public partial class RecordsWindow
{
    private readonly System.Windows.Threading.DispatcherTimer _backfillTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private SyncOperation? _lastBackfill;

    private Task RefreshAfterChangeAsync() => Task.WhenAll(ReloadAsync(), LoadHistoryAsync(),
        FamilyPanel.Visibility == Visibility.Visible ? LoadProgressAsync() : Task.CompletedTask);

    private void EndBackfillUndo()
    {
        _backfillTimer.Stop();
        _lastBackfill = null;
        UndoBackfillButton.Visibility = Visibility.Collapsed;
    }

    private async void UndoBackfill_Click(object sender, RoutedEventArgs e)
    {
        if (_member is not null || Outbox is null || _lastBackfill is not { } op || !_clicks.Enter()) return;
        try
        {
            EndBackfillUndo();
            var result = await Outbox.UndoAsync(op);
            if (_closed || _member is not null || op.Date != _selected.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) return;
            if (result.Saved && Outbox.Count == 0) await RefreshAfterChangeAsync();
            else SummaryText.Text = result.Message;
        }
        finally { _clicks.Exit(); }
    }

    private string FormatStats(int days)
    {
        var stats = DrinkStats.Calculate(_history.Values, _today, days);
        return $"近 {days} 天 · 记录 {stats.Recorded} 天 · 日均 {stats.AverageMl:N0} ml · 达标率 {stats.Rate}";
    }

    private static string DescribeDelivery(MemberPushFeedback feedback)
    {
        var last = feedback.ChannelAcceptedAt?.ToString("MM-dd HH:mm") ?? "暂无";
        return $"手机提醒 · 上次渠道接收 {last}\n{feedback.AttemptedAt:MM-dd HH:mm} {feedback.Message}";
    }

    private async void Nudge_Click(object sender, RoutedEventArgs e)
    {
        if (_member is not { } member || MemberPicker.SelectedItem is not MemberOption option ||
            option.Member.Id != member || option.Member.Archived || !_clicks.Enter()) return;
        try
        {
            if (!ConfirmDialog.Ask(this, $"提醒 {option.Member.Name} 喝水？",
                "将向该成员的手机发送一次关心提醒，不会修改饮水量。", "发送")) return;
            if (_member != member || _closed) return;
            NudgeButton.IsEnabled = false;
            var result = await _api.NudgeAsync(member);
            if (_member != member || _closed) return;
            await LoadProgressAsync();
            if (_member == member) FamilyProgressText.Text = result.Value?.Message ?? result.Error ?? "发送失败";
        }
        finally { _clicks.Exit(); UpdateMemberActions(); }
    }

    private async void Backfill_Click(object sender, RoutedEventArgs e)
    {
        if (_member is not null || Outbox is null || !_clicks.Enter()) return;
        try
        {
            var date = _selected;
            var now = ShanghaiClock.Now();
            var initial = date == DateOnly.FromDateTime(now) ? now : date.ToDateTime(new TimeOnly(12, 0));
            var clock = new TimeWindow($"{date:yyyy-MM-dd} · 选择补记时间", initial) { Owner = this };
            if (clock.ShowDialog() != true) return;
            var at = date.ToDateTime(TimeOnly.FromTimeSpan(clock.Time));
            if (at > ShanghaiClock.Now()) { SummaryText.Text = "补记时间不能晚于现在。"; return; }
            var amount = new AmountWindow(_cupMl, _cupMl, $"{at:MM-dd HH:mm} · 补记", "补记") { Owner = this };
            if (amount.ShowDialog() != true || date != _selected || _member is not null) return;
            var result = await Outbox.DrinkAsync(amount.AmountMl, at);
            if (_closed || date != _selected || _member is not null) return;
            if (result.Undo is { } op)
            {
                EndBackfillUndo();
                _lastBackfill = op;
                UndoBackfillButton.Visibility = Visibility.Visible;
                _backfillTimer.Start();
            }
            if (result.Saved && Outbox.Count == 0) await RefreshAfterChangeAsync();
            else SummaryText.Text = result.Message;
        }
        finally { _clicks.Exit(); }
    }

    private async void Recovery_Click(object sender, RoutedEventArgs e)
    {
        if (_member is not null || !_clicks.Enter()) return;
        try
        {
            if (Outbox?.Count > 0) { SummaryText.Text = "请等本机记录同步后再恢复。"; return; }
            var date = _selected;
            var key = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var result = await _api.DeletedAsync(key);
            if (_closed || _member is not null || date != _selected) return;
            if (result.Value?.Events is not { Count: > 0 } events)
            {
                SummaryText.Text = result.Error ?? "所选日期没有可恢复的记录。";
                return;
            }
            var menu = ClientTheme.Menu();
            menu.PlacementTarget = RecoveryButton;
            foreach (var item in events.OrderByDescending(x => x.At))
            {
                var label = $"{item.At.Replace('T', ' ')}  ·  {item.AmountMl:+0;-0;0} ml";
                var entry = new MenuItem { Header = label };
                entry.Click += async (_, _) =>
                {
                    if (_closed || _member is not null || date != _selected || !_clicks.Enter()) return;
                    try
                    {
                        if (!ConfirmDialog.Ask(this, "恢复这条记录？", label + "，保留其他记录。", "恢复")) return;
                        var saved = await _api.RestoreAsync(key, item.Id);
                        if (_closed || date != _selected || _member is not null) return;
                        if (!saved.Ok) { SummaryText.Text = saved.Error ?? "恢复失败"; return; }
                        await RefreshAfterChangeAsync();
                    }
                    finally { _clicks.Exit(); }
                };
                menu.Items.Add(entry);
            }
            menu.IsOpen = true;
        }
        finally { _clicks.Exit(); }
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (!ExportButton.IsEnabled || !_clicks.Enter()) return;
        try
        {
            var csv = DrinkStats.Csv(_history.Values);
            var save = new Microsoft.Win32.SaveFileDialog
            {
                FileName = $"饮水汇总-{_today:yyyyMMdd}.csv", Filter = "CSV 文件|*.csv", OverwritePrompt = true
            };
            if (save.ShowDialog(this) != true) return;
            File.WriteAllText(save.FileName, csv, new UTF8Encoding(true));
            SummaryText.Text = $"已导出 {Path.GetFileName(save.FileName)}";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SummaryText.Text = "无法保存文件，请关闭占用文件的程序或更换目录。";
        }
        finally { _clicks.Exit(); }
    }
}
