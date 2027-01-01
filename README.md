<p align="center"><b>简体中文</b> | <a href="README.en.md">English</a></p>

# 喝水提醒

提醒日程在 Linux 上无界面运行。Windows 客户端提供悬浮窗、设置和今日记录，并在上班时间弹出桌面提醒。下班后，服务器按账本设置发送手机提醒。

- **WaterReminder.Core**：日程、杯量、PushWard 和记录。
- **WaterReminder.Server**：在虚拟机上运行的轻量 HTTP 服务，是设置和当日记录的唯一来源。默认端口 **8787**。时间固定为 **Asia/Shanghai**。
- **WaterReminder.Client**：Windows 托盘，以及原来的悬浮窗、设置和今日记录。本机保存服务器地址、API 令牌、可选 SSH 隧道，以及悬浮窗/开机自启等本地偏好。托盘菜单「设置」打开桌面设置窗口，把目标、杯量、时间和工作日写回服务器；也可暂停/恢复提醒。上班时间弹出「该喝水了」，下班后不再弹窗。单实例：再次启动会唤醒已有悬浮窗。
- **WaterReminder**：原来的 WPF 程序，仍可在 Windows 上单独使用。与服务器同时运行时会重复提醒。

手机提醒走 PushWard。服务器默认只监听 `127.0.0.1:8787`。Windows 客户端可通过 `client.json` 里的 `tunnel` 自建 SSH 本地转发（示例使用占位符）。

## 桌面操作

适用于 WaterReminder.Client 和 WaterReminder.Server。先升级服务器，再更新桌面端，原有账本、访问码和客户端配置可以继续使用。

| 位置 | 操作 |
| --- | --- |
| 悬浮窗 | 悬停查看上次饮水和下次提醒。右键「喝一杯」或精简模式加号，可记 100、200、300、500 ml。手动记录可超过目标，达标后停止提醒。 |
| 记账后 | 10 秒内点击「撤销」、按 Ctrl+Z 或使用托盘菜单撤销上一杯。按原记录编号操作，保留同时从手机记入的其他记录。 |
| 提醒 | 点击电脑或手机的定时提醒，按建议量记录。另一端过期的同一提醒不会重复入账。手动点「喝一杯」仍按杯量记。 |
| 暂停 | 右键「暂停」或状态栏可选择 5、10、15 分钟后提醒，也可暂停到午休结束、下班或今天指定时间。左键仍为今日暂停或恢复。 |
| 记录 | 选自己的日期后点「补记」，输入北京时间和水量。可补最近 366 天。点「恢复记录」可找回有备份的已删条目。 |
| 统计 | 近 7 天和 30 天的日均按有记录的日期计算。达标率只统计有记录且当日目标已知的日期。连续天数按自然日计算，今天尚未达标时从昨天回溯。导出 CSV 包含所选账本最近 366 天有记录的每日汇总。 |
| 家庭成员 | 管理员可比较每位成员的今日进度和连续达标天数。「关心提醒」经确认后发送，遵守该成员时段、暂停、近期饮水和提醒间隔。「测试提醒」只验证推送连接。 |

