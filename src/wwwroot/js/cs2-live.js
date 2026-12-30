import { get, post } from './api.js';
import { $, esc, fmtMs, fmtPct, fmtTime, fmtDuration, toast, setHtml } from './util.js';
import { elevate } from './forms.js';

const STATE_ZH = {
  Idle: '闲置等待', GameStarted: '游戏已启动', MainMenu: '主菜单', Matching: '匹配中',
  Connecting: '连接服务器中', Warmup: '热身阶段', LiveMatch: '正式比赛', RoundChanged: '回合切换',
  Disconnected: '连接中断（等待重连）', Reconnecting: '正在重连', MatchEnded: '比赛结束',
  LeftMatch: '已退出比赛', ServerSwitched: '同场换服', GameExited: '游戏已退出'
};
const PROBE_ZH = { ok: '正常响应', icmp_restricted: '不响应探测 / ICMP 受限', no_response: '全路径无响应', unknown: '未知' };
const EP_TYPE_ZH = { DirectServer: '直连游戏服', SdrRelay: 'Steam SDR 中继', SteamService: 'Steam 服务', Voice: '语音/STUN', PerfectWorldBackend: '完美后台', Unknown: '待确认' };
const fmtOpt = (v, suf = '', d = 1) => v == null ? '不可用' : Number(v).toFixed(d) + suf;

function drawCurve(canvas, curve) {
  const dpr = window.devicePixelRatio || 1;
  const w = canvas.clientWidth || 720, h = canvas.clientHeight || 220;
  if (canvas.width !== Math.round(w * dpr) || canvas.height !== Math.round(h * dpr)) {
    canvas.width = Math.round(w * dpr); canvas.height = Math.round(h * dpr);
  }
  const g = canvas.getContext('2d');
  g.setTransform(dpr, 0, 0, dpr, 0, 0);
  g.clearRect(0, 0, w, h);
  const cs = getComputedStyle(document.documentElement);
  const mute = cs.getPropertyValue('--mute').trim();
  const grid = cs.getPropertyValue('--graph-grid').trim();
  const line = cs.getPropertyValue('--graph-line').trim();
  const loss = cs.getPropertyValue('--graph-loss').trim();
  const warn = cs.getPropertyValue('--warn').trim();
  g.font = '11px "Microsoft YaHei","Segoe UI",sans-serif';

  if (!curve || curve.length < 2) {
    g.fillStyle = mute; g.textAlign = 'center';
    g.fillText('暂无实时曲线数据（启动 CS2 进入对局后自动采集）', w / 2, h / 2);
    return;
  }

  const L = 44, R = 12, T = 18, B = 24, pw = w - L - R, ph = h - T - B;
  const vals = curve.map(x => x.probeRttMs).filter(v => v != null);
  const maxRtt = Math.max(30, (vals.length ? Math.max(...vals) : 30) * 1.18);
  const t0 = curve[0].t, t1 = Math.max(t0 + 1000, curve[curve.length - 1].t);
  const X = t => L + (t - t0) / (t1 - t0) * pw;
  const Y = v => T + ph * (1 - Math.min(1, Math.max(0, v / maxRtt)));

  for (let i = 0; i <= 4; i++) {
    const v = maxRtt * i / 4, y = Math.round(Y(v)) + 0.5;
    g.strokeStyle = grid; g.beginPath(); g.moveTo(L, y); g.lineTo(w - R, y); g.stroke();
    g.fillStyle = mute; g.textAlign = 'right'; g.fillText(Math.round(v), L - 6, y + 4);
  }
  // 丢包柱与 UDP 间隔异常标记
  for (const s of curve) {
    const x = X(s.t);
    if (s.probeStatus === 'ok' && (s.probeLossPct || 0) > 0) {
      g.fillStyle = loss; g.globalAlpha = Math.min(0.85, 0.25 + (s.probeLossPct / 20));
      g.fillRect(x - 1.5, T, 3, ph); g.globalAlpha = 1;
    }
    if ((s.udpIatAnomalyCount || 0) > 0) {
      g.fillStyle = warn; g.fillRect(x - 1, h - B - 6, 2, 6);
    }
  }
  // 延迟曲线
  g.strokeStyle = line; g.lineWidth = 1.8; g.beginPath();
  let pen = false;
  for (const s of curve) {
    if (s.probeRttMs == null) { pen = false; continue; }
    if (!pen) { g.moveTo(X(s.t), Y(s.probeRttMs)); pen = true; } else g.lineTo(X(s.t), Y(s.probeRttMs));
  }
  g.stroke();

  // 抖动曲线
  g.strokeStyle = '#0891b2'; g.lineWidth = 1.2; g.beginPath();
  pen = false;
  for (const s of curve) {
    if (s.probeJitterMs == null) { pen = false; continue; }
    if (!pen) { g.moveTo(X(s.t), Y(s.probeJitterMs)); pen = true; } else g.lineTo(X(s.t), Y(s.probeJitterMs));
  }
  g.stroke();

  g.fillStyle = mute; g.textAlign = 'left'; g.fillText(fmtTime(t0), L, h - 6);
  g.textAlign = 'right'; g.fillText(fmtTime(t1), w - R, h - 6);
  g.textAlign = 'left'; g.fillStyle = line; g.fillText('— 主动探测延迟(ms)', L + 4, 11);
  g.fillStyle = '#0891b2'; g.fillText('— 抖动(ms)', L + 126, 11);
  g.fillStyle = loss; g.fillText('▮ 探测丢包', L + 206, 11);
  g.fillStyle = warn; g.fillText('▮ UDP间隔异常', L + 282, 11);
}

