# TraceMe CS2 完美平台网络监测增强 — 测试报告、性能实测与真实对局验收清单

> **执行环境**：Windows（16 逻辑核心 CPU），`.NET 10 SDK 10.0.405`（便携安装于 `D:\TraceMe-CS2\.tools\dotnet`），`Inno Setup 7.1.1`。  
> **代码分支**：`feat/cs2-perfectworld-monitor`（基于上游 `sa3oodi/TraceMe` v1.1.0，commit `df45202`）。

---

## 1. 自动化测试与集成验证结果

### 1.1 单元测试与回归测试（xUnit）
命令：`dotnet test tests/TraceMe.Tests -c Release`

| 测试组 | 状态 | 用例数 | 说明 |
|---|---|---|---|
| 原有回归测试（`DbTests`, `DiagnosisTests`, `EngineTests`, `RemoteTests`） | ✅ 通过 | 121 | 完整保留原项目全部能力，零破坏 |
| `Cs2Tests.EndpointClassifier_DistinguishesDirectSdrVoiceAndPrivate` | ✅ 通过 | 1 | 区分 SDR 中继 (`AS32590`)、直连服、语音(3478)、服务(443)、过滤私网 |
| `Cs2Tests.FlowIatStats_DetectsLargeGapsSeparatelyFromLoss` | ✅ 通过 | 1 | UDP 到达间隔异常独立统计，不混淆为丢包 |
| `Cs2Tests.MatchStateMachine_SplitsMultipleMatchesAndMergesReconnects` | ✅ 通过 | 1 | 单进程连续多场切分、断线重连归并、换服时间线记录 |
| `Cs2Tests.MatchStateMachine_MarksUncertainBoundaryWithoutGsi` | ✅ 通过 | 1 | 无 GSI 降级时强制打标「对局边界待确认」 |
| `Cs2Tests.FaultLocator_HandlesIcmpRestrictedAndUncertainAttribution` | ✅ 通过 | 1 | ICMP 受限不判 100% 丢包、ICMP 正常但游戏丢包输出「无法确定」与低置信度、网卡错误归因 |
| `Cs2Tests.ConsoleLogTailer_ParsesGameTelemetryAndSdr` | ✅ 通过 | 1 | 解析 SDR/POP、游戏报告丢包/抖动/Ping、Tick 遗漏与指令遗漏 |
| `Cs2Tests.AnomalyDetector_CapturesRingBufferPreDuringPostAndManualMark` | ✅ 通过 | 1 | 滚动环形缓冲截取异常前/中/后上下文与手动打点 |
| `Cs2Tests.DbMigration_PreservesLegacyV1DataAndRecoversUnclosedMatches` | ✅ 通过 | 1 | 原版 v1 SQLite 无损迁移至 v2 + 未闭合对局崩溃自动恢复 |
| `Cs2Tests.ReportGenerator_ExportsAllFormatsWith15ChineseSectionsAndValidPdf` | ✅ 通过 | 1 | 15 节中文 HTML / UTF-8 BOM CSV / JSON / `%PDF-` 魔数 / PK ZIP |
| `Cs2Tests.ServerStats_SeparatesDirectAndSdrAndMarksSmallSample` | ✅ 通过 | 1 | 直连/SDR 分类、小样本标注、ICMP 受限排除丢包平均 |
| `Cs2Tests.ServerStats_ComparesRouteDiffs` | ✅ 通过 | 1 | 跨对局逐跳路由差异对比 |
| **总计** | **✅ 全绿** | **132 / 132** | **失败 0，跳过 0** |

### 1.2 前端语法与实机 HTTP / API 集成验证
- 所有 `src/wwwroot/js/*.js` 均通过 `node --check` 语法校验。
- 实机启动 `TraceMe.dll`（端口 `127.0.0.1:15060`）实测：
  - 静态资源 8/8 返回 `HTTP 200`，主页 `/` UTF-8 包含中文导航 `CS2 监测`。
  - `GET /api/cs2/status`、`GET /api/cs2/config`、`GET /api/cs2/gsi/status`、`GET /api/cs2/storage` 均正常返回；自动探测到本机 Steam/CS2 目录 `F:\SteamLibrary\steamapps\common\Counter-Strike Global Offensive`，`schemaVersion=2`。
  - 模拟完整 `POST /api/cs2/gsi`（`de_mirage` `live` → `POST /api/cs2/mark` → `gameover`）成功持久化对局 `m_cc5c29af4880`（`status=ended`, `result=win`, `samples=3`）。
  - 报告与证据包导出实测：
    - `HTML`：`9,587 bytes`（`text/html; charset=utf-8`）
    - `CSV`：`1,082 bytes`（`text/csv; charset=utf-8`，含 UTF-8 BOM）
    - `JSON`：`10,475 bytes`（`application/json; charset=utf-8`）
    - `PDF`：`12,464,290 bytes`（`application/pdf`，SkiaSharp 嵌入微软雅黑中文字体以确保无乱码）
    - `证据 ZIP`：`7,191 bytes`（`application/zip`）

