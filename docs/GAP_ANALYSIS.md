# TraceMe CS2 完美平台网络监测增强 — 源码测绘与差异分析（GAP ANALYSIS）

## 1. 上游基线信息
- **上游仓库**：`https://github.com/sa3oodi/TraceMe`
- **基线版本**：`v1.1.0`（commit `df45202`，分支 `main`）
- **开发分支**：`feat/cs2-perfectworld-monitor`（完整保留上游 Git 历史）
- **开源许可**：MIT License（Copyright © 2026 Sayed Saeed，原 `LICENSE` 与 `THIRD-PARTY-NOTICES.md` 完整保留）
- **真实技术栈**（实测源码，非假设）：
  - 运行时与后端：C# / `.NET 10.0`（`Microsoft.NET.Sdk.Web`，ASP.NET Core Minimal API）
  - 数据存储：SQLite（`Microsoft.Data.Sqlite` 10.0.14，WAL 模式 + 后台批量写入 Channel）
  - 被动流量采集：Windows ETW 内核网络事件（`Microsoft.Diagnostics.Tracing.TraceEvent` 4.0.0）+ 非管理员 `GetExtendedTcpTable` 降级
  - 探测引擎：`IcmpProber`（`Ping.Send` 高精度计时）、`UdpProber`（TTL + `RawIcmp`）、`TcpProber`（SYN + `RawIcmp`）、`AgentProber`
  - 前端 UI：无构建步骤的原生 ES Modules + CSS 变量主题系统 + HTML5 Canvas（`src/wwwroot/`）
  - 脚本引擎：`Jint` 4.17.0（自定义列与告警脚本沙箱）
  - 邮件与二维码：`MailKit` 4.18.2、`QRCoder` 1.6.0
  - 测试框架：xUnit 2.9.3（`tests/TraceMe.Tests/`）
  - 安装包：Inno Setup（`installer/TraceMe.iss` + `installer/build.ps1`）
- **本地 D 盘工具链**：
  - `.NET 10 SDK 10.0.405`（安装于 `D:\TraceMe-CS2\.tools\dotnet`）
  - `NuGet 缓存`（`D:\TraceMe-CS2\.tools\nuget`）
  - `Inno Setup 7.1.1`（安装于 `D:\TraceMe-CS2\.tools\InnoSetup`）
- **基线测试结果**：`dotnet test tests/TraceMe.Tests -c Release` 已实测通过 **121 / 121**（失败 0，跳过 0，耗时 1 s；1 个既有编译器警告 `AppEndpoints.cs(14,14) CS8321`）。

---

## 2. 上游模块测绘清单

| 模块/文件 | 核心职责 | 备注 |
|---|---|---|
| `src/Program.cs` | 启动参数解析（`--url`/`--data`/`--token`/`--open`/`--wait-pid`）、WebHost、安全中间件、路由挂载 | 端口默认 `127.0.0.1:5055` |
| `src/Engine/Hub.cs` | 服务生命周期容器（Db/Settings/Bus/Dns/Asn/Script/Columns/Pool/Alerts/Agent/Targets/Diagnosis/Apps） | 单例中心 |
| `src/Engine/Probes.cs` | ICMP / UDP / TCP / 远程 Agent 探测实现 | 含 `ProbeKind`（`Timeout/TtlExpired/Reached/Unreachable/Error`） |
| `src/Engine/TargetRunner.cs` | 单目标持续追踪线程、`HopLive`（900 样本环形数组）、路由变更事件、快照输出 | 支持实时 SSE |
| `src/Engine/RawIcmp.cs` | 管理员原始套接字捕获 ICMP Time Exceeded / Port Unreachable | UDP/TCP 逐跳地址依赖 |
| `src/Engine/Stats.cs` | 流式统计累加器 `Acc`（RFC 3550 抖动）、`Mos`、`Metrics` | 实时与数据库共用 |
| `src/Apps/Capture.cs` | `ProcessCatalog`、`LocalAddresses`、`EtwNetSource`（`TraceMe-Network`）、`TcpTable` | 管理员 ETW 捕获 UDP/TCP |
| `src/Apps/NetFlows.cs` | `NetClass`（IPv4/IPv6 分类）、`Flow`（60 秒滑窗 BPS/PPS）、`FlowStore`、`GameCatalog`、`EndpointScoring` | 已有 `cs2.exe` 映射 |
| `src/Apps/AppMonitor.cs` | 按应用自动识别高 PPS UDP 端点、创建 `TargetRunner`、管理 `AppSession` | 仅靠进程退出切分会话 |
| `src/Apps/Diagnosis.cs` | 分段路径归因（`local`/`isp`/`transit`/`server`）、中间跳 ICMP 限速过滤、突发丢包识别 | 全英文输出 |
| `src/Apps/Report.cs` | 简易 HTML 报告生成（含 SVG 折线图） | 无 CSV/JSON/PDF |
| `src/Data/Db.cs` | SQLite WAL + 批量写入器，10 张表 | 无版本迁移表 |
| `src/Services/Services.cs` | `AppPaths`、`Elevation`、`SettingsStore`、`EventBus`、`DnsService`、`AsnService`（Team Cymru）、`ScriptHost` | 默认数据目录 `%LOCALAPPDATA%\TraceMe` |
| `src/Services/Remote.cs` | 局域网远程访问、防火墙规则与二维码 | 保留原功能 |
| `src/Api/Endpoints.cs` / `AppEndpoints.cs` / `RemoteEndpoints.cs` | REST API 与 SSE 流、CSRF（`X-TraceMe: 1`）与 DNS Rebinding 防护 | 需放行本机 GSI 回调 |
| `src/wwwroot/` | 原生 ES 模块前端（总览/应用/目标详情/事件/告警/设置），深浅色主题 | 全英文界面 |