export function mount(root) {
  let dead = false, timer = null, snap = null;

  root.innerHTML = `
    <div class="row pagehead" style="margin-bottom:10px">
      <div class="grow">
        <h2 style="font-size:19px">CS2 完美平台实时监测</h2>
        <div class="mute" id="cs2Sub">正在加载实时状态…</div>
      </div>
      <button class="cs2-mark-btn" id="btnMark" title="快捷键 F8">● 我刚卡顿了 (F8)</button>
      <a href="#/cs2/matches"><button type="button">历史对局</button></a>
      <a href="#/settings"><button type="button">监测设置</button></a>
    </div>
    <div id="srcBar" style="margin-bottom:12px"></div>
    <div id="cs2Hero" style="margin-bottom:12px"></div>
    <div class="panel" style="margin-bottom:12px">
      <div class="hd"><h3>实时延迟 / 抖动 / 丢包与 UDP 特征曲线</h3><span class="mute grow" id="curveHint">1Hz 滚动环形缓冲区（最多 10 分钟）</span></div>
      <div class="bd"><canvas class="cs2-canvas" id="cs2Chart"></canvas></div>
    </div>
    <div class="cs2-grid2" style="margin-bottom:12px">
      <div class="panel"><div class="hd"><h3>多源网络故障定位</h3><span class="spacer"></span><span id="diagConf" class="badge plain"></span></div><div class="bd" id="cs2Diag"></div></div>
      <div class="panel"><div class="hd"><h3>最近异常与手动打点</h3><span class="spacer"></span><a href="#/cs2/evidence" class="sm">查看全部 →</a></div><div class="list" id="cs2Recent"></div></div>
    </div>
    <details class="panel" style="margin-bottom:12px" id="candBox">
      <summary class="hd" style="cursor:pointer"><h3>候选端点列表与识别依据</h3><span class="mute grow" id="candCount"></span></summary>
      <div class="bd" style="padding:0;overflow-x:auto" id="cs2Cands"></div>
    </details>
    <div class="panel flush">
      <div class="hd"><h3>当前逐跳路由</h3><span class="mute grow">提示：主动探测路由路径可能与 CS2 实际游戏 UDP/SDR 路径存在差异</span></div>
      <div class="bd" id="cs2Route"></div>
    </div>`;

  $('#btnMark', root).onclick = async () => {
    try {
      const note = prompt('可选备注（留空直接打点）：', '我刚卡顿了');
      if (note === null) return;
      const ev = await post('/cs2/mark', { note });
      toast(`已保存手动打点与前后缓冲证据（ID: ${ev.id}）`, 'warn', 6000);
      load();
    } catch (e) { toast('打点失败：' + e.message, 'warn'); }
  };

  async function load() {
    try {
      snap = await get('/cs2/status');
      if (!dead) render();
    } catch (e) {
      if (!dead) $('#cs2Sub', root).textContent = '加载失败：' + e.message;
    }
  }

  function render() {
    const s = snap; if (!s) return;
    const ds = s.dataSource || {};
    const m = s.activeMatch;
    const p = s.primary;
    const lat = s.latestSample || {};
    const stZh = STATE_ZH[s.matchState] || s.matchState;

    $('#cs2Sub', root).textContent = s.idleMode
      ? '当前处于闲置低耗态（未检测到 cs2.exe 运行；进入游戏后自动切换为高频监测态）'
      : `监测中 · 状态：${stZh} · 环形缓冲 ${s.ringBufferCount}/${s.ringBufferCapacity} 帧`;

    const srcHtml = `<div class="cs2-srcbar">
      <span class="badge ${ds.level === 'A' ? 'good' : ds.level === 'B' ? 'good' : ds.level === 'C' ? 'warn' : 'bad'}">数据源 ${esc(ds.level || 'D')} 级</span>
      <span class="chip ${ds.etwActive ? 'good' : 'warn'}">${ds.etwActive ? 'ETW 已启用' : 'ETW 未启用'}</span>
      <span class="chip ${ds.gsiActive ? 'good' : ds.gsiInstalled ? 'warn' : ''}">${ds.gsiActive ? 'GSI 实时在线' : ds.gsiInstalled ? 'GSI 已配置待启动' : 'GSI 未配置'}</span>
      <span class="chip ${ds.gameTelemetryAvailable ? 'good' : ds.consoleLogAvailable ? 'warn' : ''}">${ds.gameTelemetryAvailable ? '游戏遥测可用' : ds.consoleLogAvailable ? '日志已连（待遥测）' : '游戏遥测不可用（未启 -condebug）'}</span>
      <span class="spacer"></span>
      ${!ds.elevated ? '<button class="sm" id="cs2Elev">以管理员重启以捕获 UDP</button>' : ''}
      ${!ds.gsiInstalled ? '<a href="#/settings"><button class="sm">一键配置 GSI</button></a>' : ''}
    </div>`;
    if (setHtml($('#srcBar', root), srcHtml)) $('#cs2Elev', root)?.addEventListener('click', elevate);

    // 质量灯
    const lightCls = s.diagnosis?.severity === 'bad' ? 'bad' : s.diagnosis?.severity === 'warn' ? 'warn' : s.diagnosis?.severity === 'ok' ? 'good' : '';
    const lightTxt = s.diagnosis?.severity === 'bad' ? '异常' : s.diagnosis?.severity === 'warn' ? '波动' : s.diagnosis?.severity === 'ok' ? '正常' : '等待数据';
    const epBadge = p ? (p.isSdr ? '<span class="cs2-tag-sdr">Steam SDR 中继</span>' : '<span class="cs2-tag-direct">直连游戏服</span>') : '<span class="badge plain">未锁定端点</span>';
    const probeLossTxt = lat.probeStatus === 'icmp_restricted'
      ? '<span class="warn" style="font-size:13px">ICMP 受限</span>'
      : lat.probeStatus === 'no_response' ? '<span class="warn" style="font-size:13px">无响应</span>'
      : fmtOpt(lat.probeLossPct, '%');

    const durMs = m ? (Date.now() - m.started) : 0;
    const heroHtml = `<div class="panel"><div class="bd col" style="gap:12px">
      <div class="row">
        <span class="dot ${lightCls}" style="width:12px;height:12px"></span>
        <b style="font-size:16px">${esc(stZh)}</b>
        ${m?.map ? `<span class="chip game">${esc(m.map)}</span>` : '<span class="chip">地图: 不可用</span>'}
        ${m?.scoreCt != null ? `<span class="chip">比分 ${m.scoreCt}:${m.scoreT}</span>` : ''}
        ${m ? `<span class="mute">时长 ${fmtDuration(durMs)}</span>` : ''}
        ${m?.boundaryUncertain ? '<span class="badge warn">对局边界待确认</span>' : ''}
        <span class="spacer"></span>
        <span class="badge ${lightCls || 'plain'}">质量灯：${lightTxt}</span>
      </div>
      <div class="row" style="font-size:13.5px">
        <span><b>当前服务器：</b><span class="mono">${p ? esc(p.ip + ':' + p.port) : '未检测到活跃对局服务器'}</span></span>
        ${epBadge}
        ${p ? `<span class="mute">置信度 ${p.confidence}% · ${esc([p.region, p.isp, p.asn].filter(Boolean).join(' / ') || '归属/运营商待解析')}</span>` : ''}
      </div>
      ${s.endpointUncertain && s.cs2Running ? `<div class="banner" style="margin:0">${esc(s.endpointUncertaintyReason || '候选端点待确认')}</div>` : ''}
      <div class="cs2-kpis">
        <div class="cs2-kpi"><b>${fmtOpt(lat.probeRttMs, ' ms')}</b><span>当前主动探测延迟${s.baselineRttMs ? `（基线 ${s.baselineRttMs}）` : ''}</span></div>
        <div class="cs2-kpi"><b>${fmtOpt(m?.avgRttMs, ' ms')}</b><span>对局均值 / P95 ${fmtOpt(m?.p95RttMs)} / P99 ${fmtOpt(m?.p99RttMs)}</span></div>
        <div class="cs2-kpi"><b>${probeLossTxt}</b><span>主动探测丢包（≠游戏丢包）</span></div>
        <div class="cs2-kpi"><b>${fmtOpt(lat.gameReportedLossPct, '%')}</b><span>游戏自身报告丢包</span></div>
        <div class="cs2-kpi"><b>${fmtOpt(lat.probeJitterMs, ' ms')}</b><span>探测抖动（游戏抖动 ${fmtOpt(lat.gameReportedJitterMs)}）</span></div>
        <div class="cs2-kpi"><b>${lat.tickMissCount ?? '不可用'} / ${lat.commandDropCount ?? '不可用'}</b><span>Tick 遗漏 / 指令遗漏</span></div>
        <div class="cs2-kpi"><b>${lat.udpPpsIn != null ? `${lat.udpPpsIn}/${lat.udpPpsOut}` : '不可用'}</b><span>UDP 收/发 PPS</span></div>
        <div class="cs2-kpi"><b>${fmtOpt(lat.udpIatJitterMs, ' ms')}</b><span>UDP 到达间隔抖动（异常 ${lat.udpIatAnomalyCount ?? 0}）</span></div>
        <div class="cs2-kpi"><b>${fmtOpt(lat.gatewayRttMs, ' ms')}</b><span>本地网关延迟（丢包 ${fmtOpt(lat.gatewayLossPct, '%')}）</span></div>
        <div class="cs2-kpi"><b>${fmtOpt(lat.referenceRttMs, ' ms')}</b><span>参考节点延迟（${esc(lat.referenceIp || '—')}）</span></div>
      </div>
    </div></div>`;
    setHtml($('#cs2Hero', root), heroHtml);

    drawCurve($('#cs2Chart', root), s.curve || []);

    // 故障定位
    const dg = s.diagnosis;
    if (dg) {
      $('#diagConf', root).textContent = `可信度：${dg.confidenceLevel}（${dg.confidenceScore}/100）`;
      $('#diagConf', root).className = `badge ${dg.severity === 'bad' ? 'bad' : dg.severity === 'warn' ? 'warn' : dg.severity === 'ok' ? 'good' : 'plain'}`;
      setHtml($('#cs2Diag', root), `
        <div style="font-size:15px;margin-bottom:6px"><b>定位：${esc(dg.location)}</b> — ${esc(dg.summary)}</div>
        ${dg.evidence?.length ? `<div class="mute" style="font-size:12px"><b>证据：</b><ul style="margin:4px 0;padding-left:18px">${dg.evidence.map(x => `<li>${esc(x)}</li>`).join('')}</ul></div>` : ''}
        ${dg.reasoning?.length ? `<div class="mute" style="font-size:12px"><b>判断依据：</b><ul style="margin:4px 0;padding-left:18px">${dg.reasoning.map(x => `<li>${esc(x)}</li>`).join('')}</ul></div>` : ''}
        ${dg.unruledOut?.length ? `<div class="warn" style="font-size:12px"><b>未排除项：</b><ul style="margin:4px 0;padding-left:18px">${dg.unruledOut.map(x => `<li>${esc(x)}</li>`).join('')}</ul></div>` : ''}`);
    } else {
      setHtml($('#cs2Diag', root), '<div class="mute">等待采集足够的监测样本后给出综合定位…</div>');
    }

    // 最近异常
    const anoms = s.recentAnomalies || [];
    setHtml($('#cs2Recent', root), anoms.length
      ? anoms.slice(0, 6).map(a => `<div class="item"><span class="sev ${a.severity}"></span><span class="t" style="width:130px">${fmtTime(a.started, true)}</span><div class="grow"><b>${esc(a.type)}</b>${a.isManual ? ' <span class="badge warn">手动</span>' : ''}<div class="mute" style="font-size:12px">${esc(a.summary)}</div></div></div>`).join('')
      : '<div class="empty" style="padding:20px">暂无异常或手动打点记录。</div>');

    // 候选端点
    const cands = s.candidates || [];
    $('#candCount', root).textContent = `共 ${cands.length} 个候选端点`;
    setHtml($('#cs2Cands', root), cands.length
      ? `<table><thead><tr><th class="l">IP:端口</th><th class="l">类型</th><th>置信度</th><th>PPS (收/发)</th><th>UDP IAT 抖动/最大</th><th class="l">运营商/ASN</th><th class="l">识别依据</th></tr></thead><tbody>${cands.map(c => `
        <tr><td class="l mono">${esc(c.ip)}:${c.port}</td><td class="l">${c.isSdr ? '<span class="cs2-tag-sdr">SDR 中继</span>' : esc(EP_TYPE_ZH[c.type] || c.type)}</td>
        <td>${c.confidence}%</td><td>${c.ppsIn}/${c.ppsOut}</td><td>${fmtOpt(c.udpIatJitterMs)} / ${fmtOpt(c.udpIatMaxGapMs)} ms</td>
        <td class="l mute">${esc([c.asn, c.isp, c.region].filter(Boolean).join(' · ') || '未知')}</td>
        <td class="l mute" style="white-space:normal;max-width:340px;font-size:12px">${esc((c.evidence || []).join('；'))}</td></tr>`).join('')}</tbody></table>`
      : '<div class="empty" style="padding:20px">当前无活跃候选端点（需要管理员权限开启 ETW 且 cs2.exe 产生公网 UDP 流量）。</div>');

    // 逐跳路由
    const rt = s.latestRoute;
    setHtml($('#cs2Route', root), rt?.hops?.length
      ? `<table><thead><tr><th>跳数</th><th class="l">IP 地址</th><th class="l">归属/运营商/ASN</th><th>均值 ms</th><th>最新 ms</th><th>探测丢包</th><th class="l">状态</th></tr></thead><tbody>${rt.hops.map(h => `
        <tr class="${h.ip ? '' : 'noresp'}"><td>${h.hop}</td><td class="l mono">${esc(h.ip || '无回应 (*)')}</td>
        <td class="l mute">${esc([h.asn, h.isp, h.region].filter(Boolean).join(' · ') || '—')}</td>
        <td>${fmtMs(h.avgMs)}</td><td>${fmtMs(h.lastMs)}</td><td>${fmtPct(h.lossPct)}</td><td class="l">${esc(PROBE_ZH[h.status] || h.status)}</td></tr>`).join('')}</tbody></table>`
      : '<div class="empty" style="padding:20px">暂无逐跳路由数据（锁定 CS2 对局服务器后自动追踪）。</div>');
  }

  const onMark = () => load();
  document.addEventListener('tm-cs2-mark', onMark);
  load();
  timer = setInterval(() => { if (!document.hidden) load(); }, 2000);
  return { destroy() { dead = true; clearInterval(timer); document.removeEventListener('tm-cs2-mark', onMark); } };
}
