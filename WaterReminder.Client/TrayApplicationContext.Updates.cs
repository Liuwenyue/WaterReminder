using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;
using WaterReminder.Services;

namespace WaterReminder.Client;

internal sealed partial class TrayApplicationContext
{
    private readonly ClientUpdateChecker _updates = new(
        typeof(TrayApplicationContext).Assembly.GetName().Version!,
        Path.Combine(Path.GetDirectoryName(ClientConfig.DefaultPath())!, "update-check.json"));
    private readonly ToolStripMenuItem _checkUpdates = new("检查更新…");
    private readonly ToolStripMenuItem _viewUpdate = new();
    private string _lastTip = "喝水提醒";
    private bool _exiting;
    private bool _updateDialogOpen;
    private string? VisibleUpdate => _config.AutoCheckUpdates ? _updates.AvailableTag : null;

    private void AddUpdateMenu(ContextMenuStrip menu)
    {
        _viewUpdate.Click += (_, _) => ViewAvailableUpdate();
        _checkUpdates.Click += async (_, _) => await CheckForUpdatesAsync(manual: true);
        menu.Items.Add(_viewUpdate);
        menu.Items.Add(_checkUpdates);
        RefreshUpdateIndicators();
    }

    // Reuse the tray timer even when the floating window is hidden or the server is offline.
    private void CheckUpdatesIfDue()
    {
        if (_config.AutoCheckUpdates && _updates.IsDue)
            _ = CheckForUpdatesAsync(manual: false);
    }

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (manual)
        {
            _checkUpdates.Enabled = false;
            _checkUpdates.Text = "正在检查更新…";
        }
        try
        {
            var result = await _updates.CheckAsync(manual);
            if (_exiting) return;
            RefreshUpdateIndicators();
            if (manual) ShowUpdateResult(result);
        }
        finally
        {
            if (manual && !_exiting)
            {
                _checkUpdates.Text = "检查更新…";
                _checkUpdates.Enabled = true;
            }
        }
    }

    // Water reminder balloons have a click-to-log action. Keep updates on separate controls.
    private void RefreshUpdateIndicators()
    {
        var tag = VisibleUpdate;
        _viewUpdate.Text = $"查看新版 {tag}";
        _viewUpdate.Visible = tag is not null;
        _window?.SetAvailableUpdate(tag);
        SetTip(_lastTip);
    }

    private void ViewAvailableUpdate()
    {
        if (VisibleUpdate is { } tag) ShowUpdateResult(new(tag, null));
    }

    private void ShowUpdateResult(UpdateCheck result)
    {
        if (_updateDialogOpen || _exiting) return;
        _updateDialogOpen = true;
        try
        {
            var newer = _updates.IsNewer(result.LatestTag);
            var title = result.Error is not null ? "检查更新失败" :
                newer ? $"发现新版本 {result.LatestTag}" : "暂无可用更新";
            var details = result.Error ?? (newer
                ? "请从 GitHub 下载 Windows x64 压缩包。待记录同步完成后退出客户端，只替换程序文件，保留 client.json。"
                : $"GitHub 最新正式版为 {result.LatestTag}。");
            ClientTheme.Ensure();
            if (!ConfirmDialog.Ask(_window, title, $"当前版本 {_updates.CurrentTag}\n{details}", "查看发布页")) return;
            var url = ClientUpdateChecker.ReleasePage(result.LatestTag);
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                MessageBox.Show($"无法打开浏览器，请手动访问\n{url}", "喝水提醒",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }
        finally { _updateDialogOpen = false; }
    }
}
