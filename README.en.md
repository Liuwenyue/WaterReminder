<p align="center"><a href="README.md">简体中文</a> | <b>English</b></p>

# Water Reminder

Reminder rules run headless on Linux. The Windows client provides the floating widget, settings, and today's records, and shows desktop toasts during work hours. After work, the server uses the account's selected phone channels.

- **WaterReminder.Core** — schedule, cup sizes, PushWard, and records.
- **WaterReminder.Server** — small HTTP service on a VM, and the source of truth for settings and today's record. Default port **8787**. Times are always **Asia/Shanghai**.
- **WaterReminder.Client** — Windows tray, plus the original floating widget, settings, and today's records. It stores the server URL, the API token, an optional SSH tunnel, and local prefs such as the floating window and launch-at-logon. The tray menu **设置** writes reminder settings back to the server; the tray can also pause or resume reminders. It toasts 「该喝水了」 during work hours and stays quiet after work ends. A second launch activates the existing instance.
- **WaterReminder** — the original WPF app. It still runs on Windows by itself. Running it together with the server sends duplicate reminders.

Phone reminders go through PushWard. The server defaults to `127.0.0.1:8787`. The Windows client can open an SSH local forward from the optional `tunnel` block in `client.json`. The sample uses placeholder values.

## Desktop shortcuts and data

Upgrade the server first. Existing settings, ledgers and access codes remain valid. In the connected Windows app, right-click the cup for 100, 200, 300 or 500 ml. Manual entries can exceed the daily goal. A scheduled alert logs the suggested amount. Use Ctrl+Z or the tray menu within 10 seconds to undo the last cup. Right-click pause for a 5, 10 or 15 minute snooze or to set a pause deadline.

Drinks are persisted locally before upload and retried with the same IDs. The tray must be running to sync. Wait for pending entries to clear before switching servers or credentials. Records supports timestamped entries, individual recovery from per-day backups, daily CSV summaries, 7/30-day statistics and family progress. Averages use recorded days. Goal rates exclude days without a known goal. The optional 2026–2027 Chinese holiday calendar defaults to off and falls back to the weekly schedule on all unlisted dates.

## Windows client updates

If you use v2027.1.1 or earlier, [download the Windows x64 ZIP](https://github.com/Liuwenyue/WaterReminder/releases/latest/download/WaterReminder.Client-win-x64.zip) once. Wait for pending drinks to sync, exit via the tray, replace only `WaterReminder.Client.exe` and start it again. Keep `client.json` and local app data. This feature works with the existing server.

The client checks GitHub for stable releases at startup and every 24 hours while running, reusing its local cache across restarts. The tray and floating window indicate a newer package. Choose **检查更新…** in the tray to check manually. Opening the release page and installing a package both require your action. Disable automatic checks under **设置 → 通用** or set `"autoCheckUpdates": false` in `client.json`. Checks use a separate anonymous request without your ledger, server address, tunnel settings or API token.

## Recent update

- Malformed drinks, misspelled fields and out-of-range amounts return HTTP 400. A total update requires an explicit `totalMl`, including when setting it to zero.
- History and sync snapshots read only the requested daily files. Invalid credentials share the anonymous IP limit. Each valid account has its own limit.
- The WeChat mini-program has been removed; this is now a pure Windows desktop app. Family members join with a desktop access code (the admin creates one from Records → Add member); the family ledger, access codes, and PushWard reminders are unchanged.
- API limits are per caller. A hidden floating window stops polling, and an unchanged window slows to about 30 seconds.


## Reminder rules (all configurable)

| Setting | Default |
| --- | --- |
| Daily goal | 2000 ml |
| Work | 09:00–18:00 |
| Lunch | 11:50–13:30 |
| No drinks before work ends | 30 minutes |
| Quiet hours | from 23:00 until the next workday |
| Work cup / home cup | 300 ml / 300 ml |
| Minimum gap | 20 minutes |

The schedule reserves one home cup for the evening. The default 2000 ml goal calls for about seven 300 ml reminders. Reminders pause during lunch and the configured window before work ends. During the rest of the workday, the Windows client shows desktop toasts and the server sends phone reminders according to the account settings. After work, phone reminders use the home cup until the goal is met or quiet hours begin.

Copy stays short: title 「该喝水了」, body 「已喝 {已喝}/{目标} ml，建议 {建议} ml」, confirmation 「已记录 / 已记 {N} ml」. On the phone, one tap on the notification records the drink and does not open a browser.

## Build

Use the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) for new deployments. Omitting `-p:WaterReminderFramework=net10.0` keeps the original .NET 8 target for existing development setups. The client and server can be upgraded independently.

```bash
dotnet test ./WaterReminder.Tests -c Release -p:WaterReminderFramework=net10.0
dotnet publish ./WaterReminder.Server -c Release -p:WaterReminderFramework=net10.0 -o ./publish-server
dotnet ./publish-server/WaterReminder.Server.dll --dry-run
```

Windows client:

```powershell
dotnet publish .\WaterReminder.Client\WaterReminder.Client.csproj -c Release -o .\publish-client
```

Deployment, the systemd unit, secrets, and the firewall are in [DEPLOY.md](DEPLOY.md). PushWard button behavior is in [PUSHWARD.md](PUSHWARD.md).

The PushWard token and the client API token stay in the server data directory or in environment variables. Do not commit `settings.json` or tokens.

The original WPF app can still be published on Windows:

```powershell
dotnet publish .\WaterReminder\WaterReminder.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -o .\publish
```

## Phone reminders

Phone reminders go through PushWard: each family member creates an integration in the PushWard app and gives the token to the admin, and one tap on a notification logs a cup. Family members join with a desktop access code: the admin creates one from Records → Add member, and the member connects with the Windows client.

## License

MIT, see [LICENSE](LICENSE).
