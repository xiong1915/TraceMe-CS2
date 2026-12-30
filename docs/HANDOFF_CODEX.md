# Codex 交接档案（TraceMe-CS2）

> 本文档用于在 GitHub 上向 Codex 无缝交接 `xiong1915/TraceMe-CS2`。核心约束与构建命令请同时阅读根目录 [`AGENTS.md`](../AGENTS.md)。

## 1. 仓库与分支结构
- **GitHub 仓库**：`https://github.com/xiong1915/TraceMe-CS2`（Public）
- **上游仓库**：`https://github.com/sa3oodi/TraceMe`（本地 remote 名 `upstream`，MIT License）
- **分支说明**：
  - `main`：上游 `sa3oodi/TraceMe` `v1.1.0` 基线（`df45202`）
  - `feat/cs2-perfectworld-monitor`（**默认分支**）：完整增量二次开发分支

## 2. 提交脉络（`main..feat/cs2-perfectworld-monitor`）

| Commit | 内容 |
|---|---|
| `df45202` | 上游 `sa3oodi/TraceMe` v1.1.0 基线 |
| `8a5039f` | Phase 0：`docs/GAP_ANALYSIS.md`、`docs/ARCHITECTURE_DELTA.md`、更新 `.gitignore` |
| `fe6c168` | Phase 1：CS2 P0/P1 后端核心（`src/Cs2/*`）、`schema_meta` v2 增量迁移、`src/Api/Cs2Endpoints.cs`、11 项 CS2 单元测试、SkiaSharp 中文 PDF 报告 |
| `c6d8c40` | Phase 2：4 个 CS2 专项前端页、设置页扩展、全量简体中文本地化 |
| `5c71d09` | Phase 3：简体中文 Inno Setup 安装脚本（默认 `D:\TraceMe` + `data-path.json`）、`installer/build.ps1`、`docs/USER_GUIDE_ZH.md`、`docs/TEST_AND_PERF_REPORT.md` |
| `22c2165` | 升级为 WinForms + WebView2 原生独立桌面客户端（无控制台黑框、统一系统托盘、关窗最小化到托盘、单实例防多开、`data\webview2` 缓存隔离） |
| `c444dc5` | UI 全面重构为 Apple macOS/iOS 风格（左侧双栏侧边栏、3 步准备引导、4 张核心大指标卡、可折叠专业明细、分段控件、iOS 开关、对局导出下拉菜单、4 标签页偏好设置、内置 4 步使用说明弹窗） |
| `5832f89` | 生成并接入 7 层分辨率（`16~256px`）Apple 风格深空蓝脉冲图标（`src/Assets/app.ico`），同步更新 EXE、安装包、托盘、侧边栏与 Favicon |

## 3. 当前验证状态（诚实区分已实测与待实测）

### 已实测通过
- **单元测试**：`dotnet test tests/TraceMe.Tests/TraceMe.Tests.csproj -c Release` → **132 / 132 通过**（121 上游回归 + 11 CS2 专项，0 失败，0 跳过）。
- **前端语法检查**：6 个核心 JS 文件（`app.js`、`cs2-live.js`、`cs2-matches.js`、`cs2-servers.js`、`cs2-evidence.js`、`settings.js`）均通过 `node --check`。
- **Release 产物**（本地 `D:\TraceMe-CS2\dist\`，按约定未上传至 Git 仓库或 Release）：
  - `TraceMe-Setup-1.1.0.exe`（52.03 MB）
  - `TraceMe-Portable-1.1.0-win-x64.zip`（71.73 MB）
- **本机安装与桌面启动验收**（Windows 11）：
  - 静默安装至 `D:\TraceMe`（退出码 `0`），生成 `D:\TraceMe\data-path.json` -> `D:\TraceMe\data`。
  - 桌面快捷方式 `C:\Users\Public\Desktop\TraceMe CS2 网络监测.lnk` 指向 `D:\TraceMe\TraceMe.exe`（无 `--open` 参数）。
  - 验证 `D:\TraceMe\TraceMe.exe` 内嵌图标可正常提取，已通过 `SHChangeNotify` 刷新图标缓存。
  - 原生桌面窗口成功创建（`TraceMe — CS2 网络监测`），首页及全部核心静态资源返回 `HTTP 200`（UTF-8 正常）。
  - 验证 `D:\TraceMe\data\traceme.db` 与 `D:\TraceMe\data\webview2` 生成在 D 盘，C 盘 `%LOCALAPPDATA%\TraceMe` 未创建。
  - 单实例防多开与 `POST /api/system/shutdown` 优雅退出均已验证无残留进程。
- **实测性能基线**（16 核机器，30s 采样窗口 / 2s 间隔，详情见 `docs/TEST_AND_PERF_REPORT.md`）：
  - 闲置态：CPU 平均 `0.113%` / 峰值 `0.915%`，WorkingSet `84.86–92.24 MB`，PrivateMemory `36.59–44.75 MB`。
  - 模拟活跃态（GSI + 1Hz ICMP `223.5.5.5` + 2 次打点）：CPU 平均 `0.432%` / 峰值 `0.872%`，WorkingSet `99.77–110.43 MB`，PrivateMemory `49.93–56.65 MB`。

### 待实测（需真实对局环境）
- 真实**完美世界竞技平台（PAC 反作弊）** CS2 在线对局联调（PAC 共存、真实直连/SDR 识别、连续多场切分、断线重连合并、`console.log` 正则匹配率、ICMP 受限线路实测等），具体 9 项验收步骤见 `docs/TEST_AND_PERF_REPORT.md` 第 5 节。

## 4. 建议下一步工作（按优先级）
1. **真实对局联调与正则校准（P0）**：在用户提供真实完美平台 CS2 对局 `console.log` 样本与现象后，核对并按需微调 `src/Cs2/Cs2ConsoleLogTailer.cs` 正则及 `src/Cs2/Cs2EndpointClassifier.cs` 权重。
2. **全局系统热键 `F8`（P1）**：目前 `F8` 仅在 TraceMe 窗口获焦时生效（游戏内也可右键托盘打点）；可在 `src/Desktop/DesktopShell.cs` 增加 Win32 `RegisterHotKey`（可选开关，冲突时优雅提示不崩溃），实现 CS2 全屏获焦时一键打点。
3. **PDF 报告轻量化（P2）**：当前 `Cs2ReportGenerator.BuildPdf` 嵌入完整系统 `Microsoft YaHei` 字体导致 PDF 约 12 MB；可评估字体子集化或在 UI 明确突出推荐轻量离线 HTML 报告。
4. **图表交互与 UI 细修（P2）**：为 `cs2-live.js` 实时曲线增加鼠标悬停 Tooltip，读取用户对新版 Apple 风格 UI 的实际反馈继续优化留白/字号/移动端细节。

## 5. 文档索引
- 架构与测绘：[`docs/GAP_ANALYSIS.md`](GAP_ANALYSIS.md)、[`docs/ARCHITECTURE_DELTA.md`](ARCHITECTURE_DELTA.md)
- 中文使用说明：[`docs/USER_GUIDE_ZH.md`](USER_GUIDE_ZH.md)
- 测试与性能报告 + 真实对局验收清单：[`docs/TEST_AND_PERF_REPORT.md`](TEST_AND_PERF_REPORT.md)
