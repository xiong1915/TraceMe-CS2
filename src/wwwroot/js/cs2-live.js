import { get, post } from './api.js';
import { $, esc, fmtMs, fmtPct, fmtTime, fmtDuration, toast, setHtml, openDialog, copyText, openMatchReport } from './util.js';
import { elevate } from './forms.js';

export const STATE_ZH = {
  Idle: '待机等待游戏', GameStarted: '游戏已启动', MainMenu: '主菜单', Matching: '匹配中',
  Connecting: '正在连接服务器', Warmup: '热身阶段', LiveMatch: '正式比赛', RoundChanged: '回合切换',
  Disconnected: '连接中断（等待重连）', Reconnecting: '正在重连', MatchEnded: '比赛结束',
  LeftMatch: '已退出比赛', ServerSwitched: '同场换服', GameExited: '游戏已退出'
};
const PROBE_ZH = { ok: '正常响应', bad: '异常', warn: '警告', icmp_restricted: '不响应探测 / ICMP 受限', no_response: '全路径无响应', unknown: '未知' };
const EP_TYPES = ['Unknown','DirectServer','SdrRelay','SteamService','PerfectWorldBackend','Voice'];
const EP_TYPE_ZH = { DirectServer: '直连游戏服', SdrRelay: 'Steam SDR 中继', SteamService: 'Steam 服务', Voice: '语音/STUN', PerfectWorldBackend: '完美后台', Unknown: '待确认' };
const fmtOpt = (v, suf = '', d = 1) => v == null ? '不可用' : Number(v).toFixed(d) + suf;