---

## 2. 真实性能基准测试（实测数据）

- **测试对象**：由 `installer/TraceMe.iss` 安装至 `D:\TraceMe\TraceMe.exe` 的自包含 Release 版本（端口 `127.0.0.1:15066`，`elevated=True`）。
- **测试方法**：使用 PowerShell `Process` 对象每 2 秒采样一次 `TotalProcessorTime` 差值（按 16 核折算总 CPU%）、`WorkingSet64`（MB）、`PrivateMemorySize64`（MB）与 `D:\TraceMe\data` 文件大小变化。

| 场景（各采样 30 秒，15 次采样点） | CPU 平均 / 峰值（16核折算） | WorkingSet (MB) | PrivateMemory (MB) | 数据目录主文件字节增量 |
|---|---|---|---|---|
| **闲置态**（无 `cs2.exe`，无追踪目标） | **0.113% / 0.915%** | 84.86 – 92.24 | 36.59 – 44.75 | 0 B |
| **模拟高频监测态**（每秒 GSI 推送 + 1Hz ICMP 探测 `223.5.5.5` + 2 次手动打点） | **0.432% / 0.872%** | 99.77 – 110.43 | 49.93 – 56.65 | 0 B（SQLite WAL 页内复用未触发主文件扩容） |

- **主动探测网络带宽估算**（基于协议包头计算，非抓包实测）：1Hz 对单个 15–20 跳目标发 56B ICMP 回显（IP+ICMP 头共 84B），双向往返约 `~2.5–3.4 KB/s`；加 1Hz 默认网关与参考节点仅增加 `~0.3 KB/s`。
- **已知说明**：受限于本机当前未运行真实 `cs2.exe` 对局，上述活跃态未包含高 PPS 的 CS2 ETW 回调负载；真实对局时的 CPU/内存曲线已列入下方验收清单。

---

## 3. Windows 安装包与卸载实测结果

| 交付物 | 路径 | 体积 |
|---|---|---|
| EXE 安装包 | `D:\TraceMe-CS2\dist\TraceMe-Setup-1.1.0.exe` | **51.73 MB**（含 `ChineseSimplified.isl` 简体中文向导 + WinForms/WebView2 桌面外壳） |
| 便携版 ZIP | `D:\TraceMe-CS2\dist\TraceMe-Portable-1.1.0-win-x64.zip` | **71.48 MB**（含 `portable-mode` + `LICENSE` + `THIRD-PARTY-NOTICES.md`） |

### 3.1 独立桌面软件版（WinForms + WebView2）实测验证
- **真实桌面窗口**：启动 `D:\TraceMe\TraceMe.exe` 成功弹出原生窗口（无黑框控制台），`MainWindowHandle=13830824`，标题 `TraceMe — CS2 网络监测`。
- **快捷方式校验**：`C:\Users\Public\Desktop\TraceMe CS2 网络监测.lnk` 目标为 `D:\TraceMe\TraceMe.exe`（无 `--open` 浏览器参数）。
- **零 C 盘缓存**：`D:\TraceMe\data\webview2` 与 `D:\TraceMe\data\traceme.db` 均生成在 D 盘，C 盘 `%LOCALAPPDATA%\TraceMe` 未创建（`False`）。
- **单实例防多开**：重复启动第二个 `TraceMe.exe` 自动唤醒已有窗口并立即退出（`SINGLE_INSTANCE_SECOND_EXITED: True`）。
- **优雅退出**：通过托盘「完全退出」或 `/api/system/shutdown` 退出 cleanly（`GRACEFUL_EXIT_DONE: True`）。
- **单元测试**：`dotnet test tests/TraceMe.Tests -c Release`（`net10.0-windows`）**132 / 132 全部通过**。

实测验证：
1. **默认安装路径验证**：不传 `/DIR` 静默安装 `TraceMe-Setup-1.1.0.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART`，成功安装至 **`D:\TraceMe`**。
2. **数据目录 D 盘验证**：`D:\TraceMe\data-path.json` 内容为 `{"dataDir":"D:\\TraceMe\\data"}`；启动 `D:\TraceMe\TraceMe.exe` 后 `/api/system` 返回 `dataDir = D:\TraceMe\data`，且 `D:\TraceMe\data\traceme.db` 真实生成；**C 盘 `%LOCALAPPDATA%\TraceMe` 未创建（False）**。
3. **卸载验证**：运行 `D:\TraceMe\unins000.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART` 后 `D:\TraceMe\TraceMe.exe` 已删除；已补充 `[UninstallDelete]` 清理 `{app}\data-path.json`（`{app}\data` 交互卸载时弹窗由用户决定是否保留）。
4. **便携版内容校验**：确认压缩包包含 `TraceMe.exe`、`portable-mode`、`LICENSE`、`THIRD-PARTY-NOTICES.md`、`wwwroot/index.html`、`wwwroot/js/cs2-live.js`。

