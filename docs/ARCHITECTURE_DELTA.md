# TraceMe CS2 完美平台网络监测增强 — 架构增量设计（ARCHITECTURE DELTA）

## 1. 设计原则
- **零侵入增量扩展**：原有 `Targets`、`Apps`、`Alerts`、`Events`、`Remote` 全部保留且数据向下兼容；所有 CS2 增强能力收敛在 `src/Cs2/`、`src/Api/Cs2Endpoints.cs` 及 `src/wwwroot/js/cs2-*.js`。
- **绝对合法被动与官方接口**：仅使用 Windows ETW 内核网络事件、只读 `GetExtendedTcpTable`、只读 `IPv4InterfaceStatistics`、主动低开销 ICMP/UDP/TCP 路由探测、CS2 官方 Game State Integration（本地回环 HTTP POST）与可选只读 `console.log` tail；严禁任何注入、读内存、改游戏文件或擅自修改系统网络/启动参数。
- **数据诚实与指标隔离**：缺失数据源统一存储 `null` 并在前端显示为「不可用」；严禁把 ICMP 超时/禁 Ping 记为 100% 游戏丢包；严禁由 UDP 包计数反推游戏丢包率；SDR 中继与直连服务器严格区分标注。

---

## 2. CS2 端点识别与 SDR 判定算法（`Cs2EndpointClassifier`）

### 2.1 输入源
从 `Hub.Apps.Flows` 读取 `App == "cs2.exe"` 且最近 30 秒活跃的 IPv4/IPv6 UDP 流（按 `Remote IP + RemotePort` 聚合），叠加当前 GSI 状态与可选控制台日志中的目标地址线索。

### 2.2 过滤与降权规则
- **硬排除**：回环（`127.0.0.0/8`, `::1`）、未指定、链路本地、广播、组播、私网（RFC1918 / CGNAT `100.64.0.0/10` / ULA）。
- **分类识别**：
  - `DirectServer`（直连游戏服）：公网 UDP、双向高频率持续包流（如总 PPS >= 15 且上/下行均 >= 4 PPS、持续 >= 5 秒）、端口非典型语音/Web/DNS（排除 53/123/80/443/3478-3481），且未命中 SDR 特征。
  - `SdrRelay`（Steam Datagram Relay 中继）：命中以下任一条件并在 `Evidence` 明确标注命中项：
    1. 控制台日志出现 `SDR` / `SteamDatagram` / `relay` 且指向该 IP；
    2. ASN 为 `AS32590`（Valve Corporation）；
    3. 命中常见 Valve SDR IPv4 段（如 `162.254.192.0/22`、`155.133.224.0/19`、`146.66.152.0/21`、`103.10.124.0/23`、`103.28.54.0/23`、`185.25.180.0/22`、`192.69.96.0/22`、`205.196.6.0/24`、`208.78.164.0/22`）或 rDNS 包含 `valve`/`sdr`/`relay`/`steampipe`。
  - `SteamService`：Steam CM / 平台端口（27017-27020 非高 PPS、443/80 TCP）或极低频 UDP 心跳。
  - `PerfectWorldBackend`：来自完美世界平台辅助进程或仅 Web/HTTP/低频信令连接。
  - `Voice`：常见语音/STUN/TURN 特征（3478/3479/19302 或单向突发音频流特征）。
  - `Unknown`：无法满足上述分类或置信度低于门槛。

### 2.3 置信度与候选排序（0–100）
- 基础公网双向 UDP：+35
- 持续 PPS（≥ 40: +25，≥ 15: +18，≥ 8: +10）
- 持续时间（≥ 30s: +15，≥ 10s: +8）
- 上下行双向均衡性（`min(in,out)/max(in,out) >= 0.15`: +10）
- GSI 处于 `warmup/live/intermission` 或日志匹配该 IP（日志匹配 +20，GSI 在局内 +10）
- 游戏常用高端口（`27000–27100` 或 `10000–65535` 非系统端口）：+5
- 置信度 < 45 时主选端点标记 `uncertain = true`（UI 显式提示「服务器候选待确认」）。

---

## 3. 数据源分级与优雅降级策略

