using System.Drawing;
using System.Globalization;
using System.Threading;
using System.Windows.Forms;
using WaterReminder;
using WaterReminder.Services;

namespace WaterReminder.Client;

/// <summary>
/// Tray icon and desktop toasts. Scheduling and phone push stay on the server.
/// Toasts are shown only while <see cref="DesktopToastPolicy"/> allows them (work hours).
/// </summary>
internal sealed partial class TrayApplicationContext : ApplicationContext
{
    private readonly NotifyIcon _tray;
    private readonly ReminderApiClient _api;
    private readonly ClientConfig _config;
    private readonly SshTunnelManager? _tunnel;
    private readonly EventWaitHandle _showEvent;
    private readonly RegisteredWaitHandle _showWait;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly Icon _icon;
    private readonly ToolStripMenuItem _pause30;
    private readonly ToolStripMenuItem _pauseToday;
    private readonly ToolStripMenuItem _resume;
    private MainWindow? _window;
    private string? _lastAlertId;
    private bool _clickLogsDrink;
    private DesktopAlertResponse? _balloonAlert;
    private readonly DrinkOutbox _outbox;
    private bool _refreshing;
    private DateTime _lastDrinkUtc = DateTime.MinValue;
    private bool _drinkRequestInFlight;
    private int _actionBusy;
    private bool _settingsHoldsWindow;
    private bool _paused;