断网时记录先保存在本机，托盘进程运行时会自动重试。界面保留上次确认的进度并单列待同步数量，看到「已暂存」后无需重记。首次启动先联网读取个人杯量。更换访问码或服务器前，请确认待同步数为零。详见[数据与升级说明](DEPLOY.md#桌面同步和恢复)。

「设置」可开启中国节假日与调休，默认关闭。日历依据[国务院办公厅 2026 年安排](https://www.beijing.gov.cn/zhengce/zhengcefagui/202511/t20251104_4258873.html)和[2027 年安排](https://chinajob.mohrss.gov.cn/h5/c/2026-11-09/635850.shtml)。放假日关闭提醒，调休上班日开启提醒。未列出的日期及其他年份沿用每周选择。

## Windows 客户端更新

从 `v2027.1.1` 或更早版本升级时，先手动下载一次 [Windows x64 客户端](https://github.com/Liuwenyue/WaterReminder/releases/latest/download/WaterReminder.Client-win-x64.zip)。确认没有待同步记录，在托盘点「退出」，解压后仅替换原目录的 `WaterReminder.Client.exe`。保留已有的 `client.json` 和本机数据目录，再启动程序。此次更新无需改动服务器。

- 客户端默认在启动后检查 GitHub 正式版，距上次检查满 24 小时再查。重复启动沿用本机缓存。发现新版会在托盘菜单和悬浮窗提示，精简模式的展开按钮旁会亮起小圆点。
- 右键托盘选「检查更新…」可随时手动检查。选择「查看发布页」才会打开浏览器，程序不会自行下载安装或重启。后台检查失败时不弹窗。
- 在「设置 → 通用」关闭「自动检查客户端更新」并保存，或启动前在 `client.json` 设置 `"autoCheckUpdates": false`。该开关仅对本机生效。检查时只请求公开的版本信息，不发送访问码、服务器地址、饮水记录或 SSH 配置。

## 最近更新

- 记一杯时，格式错误、字段拼错或水量越界的请求会返回 400。调整总量时必须明确提供 `totalMl`，仍可主动设为 0。
- 查历史和同步快照只打开所选日期内的逐日账本。无效访问码按来源 IP 共用匿名限额，有效账号各自计数。
- 微信小程序已移除，项目改为纯 Windows 桌面版；家人加入改走桌面访问码（管理员在「记录 → 添加成员」生成），原有家庭账本、访问码和 PushWard 推送全部保留。
- 接口限流按访问者分开。悬浮窗隐藏后不再轮询，数字没变化时大约 30 秒询问一次。


## 提醒规则（都可以改）

| 项 | 默认 |
| --- | --- |
| 每日目标 | 2000 ml |
| 上班 | 09:00–18:00 |
| 午休 | 11:50–13:30 |
| 下班前不喝水 | 30 分钟 |
| 免打扰 | 23:00 起，直到下一个工作日 |
| 工作杯 / 家庭杯 | 300 ml / 300 ml |
| 最小间隔 | 20 分钟 |

上班时间安排当天应在公司喝完的部分，预留一杯家庭杯到下班后。默认 2000 ml 大约是 7 次 300 ml 记录。午休和下班前停止提醒的时段内不发送提醒。其余上班时间，Windows 客户端显示桌面提醒，服务器按设置发送手机提醒。下班后若还没达标，按家庭杯提醒手机。免打扰开始后停止发送。

文案保持短句：标题「该喝水了」，正文「已喝 {已喝}/{目标} ml，建议 {建议} ml」；记下之后是「已记录 / 已记 {N} ml」。手机上点一次通知即可记账，不会打开浏览器。

## 从源码构建

新部署建议用 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。为兼容原有开发环境，不传 `-p:WaterReminderFramework=net10.0` 时仍以 .NET 8 为目标。客户端与服务器可独立升级。

```bash
dotnet test ./WaterReminder.Tests -c Release -p:WaterReminderFramework=net10.0
dotnet publish ./WaterReminder.Server -c Release -p:WaterReminderFramework=net10.0 -o ./publish-server
dotnet ./publish-server/WaterReminder.Server.dll --dry-run
```

Windows 客户端：

```powershell
dotnet publish .\WaterReminder.Client\WaterReminder.Client.csproj -c Release -o .\publish-client
```

部署、systemd、密钥和防火墙见 [DEPLOY.md](DEPLOY.md)。PushWard 的按钮行为见 [PUSHWARD.md](PUSHWARD.md)。

PushWard 令牌和客户端 API 令牌放在服务器的数据目录或环境变量里。不要把 `settings.json` 和令牌提交进仓库。

原来的 WPF 程序仍可用下面的命令在 Windows 上发布：

```powershell
dotnet publish .\WaterReminder\WaterReminder.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -o .\publish
```

## 手机提醒

手机提醒走 PushWard：家人在 PushWard App 里创建集成，把 Token 交给管理员录入，提醒就会推送到手机上，点一次通知即可记一杯。家人加入走桌面访问码：管理员在「记录 → 添加成员」生成访问码，家人用 Windows 客户端连接同一服务。

## 许可

MIT，见 [LICENSE](LICENSE)。
