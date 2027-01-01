using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WaterReminder.Services;

namespace WaterReminder.Client;

internal partial class MainWindow
{
    private readonly DrinkOutbox _outbox;
    private bool _offline;
    private SyncOperation? _undo;
    private readonly DispatcherTimer _undoTimer = new() { Interval = TimeSpan.FromSeconds(10) };

    private void ConfigureShortcuts()
    {
        _undoTimer.Tick += (_, _) => EndUndo();
        Closed += (_, _) => _undoTimer.Stop();
        foreach (var button in new[] { DrinkButton, MiniDrink })
        {
            var menu = ClientTheme.Menu();
            foreach (var amount in new[] { 100, 200, 300, 500 })
            {
                var item = new MenuItem { Header = $"记录 {amount} ml" };
                item.Click += async (_, _) => await LogDrinkAsync(amount);
                menu.Items.Add(item);
            }
            button.ContextMenu = menu;
        }
        var pause = ClientTheme.Menu();
        foreach (var minutes in new[] { 5, 10, 15 })
        {
            var entry = new MenuItem { Header = $"{minutes} 分钟后再提醒" };
            entry.Click += async (_, _) =>
            {
                var result = await _api.SnoozeAsync(minutes);
                if (result.Value is { } status) ApplyStatus(status);
                else ShowSnack(result.Error ?? "无法延后提醒");
            };
            pause.Items.Add(entry);
        }
        pause.Items.Add(new Separator());
        foreach (var title in new[] { "暂停到午休结束", "暂停到下班", "暂停到指定时间…" })
        {
            var entry = new MenuItem { Header = title };
            entry.Click += async (_, _) => await PauseUntilAsync(title);
            pause.Items.Add(entry);
        }
        PauseButton.ContextMenu = pause;
        StatusPill.ContextMenu = pause;
        Card.ToolTip = "饮水进度";
        Card.ToolTipOpening += (_, _) =>
        {
            if (_status is not { } s) return;
            var now = ShanghaiClock.Now();
            var last = s.LastDrinkAt is { } time ? time.ToString("MM-dd HH:mm") : "今天暂无记录";
            var next = !_offline && !s.RemindersPaused && DateTime.TryParse(s.NextReminder, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var at) && (s.WeeklyDays is not { Length: 7 } week || WaterCalculator.IsActiveDay(
                    new UserSettings { ActiveDays = week, ChinaHolidays = s.ChinaHolidays }, now))
                ? $"{at:HH:mm}（{Math.Max(0, Math.Ceiling((at - now).TotalMinutes))} 分钟后）" : "暂无";
            Card.ToolTip = $"上次饮水  {last}\n下次提醒  {next}" + (_outbox.Count > 0 ? "\n" + QueueLabel() : "");
        };
    }

    private async Task PauseUntilAsync(string title)
    {
        var result = await _api.GetSettingsAsync();
        if (result.Value is not { } settings) { ShowSnack(result.Error ?? "无法读取设置"); return; }
        var now = ShanghaiClock.Now();
        TimeSpan time;
        if (title == "暂停到指定时间…")
        {
            var dialog = new TimeWindow(title, now.AddMinutes(30)) { Owner = this };
            if (dialog.ShowDialog() != true) return;
            time = dialog.Time;
        }
        else
        {
            var lunch = title == "暂停到午休结束";
            if (lunch && !settings.LunchEnabled) { ShowSnack("尚未开启午休"); return; }
            if (!SettingsEditor.TryParseClock(lunch ? settings.LunchEnd : settings.WorkEnd, out time)) return;
        }
        if (time <= now.TimeOfDay) { ShowSnack("请选择今天尚未到达的时间"); return; }
        var change = SettingsEditor.FromResponse(settings);
        change.PauseOnly = change.RemindersPaused = true;
        change.PauseUntil = (now.Date + time).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
        var saved = await _api.SaveSettingsAsync(change);
        if (!saved.Ok) ShowSnack(saved.Error ?? "暂停失败");
        await RefreshAsync();
    }

    private string QueueLabel() => (_outbox.Warning ?? (_offline ? "离线" : "同步中")) +
        (_outbox.Count > 0 ? $" · {_outbox.Count} 条待同步" : "");

    internal void PresentDrink(DrinkResult result)
    {
        EndUndo();
        if (result.Undo is not { } drink)
        {
            ShowLatestProgress();
            ShowSnack(result.Message);
            return;
        }
        _undo = drink;
        UndoButton.Content = MiniUndo.Content = result.Message + " · 撤销";
        UndoButton.Visibility = MiniUndo.Visibility = Visibility.Visible;
        MiniStatus.Visibility = Visibility.Collapsed;
        _undoTimer.Start();
        ShowLatestProgress();
    }

    private void ShowLatestProgress()
    {
        _offline = _outbox.Count > 0;
        if ((_offline ? _outbox.OfflineStatus() : _outbox.Cached) is { } progress) ApplyStatus(progress);
        else if (_offline) StatusText.Text = MiniStatus.Text = QueueLabel();
    }

    private void EndUndo()
    {
        _undoTimer.Stop();
        _undo = null;
        UndoButton.Visibility = MiniUndo.Visibility = Visibility.Collapsed;
        MiniStatus.Visibility = Visibility.Visible;
    }

    private async void Undo_Click(object sender, RoutedEventArgs e)
    {
        var previous = _undo ?? _outbox.LastDrink;
        EndUndo();
        var result = await _outbox.UndoAsync(previous);
        ShowLatestProgress();
        ShowSnack(result.Message);
    }
}
