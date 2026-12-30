# AGENTS.md — TraceMe CS2 完美平台网络监测增强版

> Codex / AI 编码助手打开本仓库后请先阅读本文件，再查阅 `docs/HANDOFF_CODEX.md` 了解完整提交脉络、验证状态与待办优先级。

## 1. 项目定位
- **上游基线**：`https://github.com/sa3oodi/TraceMe` (`v1.1.0`, commit `df45202`, MIT License)
- **开发分支**：`feat/cs2-perfectworld-monitor`（已设为默认分支，完整保留 `main` 与上游提交历史、`LICENSE`、`THIRD-PARTY-NOTICES.md`）
- **核心目标**：在保留原版 TraceMe 全部通用监测能力的前提下，增量增加 **Counter-Strike 2 + 完美世界竞技平台（PWA / PAC）** 专项网络监测，并以 **WinForms + WebView2 原生独立桌面客户端** 和 **Apple macOS/iOS 风格简体中文界面** 交付。
- **回复语言约定**：默认使用简体中文沟通；代码标识符、命令与路径保留原文。

## 2. 不可违反的硬性红线

### 2.1 增量架构
- 禁止全量重写、无意义技术栈迁移或破坏原版 TraceMe 通用功能（`summary`、`apps`、`target`、`events`、`alerts`、`remote`）。
- 必须保留 `LICENSE`、`THIRD-PARTY-NOTICES.md` 与原始 Git 提交历史。
- SQLite 数据库仅允许增量迁移（当前 `schema_meta` v2），必须向下兼容原版 v1 历史表。

### 2.2 数据真实性与诊断归因
- **严禁伪造数据**：无法可靠采集的指标必须保持 `null` 并在 UI/报告中显示为「不可用」，严禁编造延迟、丢包或历史对局。
- **严禁混淆指标**：严格分离 `ProbeLossPct`（主动探测丢包）、`GameReportedLossPct`（游戏自身报告丢包）、`TickMissCount`（Tick 遗漏）、`CommandDropCount`（操作指令遗漏）与 UDP 到达间隔（IAT）异常；禁止用 UDP 收发包数量反推真实游戏丢包率。
- **ICMP 禁 Ping 处理**：服务器不响应 ICMP 时标记为 `icmp_restricted`，绝不计为 100% 游戏丢包。
- **SDR 透明标注**：Steam Datagram Relay（SDR）中继节点必须显式标注，禁止冒充直连游戏服。
- **审慎归因**：中间跳 ICMP 丢包但后续正常时不得判定该跳导致丢包；ICMP 正常不代表 UDP 无问题；证据不足时必须标注「无法确定」。所有结论附带「证据 + 判断依据 + 可信度 + 未排除项」。

### 2.3 反作弊与系统安全（VAC + 完美 PAC）
- 仅允许合法被动 / 官方途径：Windows ETW 被动流、只读网卡统计、官方 CS2 Game State Integration（GSI）本机回环 HTTP 回调、可选只读 `console.log` tail。
- 严禁进程注入、读取游戏内存、修改游戏文件/二进制、拦截/篡改/重放数据包。
- 严禁擅自修改 Windows 防火墙、DNS、网卡参数、代理或 Steam CS2 启动选项；写入 `gamestate_integration_traceme.cfg` 必须经用户明确确认；`-condebug` 仅做复制引导由用户手动添加到 Steam。
- 严禁在文档或 UI 中宣称“绝对零封号风险”，须诚实说明兼容性验证范围与已知限制。
- 所有数据默认仅本地存储，严禁上传第三方。

### 2.4 本机 D 盘隔离约定
- 本机工程目录：`D:\TraceMe-CS2`（便携工具链 `.tools/`、构建产物 `dist/` 与 `artifacts/` 均已在 `.gitignore` 中忽略）。
- 本机默认安装路径：`D:\TraceMe`；数据库、报告、取证与 WebView2 缓存默认存放于 `D:\TraceMe\data`（通过 `data-path.json` 指定），不污染 C 盘。

## 3. 核心代码地图