function drawCurve(canvas, curve, pointer, interval) {
  const dpr = window.devicePixelRatio || 1;
  const w = canvas.clientWidth || 720, h = canvas.clientHeight || 230;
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
  const warn = cs.getPropertyValue('--warn').trim();
  g.font = '11.5px -apple-system,"PingFang SC","Microsoft YaHei UI","Segoe UI",sans-serif';

  const latest = curve.at(-1);
  const clock = $('#trendTime', canvas.parentElement);
  const values = canvas.parentElement.querySelectorAll('.tm-legend strong');
  const lossOf = s => s.probeStatus === 'ok' ? s.probeLossPct : null;
  if (!latest) {
    values.forEach(el => el.textContent = '—');
    clock.textContent = '正在等待首个样本';
    return;
  }
  const left = 48, right = w - 14, width = right - left;
  const start = curve[0].t, span = Math.max(1000, latest.t - start);
  const X = s => left + (s.t - start) / span * width;
  const focus = pointer == null ? latest : curve.reduce((a,b) =>
    Math.abs(X(a) - pointer) < Math.abs(X(b) - pointer) ? a : b);
  // UDP 统计窗口可能重叠，仅统计出现异常的样本数。
  const mean = read => {
    const nums = curve.map(read).filter(Number.isFinite);
    return nums.length ? nums.reduce((sum,v) => sum+v,0)/nums.length : null;
  };
  const intervals = curve.filter(s => Number.isFinite(s.udpIatAnomalyCount));
  const readings = pointer == null ? [
    fmtOpt(mean(s=>s.probeRttMs),' ms'), fmtOpt(mean(s=>s.probeJitterMs),' ms'),
    curve.every(s=>s.probeStatus==='icmp_restricted') ? 'ICMP 受限' : fmtOpt(mean(lossOf),'%'),
    intervals.length ? intervals.filter(s=>s.udpIatAnomalyCount>0).length+' / '+intervals.length : '不可用'
  ] : [fmtOpt(focus.probeRttMs, ' ms'), fmtOpt(focus.probeJitterMs, ' ms'),
    focus.probeStatus === 'icmp_restricted' ? 'ICMP 受限' : fmtOpt(lossOf(focus), '%'),
    fmtOpt(focus.udpIatAnomalyCount, ' 次', 0)];
  const labels = pointer == null ? ['平均延迟','平均抖动','平均探测丢包','UDP 间隔异常样本'] :
    ['探测延迟','探测抖动','探测丢包','UDP 间隔异常'];
  values.forEach((el,i) => {
    el.parentElement.firstChild.textContent = labels[i];
    el.textContent = readings[i];
  });
  clock.textContent = (pointer == null ? '统计截至 ' : '选中采样 ') + fmtTime(focus.t) + '  ·  ' + curve.length + ' 个样本';
  const rule = (x,y,x2,y2,color) => {
    g.beginPath(); g.strokeStyle = color; g.lineWidth = 1;
    g.moveTo(x,y); g.lineTo(x2,y2); g.stroke();
  };
  const ticks = Math.min(Math.floor(span / 1000), Math.max(1, Math.floor(width / 108)));
  for (let i=0; i<=ticks; i++) {
    if (i && curve.length === 1) break;
    const x = left + width*i/ticks;
    rule(x,10,x,h-28,grid);
    g.fillStyle = mute; g.textAlign = !i ? 'left' : i === ticks ? 'right' : 'center';
    g.fillText(fmtTime(start + span*i/ticks),x,h-6);
  }
  if (pointer != null) {
    g.setLineDash([4,3]); rule(X(focus),6,X(focus),h-26,mute); g.setLineDash([]);
  }
  function dot(x,y,r,color) {
    g.beginPath(); g.arc(x,y,r,0,Math.PI*2); g.fillStyle = color; g.fill();
  }
  function lane(key,label,color,top,bottom,steps) {
    const valid = curve.filter(s => Number.isFinite(s[key]));
    const peak = Math.max(0,...valid.map(s => s[key]));
    const unit = peak > 100 ? 10 : peak > 20 ? 5 : 1;
    const max = Math.max(unit,Math.ceil(peak*1.12/steps/unit)*unit)*steps;
    const Y = s => bottom - (bottom-top)*s[key]/max;
    g.fillStyle = mute; g.textAlign = 'right';
    g.fillText(label,left-10,(top+bottom)/2+4);
    for (let i=0;i<=steps;i++) {
      const y = bottom - (bottom-top)*i/steps;
      rule(left,y,right,y,grid);
      if (i !== steps/2 && valid.length) g.fillText(max*i/steps,left-10,y+4);
    }
    if (!valid.length) {
      g.textAlign = 'center'; g.fillText('暂无有效读数',left+width/2,(top+bottom)/2+4);
      return;
    }
    const fill = g.createLinearGradient(0,top,0,bottom);
    fill.addColorStop(0,color+'48'); fill.addColorStop(1,color+'05');
    let prev;
    for (const s of curve) {
      if (!Number.isFinite(s[key])) { prev = null; continue; }
      if (!prev || s.t-prev.t > interval*1.6) {
        dot(X(s),Y(s),2.4,color);
      } else {
        g.beginPath(); g.moveTo(X(prev),bottom); g.lineTo(X(prev),Y(prev));
        g.lineTo(X(s),Y(s)); g.lineTo(X(s),bottom); g.fillStyle = fill; g.fill();
        g.beginPath(); g.moveTo(X(prev),Y(prev)); g.lineTo(X(s),Y(s));
        g.lineWidth=2; g.lineCap='round'; g.strokeStyle=color; g.stroke();
      }
      prev = s;
    }
    if (Number.isFinite(focus[key])) {
      dot(X(focus),Y(focus),8,color+'30'); dot(X(focus),Y(focus),4,color);
      dot(X(focus),Y(focus),1.6,'white');
    }
    if (peak && width > 250 && pointer == null) {
      const sample = valid.find(s => s[key] === peak);
      g.fillStyle=color; g.textAlign=X(sample)>left+width/2?'right':'left';
      g.fillText('峰值 '+peak.toFixed(1)+' ms',X(sample),Y(sample)-8);
    }
  }
  lane('probeRttMs','延迟',line,22,h-162,4);
  lane('probeJitterMs','抖动','#30b0c7',h-133,h-81,2);
  const count = Math.max(1,...curve.map(s=>s.udpIatAnomalyCount || 0));
  for (const [name,y,color,read,max] of [['丢包',h-55,cs.getPropertyValue('--bad'),lossOf,100],
      ['间隔',h-30,warn,s=>s.udpIatAnomalyCount,count]]) {
    g.fillStyle=mute; g.textAlign='right'; g.fillText(name,left-10,y);
    rule(left,y,right,y,grid);
    for (const s of curve) {
      const v = read(s);
      if (!(v > 0)) continue;
      g.fillStyle=color;
      const height = 4+12*Math.min(1,v/max);
      g.beginPath(); g.roundRect(X(s)-2,y-height,4,height,2); g.fill();
    }
  }
}