| 级别 | 可用数据源 | 能力边界 | 缺失项表现 |
|---|---|---|---|
| **Level A** | 管理员 ETW + GSI + `-condebug` 只读日志 | 完整端点/UDP IAT/对局状态机/比分/回合/游戏自身遥测（丢包、抖动、Ping、Tick 遗漏、指令遗漏） | 全能力 |
| **Level B** | 管理员 ETW + GSI | 完整端点/UDP IAT/精确对局切分/比分/回合；无游戏自身日志遥测 | 游戏遥测显示「不可用（未启用 -condebug）」 |
| **Level C** | 管理员 ETW（无 GSI、无日志） | 端点/UDP IAT/主动探测/异常取证；按 UDP 流启停与静默窗切分对局 | 地图/模式/比分显示「不可用」；对局标记「对局边界待确认」 |
| **Level D** | 非管理员模式 | 无法捕获 UDP 流量；仅支持 GSI 接收、ICMP 路径探测、网关监测、网卡错误统计 | 明确显示「受限模式：UDP 自动识别需要管理员权限」，提示一键 UAC 提权 |

---

## 4. 增量 SQLite Schema 迁移方案（`src/Data/Db.cs`）

新增 `schema_meta(key TEXT PRIMARY KEY, value TEXT NOT NULL)` 记录 `schema_version = "2"`，**完全不修改/删除原有 10 张表任何列**：

```sql
CREATE TABLE IF NOT EXISTS schema_meta(
    key TEXT PRIMARY KEY,
    value TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS cs2_matches(
    id TEXT PRIMARY KEY,
    started INTEGER NOT NULL,
    ended INTEGER,
    status TEXT NOT NULL,            -- active | ended | recovered | uncertain
    map TEXT,
    mode TEXT,
    score_ct INTEGER,
    score_t INTEGER,
    result TEXT,                     -- win | loss | tie | left | unknown
    server_ip TEXT,
    server_port INTEGER,
    endpoint_type TEXT,              -- DirectServer | SdrRelay | Unknown
    isp TEXT,
    asn TEXT,
    severity TEXT NOT NULL,          -- ok | warn | bad
    json TEXT NOT NULL               -- 完整 Cs2MatchRecord
);
CREATE INDEX IF NOT EXISTS cs2_matches_started ON cs2_matches(started DESC);
CREATE INDEX IF NOT EXISTS cs2_matches_map ON cs2_matches(map);
CREATE INDEX IF NOT EXISTS cs2_matches_server ON cs2_matches(server_ip);
CREATE INDEX IF NOT EXISTS cs2_matches_asn ON cs2_matches(asn);

CREATE TABLE IF NOT EXISTS cs2_match_samples(
    match_id TEXT NOT NULL,
    t INTEGER NOT NULL,
    json TEXT NOT NULL,
    PRIMARY KEY(match_id, t)
) WITHOUT ROWID;
CREATE INDEX IF NOT EXISTS cs2_samples_t ON cs2_match_samples(t);

CREATE TABLE IF NOT EXISTS cs2_match_routes(
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    match_id TEXT NOT NULL,
    t INTEGER NOT NULL,
    server_ip TEXT,
    reason TEXT,
    json TEXT NOT NULL               -- 跳数组（hop/ip/name/asn/isp/avg/lossPct/status）
);
CREATE INDEX IF NOT EXISTS cs2_routes_match ON cs2_match_routes(match_id, t);

CREATE TABLE IF NOT EXISTS cs2_anomalies(
    id TEXT PRIMARY KEY,
    match_id TEXT,
    started INTEGER NOT NULL,
    ended INTEGER,
    type TEXT NOT NULL,
    severity TEXT NOT NULL,          -- info | warn | critical
    is_manual INTEGER NOT NULL,      -- 0 自动 | 1 手动打点
    server_ip TEXT,
    json TEXT NOT NULL               -- 含前后取证窗口、网关/参考/路由/日志/诊断
);
CREATE INDEX IF NOT EXISTS cs2_anomalies_match ON cs2_anomalies(match_id, started DESC);
CREATE INDEX IF NOT EXISTS cs2_anomalies_started ON cs2_anomalies(started DESC);
```

- 向下兼容：原版 v1 数据库首次由新版打开时自动补建上述 5 张表并写入 `schema_version=2`，原有 `targets/samples/routes/events/comments/settings/alerts/asn/app_rules/app_sessions` 数据零改动、零丢失。
- 崩溃恢复：活跃对局每 10 秒持久化一次 `cs2_matches` checkpoint；启动时将所有 `ended IS NULL AND status='active'` 记录自动收尾为 `status='recovered'`。