---

## 4. 已知限制与反作弊兼容性诚实声明

1. **反作弊边界声明**：本工具仅采用 Windows 系统级被动事件（ETW 内核网络事件）、只读网卡统计、CS2 官方 Game State Integration（GSI 本地回环 HTTP POST）与可选只读 `console.log` tail；不注入进程、不读取内存、不修改游戏文件/二进制/启动参数。但**任何第三方软件都不能仅凭被动监测原理宣称“绝对零封号风险”**；在 VAC / 完美世界 PAC 反作弊环境下的最终行为请以官方规则为准，并建议通过下方真实对局清单验证。
2. **PDF 报告体积**：`SkiaSharp` 生成中文 PDF 时会嵌入 Windows 系统 `Microsoft YaHei` 字体文件，因此单份 PDF 报告体积约 `12 MB`（确保在任何 PDF 阅读器中零乱码）；日常分享建议优先使用轻量离线 **HTML 报告（约 10–50 KB）**。
3. **可选 PCAPNG 限制**：Windows ETW 不提供 L2/L4 原始游戏载荷，因此可选 PCAPNG 仅记录真实 IP/端口/方向/包长/时间戳元数据合成的包头，且默认关闭。
4. **探测路由 vs 游戏真实路径**：主动 ICMP/UDP/TCP 探测路径可能与 CS2 实际 UDP 流量（尤其经由 SDR 中继封装时）存在差异，所有诊断页面与报告均显式附带该提示。
5. **归属地/ASN 覆盖**：`ChinaIspMap` 内置常见国内三大运营商、云厂商及 Valve `AS32590` 映射；详细归属地/ASN 在线查询需在设置中手动启用 Team Cymru whois（会向第三方发送公网跳 IP，默认关闭以保障隐私）。
6. **既有编译警告**：上游原文件 `src/Api/AppEndpoints.cs(14,14)` 存在 1 条未使用的本地函数 `Now` 警告（CS8321），本次增量开发未触碰。

---

## 5. 真实完美平台 CS2 对局验收清单（`待实测（需真实对局环境）`）

由于当前开发执行环境未启动真实完美世界竞技平台（PAC）与 CS2 在线对局，以下项目诚实标注为 **`待实测（需真实对局环境）`**，请在你的实际游戏环境（Win11 25H2 / 9800X3D / 5070 Ti / RTL8125 / 四川广电 AS4837）按步骤逐项验收：

- [ ] **1. 反作弊共存启动**：安装 `TraceMe-Setup-1.1.0.exe` 至 `D:\TraceMe` 并以管理员启动；启动完美世界竞技平台（PAC）与 CS2，确认无异常报错、无拦截提示、无帧率异常下降。
- [ ] **2. GSI 实时状态**：在设置页点击「确认并写入 GSI 配置」后重启 CS2，确认「CS2 监测」顶部显示 **`GSI 实时在线`**，热身/正式/回合比分/地图准确更新。
- [ ] **3. （可选）`-condebug` 游戏遥测**：自行在 Steam 启动选项添加 `-condebug` 后进局，确认控制台日志状态变为绿色并观察游戏报告丢包、Tick 遗漏、指令遗漏是否按实际格式解析（如未添加则确认界面显示 `不可用`）。
- [ ] **4. 实际对局服务器与 SDR 判定**：进入 1 场完美平台匹配，检查「CS2 监测」是否自动锁定主 UDP 端点，核对候选列表置信度、IP:Port、归属地/运营商/ASN，以及是否准确标注「直连游戏服」或「Steam SDR 中继」。
- [ ] **5. ICMP 禁 Ping 场景验证**：若遇到服务器不回应 ICMP，确认主动探测丢包显示 **`ICMP 受限`** 而非 `100% 游戏丢包`。
- [ ] **6. 多场独立切分**：不关闭 `cs2.exe`，连续完成 2 场不同地图对局，检查「历史对局」是否准确生成 2 条独立记录。
- [ ] **7. 断线重连合并与 F8 打点**：对局中按 `F8` 手动打点（或在模拟断线重连后观察），确认异常证据库截取完整前/中/后上下文且同场断线重连归并入原对局。
- [ ] **8. 报告导出与核验**：分别导出 HTML / PDF / CSV / JSON / 证据 ZIP，确认中文排版清晰、曲线正常、Excel 打开 CSV 不乱码、PDF 正常打开。
- [ ] **9. 真实对局资源开销采样**：对局期间在任务管理器观察 `TraceMe.exe` CPU 与内存波动，确认无明显升高或游戏卡顿。