---

## 3. 功能差异矩阵（复用 / 增强 / 新增）

| 需求编号 | 需求项 | 策略 | 对应文件/模块 |
|---|---|---|---|
| P0.1 | 自动识别 CS2 实际对局服务器（UDP IPv4/IPv6、双向吞吐/PPS/时长/GSI 交叉、SDR vs 直连、排除杂项、多候选与置信度、归属地/运营商/ASN） | **直接复用 + 局部增强 + 最小新增** | 复用 `EtwNetSource`/`FlowStore`/`AsnService`；增强 `NetFlows.cs`/`Services.cs`（中文 ASN/运营商与国内常见段）；新增 `src/Cs2/Cs2EndpointClassifier.cs` |
| P0.2 | 实时网络质量监测（延迟 Avg/Min/Max/P95/P99、探测丢包与 ICMP 受限、抖动、尖峰、中断、UDP 速率/PPS/IAT 异常、网关与网卡错误、游戏自身遥测） | **局部增强 + 最小新增** | 增强 `Flow` 增加 UDP IAT 环形统计、`TargetRunner` 增加 `probeStatus`；新增 `src/Cs2/Cs2LocalNetworkProbe.cs`、`src/Cs2/Cs2ConsoleLogTailer.cs` |
| P0.3 | 对局生命周期自动管理（GSI 主状态源 + 网络 + 日志、多场独立切分、断线重连合并、换服时间线、无 GSI 边界待确认、崩溃自愈） | **最小新增** | 新增 `src/Cs2/Cs2GsiListener.cs`、`src/Cs2/Cs2MatchStateMachine.cs` |
| P0.4 | 历史对局管理（增量 DB 迁移、完整档案、筛选搜索、单场详情、多场横向对比、导出、删除与空间清理） | **局部增强 + 最小新增** | 增强 `src/Data/Db.cs` 增加 `schema_meta` 与 `cs2_*` 表；新增 `src/wwwroot/js/cs2-matches.js` |
| P0.5 | 网络异常自动检测（动态基线 + 持续时间 + 可调阈值，12 类异常） | **最小新增** | 新增 `src/Cs2/Cs2AnomalyDetector.cs` |
| P0.6 | 环形缓冲区自动取证 + 手动打点“我刚卡顿了” + 可选 PCAPNG 元数据抓包 | **最小新增** | 新增 `src/Cs2/Cs2TelemetryRingBuffer.cs`、`src/Cs2/Cs2PcapHelper.cs` |
| P0.7 | 中文对局诊断报告（HTML / CSV / JSON / PDF，含 15 项完整内容） | **最小新增** | 新增 `src/Cs2/Cs2ReportGenerator.cs`（仅引入 1 个 MIT 依赖 `SkiaSharp` 支持中文 PDF 与矢量图表） |
| P1.1 | 多源网络故障定位引擎（5 路证据、10+ 归因类别、证据/依据/可信度/未排除项） | **直接复用 + 最小新增** | 复用 `Diagnosis.Analyze`；新增 `src/Cs2/Cs2FaultLocator.cs` |
| P1.2 | 服务器历史质量统计（直连 vs SDR 分类、网段/运营商/ASN 聚合、公开评分公式与样本数警示、多服对比、趋势） | **最小新增** | 新增 `src/Cs2/Cs2ServerStats.cs`、`src/wwwroot/js/cs2-servers.js` |
| P1.3 | 路由分析增强（逐跳增强、对局路由历史、异常时间点关联、跨场路由对比、路径差异提示） | **局部增强** | 复用 `Db.RoutePaths`；新增 `cs2_match_routes` 存储与跨场对比接口 |
| P1.4 | 后台低耗驻留（Win32 托盘、可选开机自启、异常桌面通知、闲置降频、崩溃恢复） | **最小新增** | 新增 `src/Cs2/Cs2TrayService.cs`（纯 Win32 `Shell_NotifyIconW`，不引入 WinForms） |
| P1.5 | 5 大界面融入原 UI + 全量简体中文 | **局部增强 + 最小新增** | 保留 `app.css` 视觉体系与主题；汉化 `index.html` 与现有全部 JS；新增 `cs2-live.js`、`cs2-matches.js`、`cs2-servers.js`、`cs2-evidence.js` 并扩展 `settings.js` |
| 路径/打包 | 默认安装至 `D:\TraceMe`（支持自定义）、数据目录默认 D 盘、便携版 ZIP、中文安装向导 | **局部增强** | 增强 `AppPaths`；更新 `installer/TraceMe.iss` 与 `installer/build.ps1` |