---

## 5. 环形缓冲区、采样与存储上限设计
- **采样频率**：
  - 闲置态（未检测到 `cs2.exe`）：每 3 秒轻量轮询进程列表，停止网关/参考目标/CS2 控制台日志轮询。
  - 监测态（检测到 `cs2.exe`）：每秒 1 帧（`1 Hz`，可配置 `1–10 s`），仅对当前活跃主端点和默认网关/参考目标低开销探测。
- **环形缓冲区（`Cs2TelemetryRingBuffer`）**：
  - 默认容量 600 帧（10 分钟 @ 1 Hz），每帧约 0.5 KB，总常驻内存 < 0.5 MB；日志环形队列上限 500 条（< 128 KB）。
  - 异常取证窗口：默认异常前 `30s` + 异常期间 + 异常后 `20s`，恢复或超时（最大 60s）后落盘一次。
- `src/Cs2/Cs2PcapHelper.cs`：默认关闭；开启后仅保存轻量 PCAPNG 合成数据包头/元数据（单文件上限 20 MB，总目录默认上限 100 MB，超限自动滚动删除最旧文件），并在 UI 明确说明限制（ETW 不提供 L2/UDP 完整负载，仅能记录真实 IP/端口/方向/包长/时间戳元数据）。
- **磁盘空间配额**：
  - 设置项同时支持「历史保留天数（默认 30 天）」与「最大数据目录空间 MB（默认 1024 MB）」，清理时按天数删除过期对局并在超额时按时间从旧到新清理已结束对局。

---

## 6. REST API 契约（`/api/cs2/*`）

| 方法 | 路径 | 说明 |
|---|---|---|
| `GET` | `/api/cs2/status` | 实时全量状态（运行态、数据源状态、当前对局、主选端点与候选列表、最新遥测、曲线尾部、故障定位、最近异常） |
| `GET` | `/api/cs2/config` / `PUT /api/cs2/config` | 读写 CS2 专属设置 |
| `POST` | `/api/cs2/gsi` | CS2 官方 GSI 回环回调（免 `X-TraceMe` 浏览器头，强制仅限 loopback 来源 IP） |
| `GET` | `/api/cs2/gsi/status` | 检测 Steam/CS2 路径、GSI 配置文件状态、`-condebug` `console.log` 状态 |
| `POST` | `/api/cs2/gsi/install` | 用户确认后写入 `gamestate_integration_traceme.cfg` |
| `POST` | `/api/cs2/mark` | 手动打点“我刚卡顿了”，冻结并归档缓冲区上下文 |
| `GET` | `/api/cs2/matches` | 分页/筛选查询历史对局（日期/地图/IP/运营商/ASN/严重度/关键字） |
| `GET` | `/api/cs2/matches/{id}` | 单场对局详情（含采样曲线、路由历史、异常列表） |
| `DELETE` | `/api/cs2/matches/{id}` | 删除单场对局及关联采样/路由/异常 |
| `POST` | `/api/cs2/matches/compare` | 多场对局横向对比 |
| `GET` | `/api/cs2/matches/{id}/report?format=html\|csv\|json\|pdf` | 导出 15 项中文对局诊断报告 |
| `GET` | `/api/cs2/matches/{id}/evidence.zip` | 整场对局原始证据包 ZIP 下载 |
| `GET` | `/api/cs2/servers` | 服务器历史质量统计（区分直连/SDR，支持网段/运营商/ASN/时间筛选） |
| `POST` | `/api/cs2/servers/compare` | 多服横向对比与趋势 |
| `GET` | `/api/cs2/anomalies` | 集中检索异常事件与手动打点 |
| `GET` | `/api/cs2/anomalies/{id}` | 单条异常取证详情（前后指标对比、路由、日志） |
| `GET` | `/api/cs2/anomalies/{id}/evidence.zip` | 单条异常证据包 ZIP 下载 |
| `POST` | `/api/cs2/routes/compare` | 跨对局路由差异对比 |
| `GET` | `/api/cs2/storage` / `POST /api/cs2/storage/cleanup` / `POST /api/cs2/storage/dir` | 存储空间统计、清理与配置数据目录 |
| `POST` | `/api/cs2/autostart` | 切换可选开机自启（写 `HKCU\...\Run`） |
