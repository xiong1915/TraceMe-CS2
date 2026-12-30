import { get } from './api.js';
import { $, esc, fmtTime, fmtDuration } from './util.js';

const fmtOpt = (v, s = '', d = 1) => v == null ? '不可用' : Number(v).toFixed(d) + s;

export function mount(root) {
  let dead = false, servers = [], formula = '', mode = 'all';

  root.innerHTML = `
    <div class="page-head">
      <div class="grow">
        <h1 class="page-title">服务器质量</h1>
        <div class="page-sub">长期统计各服务器线路表现，直连游戏服与 Steam SDR 中继严格分类对比。</div>
      </div>
      <div class="seg" id="sdrSeg">
        <button type="button" data-m="all" class="on">全部</button>
        <button type="button" data-m="direct">仅直连服</button>
        <button type="button" data-m="sdr">仅 SDR 中继</button>
      </div>
    </div>

    <div class="apple-toolbar">
      <input id="sSubnet" placeholder="网段/IP 前缀 (如 162.254.)" style="width:190px;border-radius:999px">
      <input id="sIsp" placeholder="运营商 (如 联通)" style="width:140px;border-radius:999px">
      <input id="sAsn" placeholder="ASN (如 AS32590)" style="width:140px;border-radius:999px">
      <button type="button" class="primary sm pill" id="sQuery">筛选</button>
      <span class="spacer"></span>
      <label class="ios-switch"><input type="checkbox" id="chkHigh"><span class="track"></span><span>仅高频异常线路</span></label>
    </div>

    <div class="apple-note" style="margin-bottom:14px" id="formulaBox">评分公式加载中…</div>
    <div class="panel flush"><div id="srvTbl"></div></div>`;

  let sequence = 0;
  async function load() {
    const token = ++sequence;
    const q = new URLSearchParams();
    if (mode === 'direct') q.set('sdr', 'false');
    if (mode === 'sdr') q.set('sdr', 'true');
    if ($('#chkHigh', root).checked) q.set('highAnomaly', 'true');
    const sub = $('#sSubnet', root).value.trim(), isp = $('#sIsp', root).value.trim(), asn = $('#sAsn', root).value.trim();
    if (sub) q.set('subnet', sub); if (isp) q.set('isp', isp); if (asn) q.set('asn', asn);
    try {
      const r = await get('/cs2/servers' + (q.toString() ? '?' + q.toString() : ''));
      if (dead || token !== sequence) return;
      servers = r.servers || [];
      formula = r.formula || '';
      if (!dead) render();
    } catch (e) { if (!dead && token === sequence) $('#srvTbl', root).innerHTML = `<div class="empty bad">${esc(e.message)}</div>`; }
  }

  function render() {
    $('#formulaBox', root).innerHTML = `<details><summary>评分如何计算？</summary>${esc(formula)}</details>`;
    const host = $('#srvTbl', root);
    if (!servers.length) {
      host.innerHTML = '<div class="empty"><h2>暂无服务器聚合统计</h2>完成 CS2 对局记录后，会自动在此生成线路质量排行。</div>';
      return;
    }
    host.innerHTML = servers.map(s => `
      <article class="tm-entry">
        <div class="tm-body">
          <b>${esc(s.ip)}:${s.port}</b> · ${s.isSdr?'SDR 中继':'直连'} · ${esc(s.isp === 'Private network' ? '专用网络' : s.isp || '运营商未知')} ${esc(s.asn || '')}
          <div>平均延迟 ${fmtOpt(s.avgRttMs,' ms')}　探测丢包 ${fmtOpt(s.avgProbeLossPct,'%')}　游戏丢包 ${fmtOpt(s.avgGameLossPct,'%')}</div>
          <details class="mute"><summary>线路详情 · 最近对局 ${fmtTime(s.lastMatchAt,true)}</summary>
            网段 ${esc(s.subnet24)} · 总时长 ${fmtDuration(s.totalDurationMs)} · 延迟 P95 / P99 ${fmtOpt(s.p95RttMs)} / ${fmtOpt(s.p99RttMs)} ms
            · 抖动 ${fmtOpt(s.avgJitterMs,' ms')} · 每小时异常 ${s.anomalyPerHour} 次 · 掉线 ${s.totalDisconnects} 次
          </details>
        </div>
        <div class="tm-actions">
          <strong>${s.score > 0 ? s.score.toFixed(1)+' 分' : '—'} · ${esc(s.grade)}</strong>
          ${s.smallSample ? '<span class="badge warn">样本较少</span>' : ''}
          <a href="#/cs2/matches?ip=${encodeURIComponent(s.ip)}">按地址查看对局（本线路 ${s.matchCount} 场）›</a>
        </div>
      </article>`).join('');
  }

  $('#sdrSeg', root).onclick = e => {
    const b = e.target.closest('button'); if (!b) return;
    mode = b.dataset.m;
    root.querySelectorAll('#sdrSeg button').forEach(x => x.classList.toggle('on', x === b));
    load();
  };
  $('#chkHigh', root).onchange = load;
  root.onkeydown = e => { if (e.key === 'Enter' && e.target.matches('input')) load(); };
  $('#sQuery', root).onclick = load;
  load();
  return { destroy() { dead = true; } };
}
