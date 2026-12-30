import { get, post, del } from './api.js';
import { $, esc, fmtTime, fmtDuration, toast, openDialog } from './util.js';

const fmtOpt = (v, s = '', d = 1) => v == null ? '不可用' : Number(v).toFixed(d) + s;
const RESULT_ZH = { win: '胜', loss: '负', tie: '平', left: '退出/中断', unknown: '未知' };
const STATUS_ZH = { active: '进行中', ended: '已结束', recovered: '异常中断恢复', uncertain: '边界待确认' };

export function mount(root) {
  let dead = false, list = [], selected = new Set(), sev = '';

  root.innerHTML = `
    <div class="page-head">
      <div class="grow">
        <h1 class="page-title">历史对局</h1>
        <div class="page-sub">每场对局自动独立归档，勾选 2 场以上可横向对比，点击「导出 ▾」生成中文报告。</div>
      </div>
      <button type="button" class="pill" id="btnCompare" disabled>横向对比 (0)</button>
      <button type="button" class="pill" id="btnRefresh">刷新</button>
    </div>

    <div class="apple-toolbar">
      <div class="search-box">
        <svg viewBox="0 0 20 20" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round"><circle cx="9" cy="9" r="5.5"/><path d="M13.5 13.5L17 17"/></svg>
        <input id="fQ" placeholder="搜索地图、IP 或关键词…">
      </div>
      <div class="seg" id="sevSeg">
        <button type="button" data-s="" class="on">全部</button>
        <button type="button" data-s="ok">正常</button>
        <button type="button" data-s="warn">波动</button>
        <button type="button" data-s="bad">严重</button>
      </div>
      <button type="button" class="sm pill" id="btnToggleAdv">更多筛选 ▾</button>
    </div>

    <div class="panel" id="advBox" hidden style="margin-bottom:14px">
      <div class="bd row">
        <input id="fMap" placeholder="地图 (如 mirage)" style="width:140px">
        <input id="fIp" placeholder="服务器 IP" style="width:140px">
        <input id="fIsp" placeholder="运营商 (如 联通)" style="width:130px">
        <input id="fAsn" placeholder="ASN (如 AS4837)" style="width:120px">
        <input id="fFrom" type="date" title="开始日期">
        <input id="fTo" type="date" title="结束日期">
        <span class="spacer"></span>
        <button type="button" class="sm" id="btnReset">清空条件</button>
        <button type="button" class="primary sm pill" id="btnFilter">应用筛选</button>
      </div>
    </div>

    <div id="cmpBox"></div>
    <div class="panel flush"><div id="matchTable"></div></div>`;

  function buildQuery() {
    const q = new URLSearchParams();
    const map = $('#fMap', root).value.trim(), ip = $('#fIp', root).value.trim(), isp = $('#fIsp', root).value.trim();
    const asn = $('#fAsn', root).value.trim(), kw = $('#fQ', root).value.trim();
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
      host.innerHTML = '<div class="empty"><h2>暂无匹配的历史对局</h2>打开 CS2 完成一场对局后，这里会自动生成档案与报告。</div>';
      return;
    }
    host.innerHTML = `<div style="overflow-x:auto"><table><thead><tr>
      <th class="l" style="width:36px"><input type="checkbox" id="chkAll" title="全选"></th>
      <th class="l">时间</th>
      <th class="l">地图 / 比分</th>
      <th class="l">服务器 / 类型</th>
      <th class="l">运营商 / ASN</th>
      <th>时长</th>
      <th>均值 / P95 / P99</th>
      <th>探测丢包</th>
      <th>游戏丢包</th>
      <th>异常</th>
      <th class="l">评级</th>
      <th class="l">操作</th>
    </tr></thead><tbody>${list.map(m => {
      const sevCls = m.severity === 'bad' ? 'bad' : m.severity === 'warn' ? 'warn' : 'good';
      const pLoss = m.probeStatus === 'icmp_restricted' ? '<span class="warn">ICMP受限</span>' : fmtOpt(m.avgProbeLossPct, '%');
      return `<tr data-id="${esc(m.id)}">
        <td class="l"><input type="checkbox" data-sel="${esc(m.id)}" ${selected.has(m.id) ? 'checked' : ''}></td>
        <td class="l nowrap">${fmtTime(m.started, true)}<div class="mute" style="font-size:11.5px">${esc(STATUS_ZH[m.status] || m.status)}${m.boundaryUncertain ? ' · 边界待确认' : ''}</div></td>
        <td class="l"><b>${esc(m.map || '不可用')}</b><div class="mute" style="font-size:11.5px">${m.scoreCt != null ? `${m.scoreCt}:${m.scoreT} (${RESULT_ZH[m.result] || m.result})` : '比分不可用'}</div></td>
        <td class="l mono">${esc(m.serverIp || '未知')}${m.serverPort ? ':' + m.serverPort : ''}<div style="margin-top:2px">${m.isSdr ? '<span class="cs2-tag-sdr">SDR 中继</span>' : '<span class="cs2-tag-direct">直连</span>'}</div></td>
        <td class="l mute" style="font-size:12px">${esc(m.isp || '未知')}<div>${esc(m.asn || '—')}</div></td>
        <td>${fmtDuration(m.ended ? m.ended - m.started : Date.now() - m.started)}</td>
        <td class="nowrap">${fmtOpt(m.avgRttMs)} / ${fmtOpt(m.p95RttMs)} / ${fmtOpt(m.p99RttMs)}</td>
        <td>${pLoss}</td>
        <td>${fmtOpt(m.avgGameLossPct, '%')}</td>
        <td><span class="chip ${sevCls}">${m.anomalyCount}</span></td>
        <td class="l"><span class="badge ${sevCls}">${esc(m.qualityGrade)}</span></td>
        <td class="l nowrap">
          <div class="row" style="gap:6px;flex-wrap:nowrap">
            <button type="button" class="sm" data-act="detail">详情</button>
            <button type="button" class="sm" data-act="more">导出 ▾</button>
          </div>
        </td>
      </tr>`;
    }).join('')}</tbody></table></div>`;
    $('#chkAll', host)?.addEventListener('change', e => {
      selected = e.target.checked ? new Set(list.map(x => x.id)) : new Set();
      render();
    });
  }

  function showExportMenu(anchor, id) {
    const mEl = $('#menu');
    const enc = encodeURIComponent(id);
    mEl.innerHTML = `
      <button type="button" data-go="html">打开 HTML 报告（推荐）</button>
      <button type="button" data-go="pdf">下载 PDF 报告</button>
      <button type="button" data-go="csv">导出 CSV 数据</button>
      <button type="button" data-go="json">导出 JSON 报告</button>
      <button type="button" data-go="zip">打包完整证据 ZIP</button>
      <hr style="border:0;border-top:1px solid var(--line);margin:4px 0">
      <button type="button" class="danger" data-go="del">删除此对局</button>`;
    const r = anchor.getBoundingClientRect();
    mEl.hidden = false;
    const w = mEl.offsetWidth || 190, h = mEl.offsetHeight || 220;
    mEl.style.left = Math.max(8, Math.min(innerWidth - w - 8, r.right - w)) + 'px';
    mEl.style.top = Math.max(8, Math.min(innerHeight - h - 8, r.bottom + 6)) + 'px';
    mEl.onclick = async ev => {
      const b = ev.target.closest('button[data-go]');
      if (!b) return;
      mEl.hidden = true;
      const g = b.dataset.go;
      if (g === 'html') window.open(`/api/cs2/matches/${enc}/report?format=html`, '_blank', 'noopener');
      else if (g === 'pdf') location.href = `/api/cs2/matches/${enc}/report?format=pdf`;
      else if (g === 'csv') location.href = `/api/cs2/matches/${enc}/report?format=csv`;
      else if (g === 'json') location.href = `/api/cs2/matches/${enc}/report?format=json`;
      else if (g === 'zip') location.href = `/api/cs2/matches/${enc}/evidence.zip`;
      else if (g === 'del') {
        if (!confirm('确认删除该对局及其关联的采样、路由与异常证据？')) return;
        await del('/cs2/matches/' + enc);
        selected.delete(id);
        toast('已删除对局');
        load();
      }
    };
  }

  async function showDetail(id) {
    try {
      const d = await get('/cs2/matches/' + encodeURIComponent(id));
      const m = d.match;
      const html = `<div class="hd"><h2>对局详情 — ${esc(m.map || '未知地图')}</h2><span class="spacer"></span><span class="badge plain mono">${esc(m.id)}</span></div>
        <div class="bd">
          <div class="cs2-kpis">
            <div class="cs2-kpi"><b>${esc(m.qualityGrade)}</b><span>${m.qualityScore != null ? m.qualityScore + ' 分' : '样本不足'}</span></div>
            <div class="cs2-kpi"><b>${fmtOpt(m.avgRttMs, ' ms')}</b><span>P95 ${fmtOpt(m.p95RttMs)} / P99 ${fmtOpt(m.p99RttMs)}</span></div>
            <div class="cs2-kpi"><b>${m.probeStatus === 'icmp_restricted' ? 'ICMP受限' : fmtOpt(m.avgProbeLossPct, '%')}</b><span>主动探测丢包</span></div>
            <div class="cs2-kpi"><b>${fmtOpt(m.avgGameLossPct, '%')}</b><span>游戏报告丢包</span></div>
          </div>
          <fieldset><legend>服务器与定位</legend>
            <div><b>${esc(m.serverIp || '未知')}:${m.serverPort || 0}</b> ${m.isSdr ? '<span class="cs2-tag-sdr">SDR 中继</span>' : '<span class="cs2-tag-direct">直连</span>'} · ${esc(m.isp || '未知')} (${esc(m.asn || '—')})</div>
            <div class="mute" style="margin-top:5px;font-size:13px">${esc(m.diagnosis?.location || '无法确定')} — ${esc(m.diagnosis?.summary || '暂无综合诊断')}</div>
          </fieldset>
          <fieldset><legend>状态与换服时间线 (${(m.transitions || []).length})</legend>
            <div class="cs2-pre">${esc((m.transitions || []).map(t => `${fmtTime(t.t, true)}  ${t.from} → ${t.to}  ${t.reason}`).join('\n') || '无记录')}</div>
          </fieldset>
          <fieldset><legend>路由快照 (${(d.routes || []).length}) &amp; 异常 (${(d.anomalies || []).length})</legend>
            <div class="mute" style="font-size:13px">本场共保存 ${d.samples.length} 帧采样、${(d.routes || []).length} 次路由快照、${(d.anomalies || []).length} 条异常/打点证据。</div>
            ${(d.anomalies || []).length ? `<ul style="margin:6px 0 0;padding-left:18px;font-size:13px">${d.anomalies.map(a => `<li>${fmtTime(a.started, true)} <b>${esc(a.type)}</b> — ${esc(a.summary)}</li>`).join('')}</ul>` : ''}
          </fieldset>
        </div>
        <div class="ft">
          <a href="/api/cs2/matches/${encodeURIComponent(m.id)}/report?format=html" target="_blank" rel="noopener"><button type="button" class="primary pill">打开完整 HTML 报告</button></a>
          <a href="/api/cs2/matches/${encodeURIComponent(m.id)}/report?format=pdf"><button type="button" class="pill">下载 PDF</button></a>
          <a href="/api/cs2/matches/${encodeURIComponent(m.id)}/evidence.zip"><button type="button" class="pill">证据 ZIP</button></a>
          <button value="cancel" class="pill">关闭</button>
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
        routeDiffHtml = `<div class="apple-note" style="margin:12px 16px 14px"><b>跨场路由对比：</b>${esc(rd.summary)}</div>`;
      }
      $('#cmpBox', root).innerHTML = `<div class="panel flush" style="margin-bottom:14px"><div class="hd"><h3>多场横向对比 (${ms.length} 场)</h3><span class="spacer"></span><button type="button" class="sm pill" id="clrCmp">关闭对比</button></div>
        <div style="overflow-x:auto"><table><thead><tr><th class="l">指标</th>${ms.map(m => `<th class="l">${fmtTime(m.started)}<br><span class="mute">${esc(m.map || m.id)}</span></th>`).join('')}</tr></thead><tbody>
          <tr><td class="l">服务器</td>${ms.map(m => `<td class="l mono">${esc(m.serverIp || '未知')} ${m.isSdr ? '(SDR)' : '(直连)'}</td>`).join('')}</tr>
          <tr><td class="l">运营商 / ASN</td>${ms.map(m => `<td class="l">${esc(m.isp || '未知')} / ${esc(m.asn || '—')}</td>`).join('')}</tr>
          <tr><td class="l">平均延迟 (ms)</td>${ms.map(m => `<td class="l">${fmtOpt(m.avgRttMs)}</td>`).join('')}</tr>
          <tr><td class="l">P95 / P99 (ms)</td>${ms.map(m => `<td class="l">${fmtOpt(m.p95RttMs)} / ${fmtOpt(m.p99RttMs)}</td>`).join('')}</tr>
          <tr><td class="l">主动探测丢包</td>${ms.map(m => `<td class="l">${m.probeStatus === 'icmp_restricted' ? 'ICMP受限' : fmtOpt(m.avgProbeLossPct, '%')}</td>`).join('')}</tr>
          <tr><td class="l">游戏报告丢包</td>${ms.map(m => `<td class="l">${fmtOpt(m.avgGameLossPct, '%')}</td>`).join('')}</tr>
          <tr><td class="l">异常次数 / 评级</td>${ms.map(m => `<td class="l">${m.anomalyCount} 次 · <b>${esc(m.qualityGrade)}</b></td>`).join('')}</tr>
        </tbody></table></div>${routeDiffHtml}</div>`;
      $('#clrCmp', root).onclick = () => { $('#cmpBox', root).innerHTML = ''; };
    } catch (e) { toast('对比失败：' + e.message, 'warn'); }
  }

  root.addEventListener('click', e => {
    const chk = e.target.closest('[data-sel]');
    if (chk) { chk.checked ? selected.add(chk.dataset.sel) : selected.delete(chk.dataset.sel); updateCompareBtn(); return; }
    const act = e.target.closest('[data-act]'); if (!act) return;
    const id = act.closest('tr').dataset.id;
    if (act.dataset.act === 'detail') showDetail(id);
    else if (act.dataset.act === 'more') showExportMenu(act, id);
  });

  $('#sevSeg', root).onclick = e => {
    const b = e.target.closest('button'); if (!b) return;
    sev = b.dataset.s;
    root.querySelectorAll('#sevSeg button').forEach(x => x.classList.toggle('on', x === b));
    load();
  };
  $('#btnToggleAdv', root).onclick = () => {
    const box = $('#advBox', root);
    box.hidden = !box.hidden;
    $('#btnToggleAdv', root).textContent = box.hidden ? '更多筛选 ▾' : '收起筛选 ▴';
  };
  let searchTimer = null;
  $('#fQ', root).addEventListener('input', () => { clearTimeout(searchTimer); searchTimer = setTimeout(load, 260); });
  $('#btnFilter', root).onclick = load;
  $('#btnRefresh', root).onclick = load;
  $('#btnReset', root).onclick = () => {
    ['#fMap', '#fIp', '#fIsp', '#fAsn', '#fFrom', '#fTo', '#fQ'].forEach(s => $(s, root).value = '');
    sev = '';
    root.querySelectorAll('#sevSeg button').forEach(x => x.classList.toggle('on', x.dataset.s === ''));
    load();
  };
  $('#btnCompare', root).onclick = doCompare;

  load();
  return {
    destroy() {
      dead = true;
      clearTimeout(searchTimer);
      const mEl = $('#menu');
      if (mEl) { mEl.hidden = true; mEl.onclick = null; }
    }
  };
}