    public TrayApplicationContext(ClientConfig config, SshTunnelManager? tunnel, EventWaitHandle showEvent)
    {
        _config = config;
        _tunnel = tunnel;
        _showEvent = showEvent;
        _api = new ReminderApiClient(config.ServerUrl, config.ApiToken);
        _outbox = config.Outbox(_api);
        _icon = LoadIcon();
        _tray = new NotifyIcon
        {
            Icon = _icon,
            Visible = true,
            Text = "喝水提醒",
        };

        var menu = new ContextMenuStrip();
        menu.Renderer = new FluentMenuRenderer();
        menu.Items.Add("打开悬浮窗", null, (_, _) => ShowFloating());
        menu.Items.Add("今天状态", null, async (_, _) => await RefreshAsync(announceStatus: true));
        menu.Items.Add("记录一杯", null, async (_, _) => await RunMenuAsync(LogDrinkAsync));
        var undo = menu.Items.Add("撤销上一杯", null, async (_, _) => await RunMenuAsync(async () =>
        {
            var result = await _outbox.UndoAsync(_outbox.LastDrink);
            ShowBalloon(result.Message, "喝水提醒", false);
            _window?.PresentDrink(result);
            await RefreshAsync(false);
        }));
        menu.Opening += (_, _) => undo.Enabled = _outbox.CanUndo;
        var snooze = new ToolStripMenuItem("稍后提醒");
        foreach (var minutes in new[] { 5, 10, 15 })
            snooze.DropDownItems.Add($"{minutes} 分钟后", null, async (_, _) => await RunMenuAsync(async () =>
            {
                var result = await _api.SnoozeAsync(minutes);
                ShowBalloon(result.Value?.StatusText ?? result.Error ?? "无法延后提醒", "喝水提醒", false);
                await RefreshAsync(false);
            }));
        menu.Items.Add(snooze);
        menu.Items.Add(new ToolStripSeparator());
        _pause30 = new ToolStripMenuItem("暂停 30 分钟", null, async (_, _) => await RunMenuAsync(() => PauseAsync(TimeSpan.FromMinutes(30))));
        _pauseToday = new ToolStripMenuItem("今日暂停", null, async (_, _) => await RunMenuAsync(() => PauseAsync(null)));
        _resume = new ToolStripMenuItem("恢复提醒", null, async (_, _) => await RunMenuAsync(ResumeAsync)) { Enabled = false };
        menu.Items.Add(_pause30);
        menu.Items.Add(_pauseToday);
        menu.Items.Add(_resume);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("设置", null, (_, _) => OpenSettingsFromUi());
        AddUpdateMenu(menu);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => ExitThread());
        _tray.ContextMenuStrip = menu;
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ShowFloating();
        };
        _tray.BalloonTipClicked += async (_, _) =>
        {
            if (!_clickLogsDrink) return;
            _clickLogsDrink = false;
            await LogDrinkAsync(_balloonAlert);
        };

        _timer = new System.Windows.Forms.Timer { Interval = 20_000 };
        _timer.Tick += async (_, _) =>
        {
            CheckUpdatesIfDue();
            await RefreshAsync(announceStatus: false);
        };
        _timer.Start();
        var startup = new System.Windows.Forms.Timer { Interval = 200 };
        startup.Tick += (_, _) =>
        {
            startup.Stop();
            startup.Dispose();
            if (_exiting) return;
            if (_config.FloatingWindow) ShowFloating();
            CheckUpdatesIfDue();
        };
        startup.Start();

        var sync = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _showWait = ThreadPool.RegisterWaitForSingleObject(
            _showEvent,
            (_, _) => sync.Post(__ => ShowFloating(), null),
            null,
            Timeout.Infinite,
            false);

        if (_tunnel?.Connecting == true)
            SetTip("连接服务器中…");
        _ = RefreshAsync(announceStatus: false);
    }

    private void OpenSettingsFromUi()
    {
        if (System.Threading.Interlocked.CompareExchange(ref _actionBusy, 1, 0) != 0) return;
        if (_window is { } window)
        {
            if (!window.TryBeginAction())
            {
                System.Threading.Interlocked.Exchange(ref _actionBusy, 0);
                return;
            }
            _settingsHoldsWindow = true;
            window.SetSettingsEnabled(false);
        }
        var ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _ = OpenSettingsAsync(ui);
    }

    private async Task RunMenuAsync(Func<Task> action)
    {
        if (System.Threading.Interlocked.CompareExchange(ref _actionBusy, 1, 0) != 0) return;
        try { await action().ConfigureAwait(false); }
        finally { System.Threading.Interlocked.Exchange(ref _actionBusy, 0); }
    }

    private async Task OpenSettingsAsync(SynchronizationContext ui)
    {
        try {
        ClientSettingsResponse? current = null;
        var now = ShanghaiClock.Now();
        var consumed = 0;
        string? error = null;
        try
        {
            var settings = await _api.GetSettingsAsync().ConfigureAwait(false);
            if (!settings.Ok || settings.Value is null)
                error = settings.Error ?? "无法读取设置";
            else
            {
                current = settings.Value;
                var status = await _api.GetStatusAsync().ConfigureAwait(false);
                if (status.Ok && status.Value is not null
                    && DateTime.TryParse(status.Value.Now, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                {
                    now = parsed;
                    consumed = status.Value.ConsumedMl;
                }
            }
        }
        catch
        {
            error = "无法读取设置";
        }

        ui.Send(_ =>
        {
            if (error is not null || current is null)
            {
                ShowBalloon(error ?? "无法读取设置", "喝水提醒", logsDrink: false);
                return;
            }

            var window = new SettingsWindow(
                current,
                _config.FloatingWindow,
                ClientStartup.IsEnabled(),
                update => SaveSettingsAsync(update, ui),
                now,
                consumed,
                api: _api);
            window.ConfigureUpdates(_config.AutoCheckUpdates, _updates.CurrentTag);
            if (window.ShowDialog() == true)
            {
                _config.FloatingWindow = window.FloatingWindow;
                _config.AutoStart = window.AutoStart;
                _config.AutoCheckUpdates = window.AutoCheckUpdates;
                ClientStartup.SetEnabled(window.AutoStart);
                _config.Save();
                RefreshUpdateIndicators();
                CheckUpdatesIfDue();
                if (_config.FloatingWindow) ShowFloating();
                else HideFloating();
            }
        }, null);
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref _actionBusy, 0);
            if (_window is { } window)
            {
                void Enable() => window.SetSettingsEnabled(true);
                if (window.Dispatcher.CheckAccess()) Enable();
                else window.Dispatcher.Invoke(Enable);
                if (_settingsHoldsWindow)
                {
                    _settingsHoldsWindow = false;
                    window.EndAction();
                }
            }
        }
    }

    private async Task<string?> SaveSettingsAsync(SettingsUpdate update, SynchronizationContext ui)
    {
        var saved = await _api.SaveSettingsAsync(update).ConfigureAwait(false);
        if (!saved.Ok)
            return string.IsNullOrWhiteSpace(saved.Error) ? "保存失败" : saved.Error;
        ui.Post(_ => _ = RefreshAsync(announceStatus: false), null);
        return null;
    }

    private async Task PauseAsync(TimeSpan? forDuration)
    {
        var settings = await _api.GetSettingsAsync();
        if (!settings.Ok || settings.Value is null)
        {
            ShowBalloon(settings.Error ?? "无法读取设置", "喝水提醒", logsDrink: false);
            return;
        }

        var now = ShanghaiClock.Now();
        var status = await _api.GetStatusAsync();
        if (status.Ok && status.Value is not null
            && DateTime.TryParse(status.Value.Now, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            now = parsed;

        var update = SettingsEditor.FromResponse(settings.Value);
        update.PauseOnly = true;
        update.RemindersPaused = true;
        update.PauseUntil = forDuration is { } span
            ? now.Add(span).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)
            : now.Date.AddDays(1).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);

        var saved = await _api.SaveSettingsAsync(update);
        if (!saved.Ok)
        {
            ShowBalloon(saved.Error ?? "没能暂停提醒", "喝水提醒", logsDrink: false);
            return;
        }
        await RefreshAsync(announceStatus: false);
    }

    private async Task ResumeAsync()
    {
        var settings = await _api.GetSettingsAsync();
        if (!settings.Ok || settings.Value is null)
        {
            ShowBalloon(settings.Error ?? "无法读取设置", "喝水提醒", logsDrink: false);
            return;
        }
        var update = SettingsEditor.FromResponse(settings.Value);
        update.PauseOnly = true;
        update.RemindersPaused = false;
        update.PauseUntil = null;
        var saved = await _api.SaveSettingsAsync(update);
        if (!saved.Ok)
        {
            ShowBalloon(saved.Error ?? "没能恢复提醒", "喝水提醒", logsDrink: false);
            return;
        }
        await RefreshAsync(announceStatus: false);
    }

    private void UpdatePauseMenu(bool paused)
    {
        _paused = paused;
        _pause30.Enabled = !paused;
        _pauseToday.Enabled = !paused;
        _resume.Enabled = paused;
    }

    private void ShowFloating()
    {
        if (_window is null)
        {
            _window = new MainWindow(_api, _config, OpenSettingsFromUi);
            _window.UpdateRequested += ViewAvailableUpdate;
            _window.SetAvailableUpdate(VisibleUpdate);
        }
        if (!_window.IsVisible) _window.Show();
        _window.Activate();
    }

    private void HideFloating()
    {
        if (_window is { IsVisible: true }) _window.Hide();
    }

    private async Task RefreshAsync(bool announceStatus)
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            if (_tunnel?.Connecting == true && !await SshTunnelManager.PortOpenAsync(LocalPort()))
            {
                SetTip(_outbox.Count > 0 ? $"离线 · {_outbox.Count} 条待同步" : "连接服务器中…");
                return;
            }

            await _outbox.FlushAsync();
            var before = _outbox.Revision;
            var result = await _api.GetStatusAsync();
            if (before != _outbox.Revision) return;
            if (!result.Ok || result.Value is null)
            {
                if (result.StatusCode == 429)
                {
                    _timer.Interval = 60_000;
                    SetTip("请求太频繁，稍后再试");
                }
                else if (_outbox.Count > 0)
                    SetTip($"{_outbox.Warning ?? "离线"} · {_outbox.Count} 条待同步");
                else if (_tunnel?.Enabled == true)
                    SetTip("连接服务器中…");
                else
                    // ApiResult.Error is already a plain Chinese explanation
                    // (dead access code, no permission, bad server address…).
                    SetTip(string.IsNullOrWhiteSpace(result.Error) ? "无法连接服务器" : result.Error);
                return;
            }

            _timer.Interval = 20_000;

            var status = result.Value;
            _outbox.Remember(status);
            UpdatePauseMenu(status.RemindersPaused);
            if (_outbox.Count > 0)
            {
                SetTip($"{_outbox.Warning} · {_outbox.Count} 条待同步");
                return;
            }
            var tip = !string.IsNullOrWhiteSpace(status.CompactStatusText)
                ? status.CompactStatusText
                : status.StatusText;
            SetTip(string.IsNullOrWhiteSpace(tip) ? "喝水提醒" : tip);

            var alertId = status.DesktopAlert?.Id;
            if (!DesktopToastPolicy.ShouldToast(status.ShowDesktop, status.Phase, alertId, _lastAlertId))
            {
                if (announceStatus && !string.IsNullOrWhiteSpace(status.StatusText))
                    ShowBalloon(status.StatusText, "喝水提醒", logsDrink: false);
                return;
            }

            var alert = status.DesktopAlert!;
            _lastAlertId = alert.Id;
            _balloonAlert = alert;
            ShowBalloon(
                string.IsNullOrWhiteSpace(alert.Body) ? status.StatusText : alert.Body,
                string.IsNullOrWhiteSpace(alert.Title) ? "该喝水了" : alert.Title,
                logsDrink: true);
            await _api.AckDesktopAsync(alert.Id);
        }
        catch
        {
            SetTip(_tunnel?.Enabled == true ? "连接服务器中…" : "无法连接服务器");
        }
        finally { _refreshing = false; }
    }

    private int LocalPort()
        => _config.Tunnel?.LocalPort is > 0 and < 65536 ? _config.Tunnel.LocalPort : 8787;

    private Task LogDrinkAsync() => LogDrinkAsync(null);

    private async Task LogDrinkAsync(DesktopAlertResponse? alert)
    {
        if (_drinkRequestInFlight || DateTime.UtcNow - _lastDrinkUtc < TimeSpan.FromMilliseconds(350)) return;
        _lastDrinkUtc = DateTime.UtcNow;
        _drinkRequestInFlight = true;
        try
        {
            var current = _outbox.OfflineStatus() ?? (await _api.GetStatusAsync()).Value;
            if (current is null)
            {
                ShowBalloon("首次使用请先连接服务器读取杯量", "喝水提醒", false);
                return;
            }
            var amount = alert?.SuggestedMl ?? FloatingWidgetView.CurrentCupMl(current);
            var result = await _outbox.DrinkAsync(amount, alert: alert?.Key);
            _window?.PresentDrink(result);
            ShowBalloon(result.Message, result.Saved ? "饮水记录" : "喝水提醒", false);
            if (_outbox.Count == 0) await RefreshAsync(announceStatus: false);
        }
        catch
        {
            ShowBalloon("没能记下这一杯", "喝水提醒", logsDrink: false);
        }
        finally
        {
            _drinkRequestInFlight = false;
        }
    }

    private void ShowBalloon(string text, string title, bool logsDrink)
    {
        _clickLogsDrink = logsDrink;
        _tray.BalloonTipTitle = title;
        _tray.BalloonTipText = text;
        _tray.ShowBalloonTip(logsDrink ? 15_000 : 5_000);
    }

    private void SetTip(string text)
    {
        _lastTip = text;
        if (VisibleUpdate is { } tag) text = $"新版 {tag} · {text}";
        _tray.Text = text.Length <= 63 ? text : text[..63];
    }

    protected override void ExitThreadCore()
    {
        _exiting = true;
        _updates.Dispose();
        _timer.Stop();
        _timer.Dispose();
        _showWait.Unregister(null);
        _window?.ForceClose();
        _tray.Visible = false;
        _tray.Dispose();
        _icon.Dispose();
        _api.Dispose();
        _tunnel?.Dispose();
        base.ExitThreadCore();
    }

    /// <summary>
    /// Original tray icon: embedded Assets/app.ico at the small icon size.
    /// The tray is created before any window, so the WPF application has to exist
    /// before the pack URI can be read. Falls back to the system information icon.
    /// </summary>
    private static Icon LoadIcon()
    {
        try
        {
            ClientTheme.Ensure();
            var info = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
            if (info is not null)
            {
                using var stream = info.Stream;
                return new Icon(stream, SystemInformation.SmallIconSize);
            }
        }
        catch { }
        return SystemIcons.Information;
    }

    /// <summary>Tray menu uses the same light or dark colors as the floating window.</summary>
    private sealed class FluentMenuRenderer : ToolStripProfessionalRenderer
    {
        public FluentMenuRenderer() : base(new MenuColors()) { RoundedEdges = false; }

        private static Color ThemeColor(string key, byte red, byte green, byte blue)
        {
            ClientTheme.Ensure();
            if (System.Windows.Application.Current?.TryFindResource(key) is System.Windows.Media.SolidColorBrush brush)
            {
                var color = brush.Color;
                return Color.FromArgb(color.A, color.R, color.G, color.B);
            }
            return Color.FromArgb(red, green, blue);
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using var brush = new SolidBrush(ThemeColor("WindowBg", 0xFC, 0xFD, 0xFE));
            e.Graphics.FillRectangle(brush, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using var pen = new Pen(ThemeColor("Stroke", 0xE2, 0xE8, 0xF0));
            var bounds = e.AffectedBounds;
            bounds.Width -= 1;
            bounds.Height -= 1;
            e.Graphics.DrawRectangle(pen, bounds);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;
            var bounds = new Rectangle(4, 1, e.Item.Width - 8, e.Item.Height - 2);
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var path = Rounded(bounds, 4);
            using var brush = new SolidBrush(ThemeColor("AccentSoft", 0xE9, 0xF2, 0xFD));
            e.Graphics.FillPath(brush, path);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled
                ? ThemeColor("TextPrimary", 0x17, 0x21, 0x2F)
                : ThemeColor("TextTertiary", 0x89, 0x94, 0xA3);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            using var pen = new Pen(ThemeColor("Stroke", 0xE2, 0xE8, 0xF0));
            var y = e.Item.Height / 2;
            e.Graphics.DrawLine(pen, 12, y, e.Item.Width - 12, y);
        }

        private static System.Drawing.Drawing2D.GraphicsPath Rounded(Rectangle bounds, int radius)
        {
            var diameter = radius * 2;
            var path = new System.Drawing.Drawing2D.GraphicsPath();
            path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
            path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }

        private sealed class MenuColors : ProfessionalColorTable
        {
            public override Color ToolStripDropDownBackground => ThemeColor("WindowBg", 0xFC, 0xFD, 0xFE);
            public override Color MenuBorder => ThemeColor("Stroke", 0xE2, 0xE8, 0xF0);
            public override Color MenuItemBorder => Color.Transparent;
            public override Color MenuItemSelected => ThemeColor("AccentSoft", 0xE9, 0xF2, 0xFD);
            public override Color ImageMarginGradientBegin => ThemeColor("WindowBg", 0xFC, 0xFD, 0xFE);
            public override Color ImageMarginGradientMiddle => ThemeColor("WindowBg", 0xFC, 0xFD, 0xFE);
            public override Color ImageMarginGradientEnd => ThemeColor("WindowBg", 0xFC, 0xFD, 0xFE);
        }
    }
}
