# Codex 额度桌面小组件

在 Windows 桌面查看 Codex 的剩余额度、重置倒计时和具体重置时间。小组件跟随 ChatGPT 启停，也可以独立运行。支持自定义额度预警、重置卡管理和 Tibo 消息。

[GitHub 发布记录](https://github.com/807454213/codex-quota-widget/releases) · [构建和测试](#构建和测试) · [数据与隐私](#数据与隐私)

<img src="docs/widget.png" width="286" alt="小组件显示 5 小时和每周两组额度"> <img src="docs/cards.png" width="237" alt="重置卡按到期时间排列">

*预览使用模拟数据。实际显示的额度窗口和卡片由账号决定。*

## 快速开始

1. 在 Windows 10 或 11 上安装并登录支持账户额度查询的 Codex 桌面版或原生 CLI。使用 ChatGPT 账号登录。仅使用 API Key 时无法读取订阅额度。
2. 将 `CodexQuotaWidget-Windows.zip` 完整解压到固定目录，保留附带的 DLL 和 `runtimes` 文件夹。打开 ChatGPT，再双击 `CodexQuotaWidget.exe`。应用需要 .NET Framework 4.8。内置账单窗口使用 Microsoft Edge WebView2 运行时。
3. 拖动标题栏移动窗口，点击 ↻ 或按 F5 刷新。按 Esc 收起到系统托盘，双击托盘图标恢复。悬停托盘图标可以查看当前额度池的剩余比例。
4. 点击右上角 **⋯** 更改提醒、置顶、消息和启动设置。要独立运行，请取消勾选 **跟随 ChatGPT 启停**。

默认跟随模式会注册当前用户的登录启动项。ChatGPT 未运行时，只保留后台监听器。ChatGPT 主进程完全退出约 4–6 秒后小组件停止查询。若 ChatGPT 仍在托盘运行，小组件也会继续运行。手动退出小组件后，可再次双击程序或等下次启动 ChatGPT。

## 额度和预警

小组件每 60 秒通过本机 Codex 的 `account/rateLimits/read` 读取额度。剩余比例为 `100 - usedPercent`，限制在 0–100%。它无法换算成消息条数、Token 数或余额。支持切换额度池，使用限制以服务端结果为准。

- 倒计时旁边以北京时间显示 `MM-dd HH:mm:ss`。悬停可查看年份。缺少重置时间时会明确提示，到点后等待服务器更新。
- 网络故障时保留上次结果并标明状态。预警只使用近期成功同步的有效数据。Windows 通知设置可能影响提醒的显示。
- **⋯ → 自定义预警阈值…** 默认为 20%、10%、5%。输入 0–99 的整数，最多 8 档正阈值，例如 `30, 15, 5`。输入 `0` 表示仅在用尽时提醒。预警开启时始终保留用尽提醒。
- 同一周期跨过多档只提醒最紧急的一档，重启后也会去重。新周期或额度恢复到最高阈值以上 5 个百分点时重新允许提醒，恢复点最高为 100%。仅用尽模式的恢复点为 5%。

<img src="docs/thresholds.png" width="330" alt="自定义额度预警阈值"> <img src="docs/membership.png" width="330" alt="手动核对会员到期日">

## 重置卡与会员日期

**卡** 面板展示官方返回的可用数量和每张卡的北京时间到期日。卡片按到期先后排列。官方未提供的信息会标明，未返回的数量不会被当作 0。

**⋯ → 重置卡到期前 24 小时提醒** 默认开启，独立于额度预警。小组件在运行期间发现可用的 Codex 重置卡即将到期时，按账号、卡片和到期时间提醒一次。多张临期卡合并提示最早到期时间。缺少卡片详情、到期时间或本机账号标识时无法提醒。

点击 **使用** 会先核对卡片，再弹出确认框。只有点击 **确认使用** 才会通过 `account/rateLimitResetCredit/consume` 提交指定卡片。取消、收到提醒或点击通知均不会用卡。结果不明确时，请先刷新核对，避免重复提交。程序不会自动重试或替换卡片。

### 从账单页更新会员日期

1. 选择 **⋯ → 从账单页更新会员日期…**。每次点击只发起一次核对。启动、刷新额度和跨天均不会访问账单页。
2. 首次在专用窗口登录与本机 Codex 相同的 ChatGPT 账号。登录后若页面没有继续跳转，请点 **登录后继续**。登录仍有效时通常无需再次登录。
3. 小组件会在读取当前套餐前后核对账户页的登录邮箱，确认与本机账号和套餐一致后保存日期并关闭窗口。页面明确写明可使用至哪天时显示“会员至”。仅说明下次续订日期时显示“会员续订”。不会从发票或登录缓存推算到期时间。

关闭窗口可中止核对。登录失效、账号不符、套餐或文案无法识别时保留原记录。若浏览器登录受限或页面改版，可选择 **⋯ → 手动填写会员到期日…**，按账单页填写实际可使用到的日期，格式为 `YYYY-MM-DD`。续费后请再次主动核对。到期、切换账号或套餐后旧日期失效。

## Tibo 消息

默认每 5 分钟向 [TiboSay](https://tibosay.com/cli) 查询其近 48 小时收录的 [Tibo 的 X 帖子](https://x.com/thsottiaux)。只覆盖与额度重置相关的消息，可能延迟或漏报。点击并成功打开对应原帖后标记已读，小红点消失。悬停查看预测不会标记已读。

预测仅在悬停时显示，无法确认官方是否会临时重置。实际额度与倒计时始终取自 Codex。可在 **⋯** 中分别关闭 **Tibo 重置消息** 和 **悬停显示 TiboSay 重置预测**。关闭消息后停止请求 TiboSay。

## 数据与隐私

- 本项目是独立的 Windows 悬浮窗口和托盘程序。通过本机原生 `codex.exe app-server` 读取账户额度，不发送模型对话。登录和官方接口通信由 Codex 处理。
- 会员核对和按账号去重会在本机读取 `CODEX_HOME/auth.json`，默认位于 `%USERPROFILE%\.codex`。不会修改 Codex 登录文件，也不会将 Codex 令牌传给网页。
- 专用窗口使用独立的 WebView2 登录环境。你直接在官方网页登录。浏览器在 `%LOCALAPPDATA%\CodexQuotaWidget\BillingBrowser` 中保留登录会话、缓存等数据，与 ChatGPT 桌面应用、日常浏览器分开。请勿分享该目录。关闭小组件后删除这一目录即可清除专用窗口的本地会话。
- 小组件仅在指定的 ChatGPT 账户页和账单页读取可见的登录邮箱、当前套餐和日期说明。邮箱仅在本机比对，日期记录中不含邮箱、卡号、发票或密码。不会自动提交订阅或支付操作。
- 启用 Tibo 消息时向 `https://tibosay.com/api/codex/v1/status` 发送固定 GET 请求。服务可看到 IP 地址和 User-Agent，请求不携带账号、额度、卡片或聊天数据。
- 本机文件位于 `%LOCALAPPDATA%\CodexQuotaWidget`。设置保存在 `settings.json`，已读状态在 `radar-state.json`，会员日期在 `membership-verified.json`，通知记录在 `quota-alert-state.json`。账号与卡片的去重标识使用哈希摘要。
- 跟随模式使用当前用户 Run 注册表项 `CodexQuotaWidget`。移动或卸载前先在菜单关闭跟随，再退出程序。删除程序目录后可按需删除上述本地数据目录。
- `--diagnose FILE` 导出用于排查问题的额度窗口与卡片数量，排除了卡片标识、描述、套餐与余额。导出文件和 `--capture FILE` 截图仍可能包含个人使用情况，请勿提交到仓库。

## 构建和测试

在 64 位 Windows 下，从仓库根目录或发行包的 `source` 目录运行以下命令。使用系统 .NET Framework 编译器。首次构建会从 NuGet 官方源下载固定版本的 Microsoft.Web.WebView2，校验 SHA-256 后提取到 `bin`。无需安装 .NET SDK。

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\run-tests.ps1
```

输出程序在 `bin\CodexQuotaWidget.exe`。测试覆盖额度解析、预警、重置卡、消息、会员日期、启停和 WPF 操作。界面测试需要交互式 Windows 桌面，可能短暂显示测试窗口。通知、账户接口和用卡请求使用模拟数据。账单测试在独立的 WebView2 测试目录中使用模拟页面，不需要登录。测试文件保存在 `bin` 下，请勿将整个 `bin` 目录打包发布。

如果找不到 Codex，可通过 **⋯ → 选择 Codex 程序…** 指向可信的原生 `codex.exe`，或设置 `CODEX_QUOTA_CODEX_PATH` 的绝对路径。自动查找还会检查 PATH、桌面安装目录和常见 npm 安装位置。登录失效时请在 Codex 中重新登录，再刷新小组件。