function lastMatchCard(m) {
  if (!m) return '<div class="empty">首场对局结束后，这里会显示网络质量和对局报告。</div>';
  const address = m.serverIp ? esc(m.serverIp) + (m.serverPort ? ':' + m.serverPort : '') : '地址不可用';
  return `
    <div class="tm-archive">
      <div class="grow"><strong>${esc(m.map || '地图未知')}</strong>
        <div class="mute">${fmtTime(m.started, true)} · ${m.isSdr ? 'SDR 中继 · ' : ''}${address}</div>
      </div>
      <a href="#/cs2/evidence?matchId=${encodeURIComponent(m.id)}">本场异常 ›</a>
      <button type="button" class="tm-report primary" data-match="${esc(m.id)}">打开报告</button>
    </div>
    <div class="tm-summary">${[['网络质量',esc(m.qualityGrade || '未评级')],['平均探测延迟',fmtOpt(m.avgRttMs,' ms')],['游戏报告丢包',fmtOpt(m.avgGameLossPct,'%')],['异常记录',m.anomalyCount == null ? '不可用' : m.anomalyCount+' 次']].map(([k,v])=>`<div>${k}<strong>${v}</strong></div>`).join('')}</div>`;
}

export function mount(root) {
  let dead = false, timer = null, snap = null;

  let range = 180, historyLoaded = false, retryAfter = 0, busy = false;
  root.innerHTML = `
    <div class="page-head">
      <div class="grow">
        <h1 class="page-title">实时监测</h1>
        <div class="page-sub" id="cs2Sub">正在读取本地监测状态…</div>
      </div>
      <button type="button" class="cs2-mark-btn" id="btnMark" title="窗口内按 F8，游戏内使用请在托盘启用全局 F8">标记卡顿 <kbd>F8</kbd></button>
    </div>

    <div id="cs2GuideArea" style="margin-bottom:14px"></div>
    <div id="cs2Hero" style="margin-bottom:14px"></div>

    <section class="panel tm-last" id="tmLast" hidden>
      <div class="hd"><h3>最近一场</h3><span class="spacer"></span><a href="#/cs2/matches">全部对局 ›</a></div>
      <div id="tmRecord"></div>
    </section>
    <div id="tmLive" hidden>
    <div class="panel" style="margin-bottom:14px">
      <div class="hd tm-chart-head">
        <h3>实时趋势</h3>
        <span class="spacer"></span>
        <div class="tm-range" role="group" aria-label="趋势时间范围">
          <button type="button" data-seconds="30" aria-pressed="false">近 30 秒</button>
          <button type="button" data-seconds="60" aria-pressed="false">近 1 分钟</button>
          <button type="button" data-seconds="180" aria-pressed="true">近 3 分钟</button>
        </div>
      </div>
      <div class="bd" style="padding:12px 16px 14px"><div class="tm-legend">${['探测延迟','探测抖动','探测丢包','UDP 间隔异常'].map(name => `<span>${name}<strong>—</strong></span>`).join('')}</div>
        <canvas class="cs2-canvas" id="cs2Chart" aria-label="探测延迟和抖动使用独立刻度，下方分别标出探测丢包和 UDP 间隔异常"></canvas>
        <div class="tm-footnote"><b id="trendTime"></b><span>移动鼠标查看采样值 · 曲线空白表示缺测 · 间隔异常不代表游戏丢包</span></div></div>
    </div>

    <div class="cs2-grid2" style="margin-bottom:14px">
      <div class="panel">
        <div class="hd">
          <h3>网络故障定位</h3>
          <span class="spacer"></span>
          <span id="diagConf" class="badge plain">等待数据</span>
        </div>
        <div class="bd" id="cs2Diag"></div>
      </div>
      <div class="panel">
        <div class="hd">
          <h3>最近异常与打点</h3>
          <span class="spacer"></span>
          <a href="#/cs2/evidence" style="font-size:12.5px;font-weight:500">查看全部 →</a>
        </div>
        <div class="list" id="cs2Recent"></div>
      </div>
    </div>

    </div>
    <div class="col tm-folds" style="gap:0">
      <details class="panel apple-fold"><summary class="hd"><svg class="fold-chev" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.8"><path d="M6 4l4 4-4 4"/></svg><h3>本地网络与探测统计</h3></summary><div class="bd cs2-kpis" id="tmNetwork"></div></details>
      <details class="panel apple-fold" id="foldTelemetry">
        <summary class="hd">
          <svg class="fold-chev" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M6 4l4 4-4 4"/></svg>
          <h3>游戏遥测与 UDP 流量明细</h3>
          <span class="spacer"></span>
          <span id="dsLevelChip" class="badge plain">数据源</span>
        </summary>
        <div class="bd" id="cs2Telemetry"></div>
      </details>

      <details class="panel apple-fold" id="foldCands">
        <summary class="hd">
          <svg class="fold-chev" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M6 4l4 4-4 4"/></svg>
          <h3>候选端点列表与识别依据</h3>
          <span class="spacer"></span>
          <span class="mute" style="font-size:12px" id="candCount">0 个候选</span>
        </summary>
        <div class="bd" style="padding:0;overflow-x:auto" id="cs2Cands"></div>
      </details>

      <details class="panel apple-fold" id="foldRoute">
        <summary class="hd">
          <svg class="fold-chev" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M6 4l4 4-4 4"/></svg>
          <h3>当前逐跳路由</h3>
          <span class="spacer"></span>
          <span class="mute" style="font-size:12px" id="routeHint">探测路径可能与实际游戏 UDP/SDR 路径不同</span>
        </summary>
        <div class="bd" style="padding:0;overflow-x:auto" id="cs2Route"></div>
      </details>
    </div>`;

  $('#tmRecord', root).onclick = e => {
    const button = e.target.closest('.tm-report');
    if (button) openMatchReport(button.dataset.match);
  };

  // 自定义 Apple 风格打点弹窗
  $('#btnMark', root).onclick = () => {
    openDialog(`
      <div class="hd"><h2>标记卡顿现场</h2><span class="spacer"></span><button type="submit" value="cancel" class="ghost sm">✕</button></div>
      <div class="bd">
        <p class="mute" style="margin:0;font-size:13px">系统会立即截取<b>卡顿前 30 秒 + 当前 + 恢复后 20 秒</b>的延迟、路由、网关与参考节点快照，永久保存到异常证据库。</p>
        <label class="f">备注（可选）<input name="note" value="我刚卡顿了" placeholder="例如：对枪瞬移、拉回、丢包红字" autofocus></label>
      </div>
      <div class="ft">
        <button type="button" value="cancel" onclick="this.closest('dialog').close()">取消</button>
        <button class="primary" value="ok">立即保存证据</button>
      </div>`,
    {
      onSubmit: async fd => {
        const note = String(fd.get('note') || '').trim() || '我刚卡顿了';
        const ev = await post('/cs2/mark', { note });
        toast(`已保存手动打点与前后缓冲证据（ID: ${ev.id}）`, 'warn', 6000);
        load();
      }
    });
  };

  async function confirmAndInstallGsi(detectedDir) {
    openDialog(`
      <div class="hd"><h2>配置 CS2 官方状态接口 (GSI)</h2><span class="spacer"></span><button type="submit" value="cancel" class="ghost sm">✕</button></div>
      <div class="bd">
        <p style="margin:0;font-size:13.5px">确认将官方回调配置文件 <code class="mono">gamestate_integration_traceme.cfg</code> 写入以下目录的 <code class="mono">game\\csgo\\cfg\\</code> 下吗？</p>
        <div class="apple-note mono">${esc(detectedDir || '自动检测 CS2 安装路径')}</div>
        <ul class="mute" style="margin:0;padding-left:18px;font-size:12.5px">
          <li>只用于读取地图、热身/正式、回合与比分，帮助准确切分每一场对局</li>
          <li><b>不会</b>修改任何游戏二进制文件、Steam 启动参数或系统网络设置</li>
        </ul>
      </div>
      <div class="ft">
        <button type="button" value="cancel" onclick="this.closest('dialog').close()">取消</button>
        <button class="primary" value="ok">确认写入配置</button>
      </div>`,
    {
      onSubmit: async () => {
        const r = await post('/cs2/gsi/install', { cs2Dir: detectedDir || null, confirmed: true });
        toast('GSI 配置文件已写入：' + r.path, 'info', 7000);
        load();
      }
    });
  }

  const chart = $('#cs2Chart', root);
  let pointer = null, frame = 0;
  function schedulePlot() {
    if (!frame) frame = requestAnimationFrame(() => {
      frame = 0;
      if (!dead && chart.clientWidth) plot();
    });
  }
  chart.onpointermove = e => { pointer = e.offsetX; schedulePlot(); };
  chart.onpointerleave = () => { pointer = null; schedulePlot(); };
  const observer = new ResizeObserver(schedulePlot);
  observer.observe(chart);
  function plot() {
    const curve = snap?.curve || [];
    const from = Math.max(snap?.activeMatch?.started || 0, (curve.at(-1)?.t || 0) - range * 1000);
    drawCurve(chart, curve.filter(x => x.t >= from), pointer, snap?.sampleIntervalMs || 1000);
  }
  $('.tm-range', root).onclick = e => {
    if (!e.target.matches('button')) return;
    range = Number(e.target.dataset.seconds);
    for (const b of e.currentTarget.children) b.setAttribute('aria-pressed', String(b === e.target));
    plot();
  };

  async function load() {
    if (busy || dead) return;
    busy = true;
    try {
      snap = await get('/cs2/status');
      if (dead) return;
      document.dispatchEvent(new CustomEvent('tm-cs2-status', { detail: snap }));
      if (!dead) render();
      if (snap.activeMatch && snap.enabled) {
        historyLoaded = false;
        retryAfter = 0;
      }
      else if (!historyLoaded && Date.now() >= retryAfter) {
        try {
          const rows = await get('/cs2/matches?limit=3');
          if (dead) return;
          setHtml($('#tmRecord', root), lastMatchCard(rows.find(x => x.ended && x.status !== 'active')));
          historyLoaded = true;
        } catch { retryAfter = Date.now() + 30000; if (!dead) setHtml($('#tmRecord', root), '<div class="empty">暂时无法读取历史对局</div>'); }
      }
    } catch (e) {
      if (!dead) $('#cs2Sub', root).textContent = '读取状态失败：' + e.message;
    } finally { busy = false; }
  }

  function render() {
    const s = snap; if (!s) return;
    const ds = s.dataSource || {};
    const m = s.activeMatch;
    const p = s.primary;
    const lat = s.latestSample || {};
    const stZh = STATE_ZH[s.matchState] || s.matchState;
    const needAdmin = !ds.elevated;
    const needGsi = !ds.gsiInstalled;
    const allReady = !needAdmin && !needGsi;

    const playing = !!m && s.enabled;
    const setup = s.enabled && !s.cs2Running && !allReady && !m;
    $('#tmLast', root).hidden = playing;
    $('#tmLive', root).hidden = !playing;
    $('#cs2Sub', root).textContent = !s.enabled ? '监测已关闭' : playing ? stZh + (m.map ? ' · ' + m.map : '') + (m.scoreCt != null && m.scoreT != null ? ' · ' + m.scoreCt + ' : ' + m.scoreT : '') + ' · ' + fmtDuration(Date.now() - m.started) : setup ? '完成准备后即可自动记录对局' : s.cs2Running ? 'CS2 已启动 · ' + stZh : '后台待机';

    // ---- 1. 新手引导 / 待机就绪卡片
    const guideEl = $('#cs2GuideArea', root);
    let guideHtml = '';
    if (setup) {
      guideHtml = `
        <div class="apple-group-title">开始前 3 步准备</div>
        <div class="apple-group">
          <div class="apple-row">
            <div class="apple-step-num ${!needAdmin ? 'done' : ''}">${!needAdmin ? '✓' : '1'}</div>
            <div class="apple-row-main">
              <b>管理员权限（捕获 CS2 游戏连接）</b>
              <span>${!needAdmin ? '已就绪，可以被动识别 CS2 的 UDP 对局服务器与完整路由。' : 'Windows 需要管理员权限才能读取游戏的 UDP 连接与中间路由地址。'}</span>
            </div>
            ${needAdmin ? '<button type="button" class="primary pill sm" id="gElev">以管理员重启</button>' : '<span class="badge good">已就绪</span>'}
          </div>
          <div class="apple-row">
            <div class="apple-step-num ${!needGsi ? 'done' : ''}">${!needGsi ? '✓' : '2'}</div>
            <div class="apple-row-main">
              <b>连接 CS2 官方状态接口 (GSI)</b>
              <span>${!needGsi ? '已配置，进入对局后自动获取地图、回合与比分。' : '仅写入官方回调配置文件，不改游戏文件或启动参数。'}</span>
            </div>
            ${needGsi ? '<button type="button" class="primary pill sm" id="gInstallGsi">一键配置 GSI</button>' : '<span class="badge good">已配置</span>'}
          </div>
          <div class="apple-row">
            <div class="apple-step-num">3</div>
            <div class="apple-row-main">
              <b>正常打开 CS2 开始对局</b>
              <span>无需手动输 IP。游戏内突然卡顿时，在托盘启用全局 <b>F8</b> 或右键托盘图标即可留存证据。</span>
            </div>
            <span class="badge plain">待启动游戏</span>
          </div>
        </div>`;
    } else if (!playing) {
      const title = !s.enabled ? '监测已关闭' : !s.cs2Running ? '等待启动 CS2' : s.matchState === 'MatchEnded' ? '对局已结束' : '等待进入对局';
      guideHtml = `<section class="panel tm-standby">
        <div class="tm-pulse"><svg viewBox="0 0 48 48" fill="none" stroke="currentColor" stroke-width="3" stroke-linejoin="round" stroke-linecap="round"><path d="M5 25h10l5-13 8 24 5-11h10"/></svg></div>
        <div class="grow"><h2>${title}</h2>
        <div class="mute">${!s.enabled ? '在偏好设置中开启 CS2 监测。' : s.cs2Running && s.endpointUncertain && s.candidates?.length ? esc(s.endpointUncertaintyReason || '候选端点待确认') : '进入对局后自动识别服务器并记录网络质量。'}</div>
        <div class="tm-sources">${ds.etwActive ? '网络采集在线' : '网络采集未连接'} · ${ds.gsiActive ? 'GSI 在线' : ds.gsiInstalled ? 'GSI 已配置' : 'GSI 未配置'}</div></div>
        <a href="#/settings">监测设置 ›</a></section>`;
    }
    guideEl.hidden = !guideHtml;
    if (setHtml(guideEl, guideHtml)) {
      $('#gElev', guideEl)?.addEventListener('click', elevate);
      $('#gInstallGsi', guideEl)?.addEventListener('click', () => confirmAndInstallGsi(ds.cs2InstallDir || ''));
    }

    // ---- 2. 连接状态概览 + 4 张核心大指标卡
    const lightCls = s.diagnosis?.severity === 'bad' ? 'bad' : s.diagnosis?.severity === 'warn' ? 'warn' : s.diagnosis?.severity === 'ok' ? 'good' : '';
    const lightTxt = s.diagnosis?.severity === 'bad' ? '网络异常' : s.diagnosis?.severity === 'warn' ? '轻微波动' : s.diagnosis?.severity === 'ok' ? '运行良好' : '等待样本';
    const epBadge = p ? (p.isSdr ? '<span class="cs2-tag-sdr">Steam SDR 中继</span>' : (EP_TYPES[p.type] ?? p.type) === 'DirectServer' ? '<span class="cs2-tag-direct">直连游戏服</span>' : '<span class="badge plain">类型待确认</span>') : '';
    const probeLossHtml = lat.probeStatus === 'icmp_restricted'
      ? '<span class="warn">ICMP 受限</span>'
      : lat.probeStatus === 'no_response' ? '<span class="warn">无响应</span>'
      : lat.probeLossPct == null ? '<span class="mute">不可用</span>'
      : `${Number(lat.probeLossPct).toFixed(1)}%`;

    const gameLossHtml = lat.gameReportedLossPct == null
      ? '<span class="mute">不可用</span>'
      : `${Number(lat.gameReportedLossPct).toFixed(1)}%`;

    const address = p ? esc(p.ip) + ':' + p.port : '等待识别服务器';
    const metric = (name,value,unit='') => `<div class="cs2-stat-card">
      <div class="cs2-stat-label">${name}</div><div class="cs2-stat-val ${value == null || String(value).includes('<') ? 'sm' : ''}">${value ?? '<span class="mute">不可用</span>'}<span class="unit">${value == null ? '' : unit}</span></div></div>`;
    const dg = s.diagnosis;
    setHtml($('#cs2Hero', root), playing ? `
      <section class="panel tm-session">
        <div class="cs2-hero-status">
          <div class="grow"><div class="tm-server">${address} ${epBadge}</div>
            <div class="mute">${esc([p?.region,p?.isp].filter(Boolean).map(x=>x==='Private network'?'专用网络':x).join(' · ') || (p ? '归属待解析' : '正在等待活跃的对局流量'))}
            ${m.boundaryUncertain ? ' · 对局边界待确认' : ''}</div></div>
          <span class="badge ${lightCls || 'plain'}">${lightTxt}</span>
        </div>
        ${s.endpointUncertain ? `<div class="tm-note warn">${esc(s.endpointUncertaintyReason || '候选端点待确认')}</div>` : ''}
        ${['warn','bad'].includes(dg?.severity) ? `<div class="tm-note ${lightCls}">${esc(dg.location)} · ${esc(dg.summary)}</div>` : ''}
        <div class="cs2-hero-grid">
          ${metric('探测延迟',lat.probeRttMs?.toFixed(1),'ms')}
          ${metric('探测丢包',probeLossHtml)}
          ${metric('游戏报告丢包',gameLossHtml)}
          ${metric('探测抖动',lat.probeJitterMs?.toFixed(1),'ms')}
        </div>
      </section>` : '');
    $('#cs2Hero', root).hidden = !playing;
    setHtml($('#tmNetwork', root), [
      ['网关延迟',fmtOpt(lat.gatewayRttMs,' ms')],['网关探测丢包',fmtOpt(lat.gatewayLossPct,'%')],
      ['参考节点 · '+esc(lat.referenceIp || '未设置'),fmtOpt(lat.referenceRttMs,' ms')],['参考探测丢包',fmtOpt(lat.referenceLossPct,'%')],
      ['延迟基线',fmtOpt(s.baselineRttMs,' ms')],['平均探测延迟',fmtOpt(m?.avgRttMs,' ms')],
      ['P95',fmtOpt(m?.p95RttMs,' ms')],['P99',fmtOpt(m?.p99RttMs,' ms')],
      ['滚动缓存',s.ringBufferCount+' / '+s.ringBufferCapacity+' 帧']
    ].map(([k,v])=>`<div class="cs2-kpi"><b>${v}</b><span>${k}</span></div>`).join(''));
    if (playing) plot();

    // ---- 4. 故障定位 & 最近异常
    if (dg) {
      $('#diagConf', root).textContent = `可信度：${dg.confidenceLevel} (${dg.confidenceScore})`;
      $('#diagConf', root).className = `badge ${dg.severity === 'bad' ? 'bad' : dg.severity === 'warn' ? 'warn' : dg.severity === 'ok' ? 'good' : 'plain'}`;
      setHtml($('#cs2Diag', root), `
        <div style="font-size:15px;font-weight:600;margin-bottom:8px">${esc(dg.location)} <span class="mute" style="font-weight:400">— ${esc(dg.summary)}</span></div>
        ${dg.evidence?.length ? `<div class="mute" style="font-size:12.5px;margin-bottom:6px"><b>证据</b><ul style="margin:3px 0 0;padding-left:18px">${dg.evidence.map(x => `<li>${esc(x)}</li>`).join('')}</ul></div>` : ''}
        ${dg.reasoning?.length ? `<div class="mute" style="font-size:12.5px;margin-bottom:6px"><b>判断依据</b><ul style="margin:3px 0 0;padding-left:18px">${dg.reasoning.map(x => `<li>${esc(x)}</li>`).join('')}</ul></div>` : ''}
        ${dg.unruledOut?.length ? `<div class="warn" style="font-size:12.5px"><b>未排除项</b><ul style="margin:3px 0 0;padding-left:18px">${dg.unruledOut.map(x => `<li>${esc(x)}</li>`).join('')}</ul></div>` : ''}`);
    } else {
      $('#diagConf', root).textContent = '等待数据';
      $('#diagConf', root).className = 'badge plain';
      setHtml($('#cs2Diag', root), '<div class="empty" style="padding:26px 12px">采集到对局样本后，会自动判断问题更可能出在本地网络、运营商链路还是游戏服务器。</div>');
    }

    const anoms = s.recentAnomalies || [];
    setHtml($('#cs2Recent', root), anoms.length
      ? anoms.slice(0, 6).map(a => `
        <div class="item">
          <span class="sev ${a.severity}"></span>
          <span class="t" style="width:128px">${fmtTime(a.started, true)}</span>
          <div class="grow">
            <b>${esc(a.type)}</b>${a.isManual ? ' <span class="badge warn">手动</span>' : ''}
            <div class="mute" style="font-size:12px;margin-top:2px">${esc(a.summary)}</div>
          </div>
        </div>`).join('')
      : '<div class="empty" style="padding:26px 12px">暂无异常或手动打点记录。卡顿时按 <b>F8</b> 即可快速记录。</div>');

    // ---- 5. 底部折叠专业明细（不重置折叠状态）
    $('#dsLevelChip', root).textContent = `数据源 ${ds.level || 'D'} 级`;
    $('#dsLevelChip', root).className = `badge ${ds.level === 'A' || ds.level === 'B' ? 'good' : ds.level === 'C' ? 'warn' : 'plain'}`;
    setHtml($('#cs2Telemetry', root), `
      <div class="row" style="margin-bottom:12px;gap:8px">
        <span class="chip ${ds.etwActive ? 'good' : 'warn'}">${ds.etwActive ? 'ETW 已启用' : 'ETW 未启用'}</span>
        <span class="chip ${ds.gsiActive ? 'good' : ds.gsiInstalled ? 'warn' : ''}">${ds.gsiActive ? 'GSI 实时在线' : ds.gsiInstalled ? 'GSI 已配置待回调' : 'GSI 未配置'}</span>
        <span class="chip ${ds.gameTelemetryAvailable ? 'good' : ds.consoleLogAvailable ? 'warn' : ''}">${ds.gameTelemetryAvailable ? '游戏遥测可用' : ds.consoleLogAvailable ? '日志已连（待遥测）' : '未检测到控制台日志'}</span>
        ${!ds.consoleLogAvailable && !ds.gameTelemetryAvailable ? '<button class="sm pill" id="gCopyCon" title="复制后添加到 Steam 的 CS2 启动选项">复制 -condebug 启动参数</button>' : ''}
      </div>
      <div class="cs2-kpis">
        <div class="cs2-kpi"><b>${fmtOpt(lat.gameReportedLossPct, '%')}</b><span>游戏报告丢包</span></div>
        <div class="cs2-kpi"><b>${fmtOpt(lat.gameReportedJitterMs, ' ms')}</b><span>游戏报告抖动</span></div>
        <div class="cs2-kpi"><b>${lat.tickMissCount ?? '不可用'}</b><span>Tick 遗漏</span></div>
        <div class="cs2-kpi"><b>${lat.commandDropCount ?? '不可用'}</b><span>操作指令遗漏</span></div>
        <div class="cs2-kpi"><b>${lat.udpPpsIn != null ? `${lat.udpPpsIn} / ${lat.udpPpsOut}` : '不可用'}</b><span>UDP 收 / 发 PPS</span></div>
        <div class="cs2-kpi"><b>${fmtOpt(lat.udpIatJitterMs, ' ms')}</b><span>UDP 到达间隔抖动</span></div>
        <div class="cs2-kpi"><b>${lat.udpIatAnomalyCount ?? '不可用'}</b><span>UDP 到达间隔异常次数</span></div>
        <div class="cs2-kpi"><b>${probeLossHtml}</b><span>主动探测丢包（≠游戏丢包）</span></div>
      </div>`);

    const copyCon = $('#gCopyCon', root);
    if (copyCon) copyCon.onclick = () => copyText('-condebug');

    const cands = s.candidates || [];
    $('#candCount', root).textContent = `${cands.length} 个候选`;
    setHtml($('#cs2Cands', root), cands.length
      ? `<table><thead><tr><th class="l">IP:端口</th><th class="l">类型</th><th>置信度</th><th>PPS (收/发)</th><th>UDP IAT 抖动/最大</th><th class="l">运营商/ASN</th><th class="l">识别依据</th></tr></thead><tbody>${cands.map(c => `
        <tr><td class="l mono">${esc(c.ip)}:${c.port}</td><td class="l">${c.isSdr ? '<span class="cs2-tag-sdr">SDR 中继</span>' : esc(EP_TYPE_ZH[EP_TYPES[c.type] ?? c.type] || "待确认")}</td>
        <td>${c.confidence}%</td><td>${c.ppsIn}/${c.ppsOut}</td><td>${fmtOpt(c.udpIatJitterMs)} / ${fmtOpt(c.udpIatMaxGapMs)} ms</td>
        <td class="l mute">${esc([c.asn, c.isp, c.region].filter(Boolean).map(x=>x==='Private network'?'专用网络':x).join(' · ') || '未知')}</td>
        <td class="l mute" style="white-space:normal;max-width:320px;font-size:12px">${esc((c.evidence || []).join('；'))}</td></tr>`).join('')}</tbody></table>`
      : '<div class="empty" style="padding:22px">当前无活跃候选端点（需要管理员权限开启 ETW 且 cs2.exe 产生公网 UDP 流量）。</div>');

    const rt = s.latestRoute;
    setHtml($('#cs2Route', root), rt?.hops?.length
      ? `<table><thead><tr><th>跳数</th><th class="l">IP 地址</th><th class="l">归属/运营商/ASN</th><th>均值 ms</th><th>最新 ms</th><th>探测丢包</th><th class="l">状态</th></tr></thead><tbody>${rt.hops.map(h => `
        <tr class="${h.ip ? '' : 'noresp'}"><td>${h.hop}</td><td class="l mono">${esc(h.ip || '无回应 (*)')}</td>
        <td class="l mute">${esc([h.asn, h.isp, h.region].filter(Boolean).map(x=>x==='Private network'?'专用网络':x).join(' · ') || '—')}</td>
        <td>${fmtMs(h.avgMs)}</td><td>${fmtMs(h.lastMs)}</td><td>${h.status === 'no_response' ? '—' : fmtPct(h.lossPct)}</td><td class="l">${esc(PROBE_ZH[h.status] || h.status)}</td></tr>`).join('')}</tbody></table>`
      : '<div class="empty" style="padding:22px">暂无逐跳路由数据（锁定 CS2 对局服务器后自动追踪）。</div>');
  }

  const onMark = () => load();
  document.addEventListener('tm-cs2-mark', onMark);
  load();
  timer = setInterval(() => { if (!document.hidden) load(); }, 2000);
  return { destroy() { dead = true; clearInterval(timer); observer.disconnect(); cancelAnimationFrame(frame); document.removeEventListener('tm-cs2-mark', onMark); } };
}
