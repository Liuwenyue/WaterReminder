using System.Text.Json;

namespace WaterReminder.Services;

public sealed partial class ReminderEngine
{
    private bool InvalidateIfChanged(bool changed)
    {
        if (!changed) return false;
        ClearDesktop();
        _push.RetractRemindersBestEffort();
        return true;
    }

    private void ClearDesktop()
    {
        if (_pendingDesktop is not null) _cancelledDesktopId = _pendingDesktop.Id;
        _pendingDesktop = null;
        _pushNextAttempt = DateTime.MinValue;
    }

    private ReminderPlan PlannedReminder(DateTime now)
    {
        var day = _progress.Today;
        var plan = _progress.Plan();
        if (day.SnoozeUntil is not { } until || until.Date != now.Date || _settings.RemindersPaused)
            return plan;
        var remaining = _settings.DailyGoalMl - day.ConsumedMl;
        var amount = Math.Min(WaterCalculator.CurrentCupMl(_settings, now),
            now.TimeOfDay < _settings.WorkEnd ? WaterCalculator.WorkPortionMl(_settings, remaining) : remaining);
        if (amount <= 0 || now - until > DesktopAlertLifetime) return plan;
        var due = now >= until && WaterCalculator.PhaseAt(_settings, now) is
            WaterCalculator.DayPhase.Working or WaterCalculator.DayPhase.AfterWork;
        return plan with { NextReminder = until, SuggestedMl = due ? amount : 0 };
    }

    public bool Snooze(int minutes)
    {
        lock (_gate)
        {
            EnsureActiveLocked();
            var now = RefreshLocked();
            if (minutes is not (5 or 10 or 15) || !WaterCalculator.ShouldShowDesktop(_settings, now)
                || WaterCalculator.WorkPortionMl(_settings, _settings.DailyGoalMl - _progress.Today.ConsumedMl) <= 0)
                return false;
            var until = now.AddMinutes(minutes);
            if (WaterCalculator.PhaseAt(_settings, until) == WaterCalculator.DayPhase.Lunch)
                until = now.Date + _settings.LunchEnd;
            if (until.Date != now.Date || !WaterCalculator.ShouldShowDesktop(_settings, until)) return false;
            _progress.Today.CancelAlert();
            _progress.Today.SnoozeUntil = until;
            _storage.SaveDailyRecord(_progress.Today);
            ClearDesktop();
            _push.RetractRemindersBestEffort();
            return true;
        }
    }

    public async Task<MemberPushFeedback> NudgeAsync(CancellationToken ct = default)
    {
        DateTime now;
        PushWardMessage message;
        lock (_gate)
        {
            EnsureActiveLocked();
            now = RefreshLocked();
            if (_pendingDesktop is not null || _pushInFlight || !_push.IsConfigured || !WaterCalculator.ShouldSendMobilePush(_settings, now)
                || _progress.Today.ConsumedMl >= _settings.DailyGoalMl || _progress.Today.SnoozeUntil > now)
                return new("skipped", "成员已达标、暂不可接收或正在免打扰，未发送。");
            var gap = TimeSpan.FromMinutes(Math.Max(20, _settings.MinReminderGapMinutes));
            var last = Delivery().AttemptedAt;
            if (_progress.LastReminderAt > now - gap || last > now - gap ||
                _progress.Today.Events.Any(e => e.AmountMl > 0 && e.At > now - gap))
                return new("limited", "刚喝过水或已提醒过，请稍后再试。");
            message = new(_settings.PushWardApiToken, new PushWardPayload("家人的喝水提醒",
                "忙里歇一歇，记得喝口水。", PushWardMessageBuilder.Source, PushWardMessageBuilder.SourceDisplayName,
                PushWardMessageBuilder.ConfirmationLevel, PushWardMessageBuilder.ReminderCollapseId, null));
            _pushInFlight = true;
        }
        try
        {
            using var send = CancellationTokenSource.CreateLinkedTokenSource(ct, _retirement.Token);
            var sent = await _push.PublishAsync(message, send.Token).ConfigureAwait(false);
            lock (_gate)
            {
                if (_retired) return new("skipped", "成员已停用。");
                SaveDelivery(sent, now);
                _progress.Reload();
                if (sent && now.Date == _clock().Date)
                {
                    _progress.Today.CancelAlert();
                    ClearDesktop();
                    _progress.MarkReminded(now);
                }
                return Delivery();
            }
        }
        finally { lock (_gate) _pushInFlight = false; }
    }

    private string DeliveryPath => Path.Combine(_options.DataDirectory, "delivery.json");

    public MemberPushFeedback Delivery()
    {
        lock (_gate)
        {
            try
            {
                if (File.Exists(DeliveryPath) && JsonSerializer.Deserialize<MemberPushFeedback>(
                    File.ReadAllText(DeliveryPath)) is { } previous) return previous;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
            return new("none", "暂无提醒发送记录");
        }
    }

    private void SaveDelivery(bool sent, DateTime at)
    {
        var feedback = new MemberPushFeedback(sent ? "accepted" : "failed",
            sent ? "渠道已接收" : _push.LastDeliveryError ?? "渠道未确认接收", at,
            sent ? _clock() : Delivery().ChannelAcceptedAt);
        try
        {
            File.WriteAllText(DeliveryPath + ".tmp", JsonSerializer.Serialize(feedback));
            File.Move(DeliveryPath + ".tmp", DeliveryPath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