| 模块 | 路径 | 说明 |
|---|---|---|
| CS2 后端核心 | `src/Cs2/` | 14 个文件：`Cs2Models.cs`、`Cs2EndpointClassifier.cs`、`Cs2GsiListener.cs`、`Cs2ConsoleLogTailer.cs`、`Cs2LocalNetworkProbe.cs`、`Cs2TelemetryRingBuffer.cs`、`Cs2MatchStateMachine.cs`、`Cs2AnomalyDetector.cs`、`Cs2FaultLocator.cs`、`Cs2PcapHelper.cs`、`Cs2ReportGenerator.cs`（15 项中文报告：HTML/CSV/JSON/PDF/证据 ZIP）、`Cs2ServerStats.cs`、`Cs2TrayService.cs`、`Cs2MonitorService.cs` |
| 桌面外壳与图标 | `src/Desktop/DesktopShell.cs`、`src/Assets/app.ico` | WinForms + WebView2 独立窗口、深色标题栏自适应、统一系统托盘、单实例唤醒（`POST /api/desktop/show`）、`data\webview2` 缓存重定向、7 层分辨率 Apple 风格图标（`16~256px`） |
| API 与存储 | `src/Api/Cs2Endpoints.cs`、`src/Data/Db.cs`、`src/Services/Services.cs` | `/api/cs2/*` REST 接口（`/api/cs2/gsi` 强制回环来源免 `X-TraceMe`）、`schema_meta` v2 迁移、`AppPaths` 数据路径解析 |
| 通用引擎增量 | `src/Apps/NetFlows.cs`、`src/Engine/TargetRunner.cs`、`src/Engine/Hub.cs`、`src/Apps/AppMonitor.cs` | UDP 入站 IAT 统计、`DestinationProbeStatus`（`icmp_restricted`）、`System.Threading.Timer` 消歧 |
| Apple 风格前端 | `src/wwwroot/` | `index.html`（双栏侧边栏 + 新手引导弹窗）、`css/app.css`（Light/Dark Apple 变量）、`js/app.js`、`js/cs2-live.js`、`js/cs2-matches.js`、`js/cs2-servers.js`、`js/cs2-evidence.js`、`js/settings.js` |
| 测试与打包 | `tests/TraceMe.Tests/Cs2Tests.cs`、`installer/TraceMe.iss`、`installer/build.ps1` | 121 项上游回归 + 11 项 CS2 专项测试（共 132 项）；Inno Setup 简体中文向导默认装至 `D:\TraceMe` |

## 4. 构建、测试与打包命令

### 标准环境（已安装 .NET 10 SDK 与 Inno Setup）
```powershell
# 单元测试
dotnet test tests\TraceMe.Tests\TraceMe.Tests.csproj -c Release --nologo -v minimal

# JS 语法检查
'app.js','cs2-live.js','cs2-matches.js','cs2-servers.js','cs2-evidence.js','settings.js' |
  ForEach-Object { node --check "src\wwwroot\js\$_" }

# Windows Release 打包（EXE 安装包 + 便携 ZIP）
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File installer\build.ps1
```

### 原开发机便携工具链环境变量（避免污染 C 盘）
```powershell
$env:DOTNET_ROOT = 'D:\TraceMe-CS2\.tools\dotnet'
$env:PATH = "D:\TraceMe-CS2\.tools\dotnet;$env:PATH"
$env:NUGET_PACKAGES = 'D:\TraceMe-CS2\.tools\nuget'
$env:DOTNET_CLI_HOME = 'D:\TraceMe-CS2\.tools\dotnet-home'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
```

## 5. 已知坑点与注意事项
- **Timer 命名冲突**：`src/TraceMe.csproj` 开启了 `<UseWindowsForms>true</UseWindowsForms>`，后台定时器须显式写 `System.Threading.Timer`。
- **良性警告**：上游 `src/Api/AppEndpoints.cs(14,14)` 有一条既有 `CS8321`（未动上游文件）；WebView2 NuGet 包会触发一条 `MSB3277`（`WindowsBase` 4.0 vs 5.0），WinForms 自动选中 4.0 并正常运行。
- **PowerShell 5.1 编码**：在 Windows PowerShell 5.1 中使用 `Invoke-WebRequest` 验收中文页面时，需用 `[System.Text.Encoding]::UTF8.GetString($resp.RawContentStream.ToArray())`，避免 ISO-8859-1 误解码。
- **PDF 报告体积**：SkiaSharp 为确保跨阅读器中文不乱码嵌入了系统 `Microsoft YaHei` 字体（单份约 12 MB）；轻量化分享推荐离线 HTML 报告。
- **PCAPNG 边界**：Windows ETW 仅提供包头元数据（IP/端口/方向/包长/时间戳），不含游戏载荷，已在 UI 与文档中明示。
- **真实对局待实测**：在未接入真实完美世界竞技平台（PAC）CS2 在线对局前，禁止将对应验收项虚报为通过；清单见 `docs/TEST_AND_PERF_REPORT.md` 第 5 节。
