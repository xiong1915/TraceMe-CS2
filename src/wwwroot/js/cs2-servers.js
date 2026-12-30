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

  async function load() {
    const q = new URLSearchParams();
    if (mode === 'direct') q.set('sdr', 'false');
    if (mode === 'sdr') q.set('sdr', 'true');
    if ($('#chkHigh', root).checked) q.set('highAnomaly', 'true');
    const sub = $('#sSubnet', root).value.trim(), isp = $('#sIsp', root).value.trim(), asn = $('#sAsn', root).value.trim();
    if (sub) q.set('subnet', sub); if (isp) q.set('isp', isp); if (asn) q.set('asn', asn);
    try {
      const r = await get('/cs2/servers' + (q.toString() ? '?' + q.toString() : ''));
      servers = r.servers || [];
      formula = r.formula || '';
      if (!dead) render();
    } catch (e) { if (!dead) $('#srvTbl', root).innerHTML = `<div class="empty bad">${esc(e.message)}</div>`; }
  }

  function render() {
    $('#formulaBox', root).innerHTML = `<b>公开评分公式：</b>${esc(formula)}`;
    const host = $('#srvTbl', root);
    if (!servers.length) {
      host.innerHTML = '<div class="empty"><h2>暂无服务器聚合统计</h2>完成 CS2 对局记录后，会自动在此生成线路质量排行。</div>';
      return;
    }
    host.innerHTML = `<div style="overflow-x:auto"><table><thead><tr>
      <th class="l">IP:端口 / 网段</th>
      <th class="l">类型</th>
      <th class="l">运营商 / ASN</th>
      <th>对局数</th>
      <th>累计时长</th>
      <th>均值 / P95 / P99</th>
      <th>探测丢包</th>
      <th>游戏丢包</th>
      <th>抖动</th>
      <th>异常/小时</th>
      <th>掉线</th>
      <th class="l">评分 / 评级</th>
      <th class="l">最近对局</th>
    </tr></thead><tbody>${servers.map(s => `
      <tr>
        <td class="l mono"><b>${esc(s.ip)}:${s.port}</b><div class="mute" style="font-size:11.5px">${esc(s.subnet24)}</div></td>
        <td class="l">${s.isSdr ? '<span class="cs2-tag-sdr">SDR 中继</span>' : '<span class="cs2-tag-direct">直连</span>'}</td>
        <td class="l mute" style="font-size:12px">${esc(s.isp || '未知')}<div>${esc(s.asn || '—')}</div></td>
        <td>${s.matchCount}${s.smallSample ? ' <span class="badge warn" title="样本数少于 3 场，仅供参考">小样本</span>' : ''}</td>
        <td>${fmtDuration(s.totalDurationMs)}</td>
        <td class="nowrap">${fmtOpt(s.avgRttMs)} / ${fmtOpt(s.p95RttMs)} / ${fmtOpt(s.p99RttMs)}</td>
        <td>${fmtOpt(s.avgProbeLossPct, '%')}</td>
        <td>${fmtOpt(s.avgGameLossPct, '%')}</td>
        <td>${fmtOpt(s.avgJitterMs, ' ms')}</td>
        <td>${s.anomalyPerHour}</td>
        <td>${s.totalDisconnects}</td>
        <td class="l"><b>${s.score > 0 ? s.score.toFixed(1) : '—'}</b> <span class="badge ${s.grade === '优' || s.grade === '良' ? 'good' : s.grade === '中' ? 'warn' : s.grade === '差' ? 'bad' : 'plain'}">${esc(s.grade)}</span></td>
        <td class="l mute nowrap">${fmtTime(s.lastMatchAt, true)}</td>
      </tr>`).join('')}</tbody></table></div>`;
  }

  $('#sdrSeg', root).onclick = e => {
    const b = e.target.closest('button'); if (!b) return;
    mode = b.dataset.m;
    root.querySelectorAll('#sdrSeg button').forEach(x => x.classList.toggle('on', x === b));
    load();
  };
  $('#chkHigh', root).onchange = load;
  $('#sQuery', root).onclick = load;
  load();
  return { destroy() { dead = true; } };
}
