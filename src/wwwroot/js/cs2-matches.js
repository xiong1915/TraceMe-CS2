import { get, post, del } from './api.js';
import { $, $$, esc, fmtTime, fmtDuration, toast, openDialog } from './util.js';

const fmtOpt = (v, s = '', d = 1) => v == null ? '不可用' : Number(v).toFixed(d) + s;
const RESULT_ZH = { win: '胜', loss: '负', tie: '平', left: '退出/中断', unknown: '未知' };
const STATUS_ZH = { active: '进行中', ended: '已结束', recovered: '异常中断恢复', uncertain: '边界待确认' };

export function mount(root) {
  let dead = false, list = [], selected = new Set();

  root.innerHTML = `
    <div class="row pagehead" style="margin-bottom:10px">
      <div class="grow"><h2>历史对局</h2><div class="mute">每场对局独立持久化归档，支持多条件筛选、单场详情、多场横向对比与 4 种格式报告导出。</div></div>
      <button id="btnCompare" disabled>横向对比 (0)</button>
      <button id="btnRefresh">刷新</button>
    </div>
    <div class="panel" style="margin-bottom:12px"><div class="bd row">
      <input id="fMap" placeholder="地图 (如 mirage)" style="width:140px">
      <input id="fIp" placeholder="服务器 IP" style="width:140px">
      <input id="fIsp" placeholder="运营商 (如 联通)" style="width:130px">
      <input id="fAsn" placeholder="ASN (如 AS4837)" style="width:120px">
      <select id="fSev"><option value="">全部异常程度</option><option value="ok">正常</option><option value="warn">波动</option><option value="bad">严重</option></select>
      <input id="fFrom" type="date" title="开始日期">
      <input id="fTo" type="date" title="结束日期">
      <input id="fQ" placeholder="关键字搜索…" style="width:140px">
      <button class="primary sm" id="btnFilter">筛选</button>
      <button class="sm" id="btnReset">重置</button>
    </div></div>
    <div id="cmpBox"></div>
    <div class="panel flush"><div id="matchTable"></div></div>`;

  function buildQuery() {
    const q = new URLSearchParams();
    const map = $('#fMap', root).value.trim(), ip = $('#fIp', root).value.trim(), isp = $('#fIsp', root).value.trim();
    const asn = $('#fAsn', root).value.trim(), sev = $('#fSev', root).value, kw = $('#fQ', root).value.trim();
    const df = $('#fFrom', root).value, dt = $('#fTo', root).value;
    if (map) q.set('map', map); if (ip) q.set('ip', ip); if (isp) q.set('isp', isp);
    if (asn) q.set('asn', asn); if (sev) q.set('severity', sev); if (kw) q.set('q', kw);
    if (df) q.set('from', String(new Date(df + 'T00:00:00').getTime()));
    if (dt) q.set('to', String(new Date(dt + 'T23:59:59').getTime()));
    return q.toString();
  }

  async function load() {
    try {
      const qs = buildQuery();
      list = await get('/cs2/matches' + (qs ? '?' + qs : ''));
      if (!dead) render();
    } catch (e) { if (!dead) $('#matchTable', root).innerHTML = `<div class="empty bad">${esc(e.message)}</div>`; }
  }

  function updateCompareBtn() {
    const b = $('#btnCompare', root);
    b.disabled = selected.size < 2;
    b.textContent = `横向对比 (${selected.size})`;
  }

  function render() {
    updateCompareBtn();
    const host = $('#matchTable', root);
    if (!list.length) {
      host.innerHTML = '<div class="empty"><h2>暂无匹配的历史对局</h2>启动 CS2 完成对局后会自动归档在此处。</div>';
      return;
    }
    host.innerHTML = `<div style="overflow-x:auto"><table><thead><tr>
      <th class="l"><input type="checkbox" id="chkAll" title="全选"></th>
      <th class="l">开始时间</th><th class="l">地图 / 比分</th><th class="l">服务器 / 类型</th><th class="l">运营商 / ASN</th>
      <th>时长</th><th>均值/P95/P99</th><th>探测丢包</th><th>游戏丢包</th><th>异常</th><th class="l">评级</th><th class="l">操作</th>
    </tr></thead><tbody>${list.map(m => {
      const sevCls = m.severity === 'bad' ? 'bad' : m.severity === 'warn' ? 'warn' : 'good';
      const pLoss = m.probeStatus === 'icmp_restricted' ? '<span class="warn">ICMP受限</span>' : fmtOpt(m.avgProbeLossPct, '%');
      return `<tr data-id="${esc(m.id)}">
        <td class="l"><input type="checkbox" data-sel="${esc(m.id)}" ${selected.has(m.id) ? 'checked' : ''}></td>
        <td class="l nowrap">${fmtTime(m.started, true)}<div class="mute" style="font-size:11px">${esc(STATUS_ZH[m.status] || m.status)}${m.boundaryUncertain ? ' · 边界待确认' : ''}</div></td>
        <td class="l"><b>${esc(m.map || '不可用')}</b><div class="mute" style="font-size:11.5px">${m.scoreCt != null ? `${m.scoreCt}:${m.scoreT} (${RESULT_ZH[m.result] || m.result})` : '比分不可用'}</div></td>
        <td class="l mono">${esc(m.serverIp || '未知')}${m.serverPort ? ':' + m.serverPort : ''}<div>${m.isSdr ? '<span class="cs2-tag-sdr">SDR 中继</span>' : '<span class="cs2-tag-direct">直连</span>'}</div></td>
        <td class="l mute" style="font-size:12px">${esc(m.isp || '未知')}<div>${esc(m.asn || '—')}</div></td>
        <td>${fmtDuration(m.ended ? m.ended - m.started : Date.now() - m.started)}</td>
        <td class="nowrap">${fmtOpt(m.avgRttMs)} / ${fmtOpt(m.p95RttMs)} / ${fmtOpt(m.p99RttMs)}</td>
        <td>${pLoss}</td><td>${fmtOpt(m.avgGameLossPct, '%')}</td>
        <td><span class="chip ${sevCls}">${m.anomalyCount}</span></td>
        <td class="l"><span class="badge ${sevCls}">${esc(m.qualityGrade)}</span></td>
        <td class="l nowrap">
          <button class="sm" data-act="detail">详情</button>
          <a href="/api/cs2/matches/${encodeURIComponent(m.id)}/report?format=html" target="_blank" rel="noopener"><button class="sm">HTML</button></a>
          <a href="/api/cs2/matches/${encodeURIComponent(m.id)}/report?format=pdf"><button class="sm">PDF</button></a>
          <a href="/api/cs2/matches/${encodeURIComponent(m.id)}/report?format=csv"><button class="sm">CSV</button></a>
          <a href="/api/cs2/matches/${encodeURIComponent(m.id)}/report?format=json"><button class="sm">JSON</button></a>
          <a href="/api/cs2/matches/${encodeURIComponent(m.id)}/evidence.zip"><button class="sm">证据ZIP</button></a>
          <button class="sm danger" data-act="del">删除</button>
        </td>
      </tr>`;
    }).join('')}</tbody></table></div>`;
    $('#chkAll', host)?.addEventListener('change', e => {
      selected = e.target.checked ? new Set(list.map(x => x.id)) : new Set();
      render();
    });
  }

  async function showDetail(id) {
    try {
      const d = await get('/cs2/matches/' + encodeURIComponent(id));
      const m = d.match;
      const html = `<div class="hd"><h2>对局详情 — ${esc(m.map || '未知地图')} (${esc(m.id)})</h2></div>
        <div class="bd" style="max-width:680px">
          <div class="cs2-kpis">
            <div class="cs2-kpi"><b>${esc(m.qualityGrade)}</b><span>${m.qualityScore != null ? m.qualityScore + ' 分' : '样本不足'}</span></div>
            <div class="cs2-kpi"><b>${fmtOpt(m.avgRttMs, ' ms')}</b><span>P95 ${fmtOpt(m.p95RttMs)} / P99 ${fmtOpt(m.p99RttMs)}</span></div>
            <div class="cs2-kpi"><b>${m.probeStatus === 'icmp_restricted' ? 'ICMP受限' : fmtOpt(m.avgProbeLossPct, '%')}</b><span>主动探测丢包</span></div>
            <div class="cs2-kpi"><b>${fmtOpt(m.avgGameLossPct, '%')}</b><span>游戏报告丢包</span></div>
          </div>
          <fieldset><legend>服务器与定位</legend>
            <div><b>${esc(m.serverIp || '未知')}:${m.serverPort || 0}</b> ${m.isSdr ? '<span class="cs2-tag-sdr">SDR 中继</span>' : '<span class="cs2-tag-direct">直连</span>'} · ${esc(m.isp || '未知')} (${esc(m.asn || '—')})</div>
            <div class="mute" style="margin-top:4px">${esc(m.diagnosis?.location || '无法确定')} — ${esc(m.diagnosis?.summary || '暂无综合诊断')}</div>
          </fieldset>
          <fieldset><legend>状态与换服时间线 (${(m.transitions || []).length})</legend>
            <div class="cs2-pre">${esc((m.transitions || []).map(t => `${fmtTime(t.t, true)}  ${t.from} → ${t.to}  ${t.reason}`).join('\n') || '无记录')}</div>
          </fieldset>
          <fieldset><legend>路由快照 (${(d.routes || []).length}) &amp; 异常 (${(d.anomalies || []).length})</legend>
            <div class="mute">本场共保存 ${d.samples.length} 帧采样、${(d.routes || []).length} 次路由快照、${(d.anomalies || []).length} 条异常/打点证据。</div>
            ${(d.anomalies || []).length ? `<ul style="margin:6px 0;padding-left:18px">${d.anomalies.map(a => `<li>${fmtTime(a.started, true)} <b>${esc(a.type)}</b> — ${esc(a.summary)}</li>`).join('')}</ul>` : ''}
          </fieldset>
        </div>
        <div class="ft">
          <a href="/api/cs2/matches/${encodeURIComponent(m.id)}/report?format=html" target="_blank"><button type="button" class="primary">打开完整中文 HTML 报告</button></a>
          <a href="/api/cs2/matches/${encodeURIComponent(m.id)}/report?format=pdf"><button type="button">下载 PDF</button></a>
          <a href="/api/cs2/matches/${encodeURIComponent(m.id)}/evidence.zip"><button type="button">打包证据 ZIP</button></a>
          <button value="cancel">关闭</button>
        </div>`;
      openDialog(html);
    } catch (e) { toast('读取详情失败：' + e.message, 'warn'); }
  }

  async function doCompare() {
    try {
      const r = await post('/cs2/matches/compare', { ids: [...selected] });
      const ms = r.matches || [];
      if (ms.length < 2) return;
      let routeDiffHtml = '';
      if (ms.length === 2) {
        const rd = await post('/cs2/routes/compare', { matchIdA: ms[0].id, matchIdB: ms[1].id });
        routeDiffHtml = `<div class="mute" style="margin-top:8px"><b>跨场路由对比：</b>${esc(rd.summary)}</div>`;
      }
      $('#cmpBox', root).innerHTML = `<div class="panel" style="margin-bottom:12px"><div class="hd"><h3>多场横向对比 (${ms.length} 场)</h3><span class="spacer"></span><button class="sm" id="clrCmp">关闭对比</button></div>
        <div class="bd" style="overflow-x:auto"><table><thead><tr><th class="l">指标</th>${ms.map(m => `<th class="l">${fmtTime(m.started)}<br><span class="mute">${esc(m.map || m.id)}</span></th>`).join('')}</tr></thead><tbody>
          <tr><td class="l">服务器</td>${ms.map(m => `<td class="l mono">${esc(m.serverIp || '未知')} ${m.isSdr ? '(SDR)' : '(直连)'}</td>`).join('')}</tr>
          <tr><td class="l">运营商 / ASN</td>${ms.map(m => `<td class="l">${esc(m.isp || '未知')} / ${esc(m.asn || '—')}</td>`).join('')}</tr>
          <tr><td class="l">平均延迟 (ms)</td>${ms.map(m => `<td class="l">${fmtOpt(m.avgRttMs)}</td>`).join('')}</tr>
          <tr><td class="l">P95 / P99 (ms)</td>${ms.map(m => `<td class="l">${fmtOpt(m.p95RttMs)} / ${fmtOpt(m.p99RttMs)}</td>`).join('')}</tr>
          <tr><td class="l">主动探测丢包</td>${ms.map(m => `<td class="l">${m.probeStatus === 'icmp_restricted' ? 'ICMP受限' : fmtOpt(m.avgProbeLossPct, '%')}</td>`).join('')}</tr>
          <tr><td class="l">游戏报告丢包</td>${ms.map(m => `<td class="l">${fmtOpt(m.avgGameLossPct, '%')}</td>`).join('')}</tr>
          <tr><td class="l">异常次数 / 评级</td>${ms.map(m => `<td class="l">${m.anomalyCount} 次 · <b>${esc(m.qualityGrade)}</b></td>`).join('')}</tr>
        </tbody></table>${routeDiffHtml}</div></div>`;
      $('#clrCmp', root).onclick = () => { $('#cmpBox', root).innerHTML = ''; };
    } catch (e) { toast('对比失败：' + e.message, 'warn'); }
  }

  root.addEventListener('click', async e => {
    const chk = e.target.closest('[data-sel]');
    if (chk) { chk.checked ? selected.add(chk.dataset.sel) : selected.delete(chk.dataset.sel); updateCompareBtn(); return; }
    const act = e.target.closest('[data-act]'); if (!act) return;
    const id = act.closest('tr').dataset.id;
    if (act.dataset.act === 'detail') showDetail(id);
    else if (act.dataset.act === 'del') {
      if (!confirm('确认删除该对局及其关联的采样、路由与异常证据？')) return;
      await del('/cs2/matches/' + encodeURIComponent(id));
      selected.delete(id); toast('已删除对局'); load();
    }
  });

  $('#btnFilter', root).onclick = load;
  $('#btnRefresh', root).onclick = load;
  $('#btnReset', root).onclick = () => { ['#fMap','#fIp','#fIsp','#fAsn','#fSev','#fFrom','#fTo','#fQ'].forEach(s => $(s, root).value = ''); load(); };
  $('#btnCompare', root).onclick = doCompare;
  load();
  return { destroy() { dead = true; } };
}
