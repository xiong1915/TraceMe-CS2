import { get, del } from './api.js';
import { $, esc, fmtTime, toast, openDialog, openMatchReport } from './util.js';

const fmtOpt = (v, s = '', d = 1) => v == null ? '不可用' : Number(v).toFixed(d) + s;

export function mount(root) {
  let dead = false, items = [], filterMode = 'all';

  root.innerHTML = `
    <div class="page-head">
      <div class="grow">
        <h1 class="page-title">异常证据<button type="button" class="tm-info" data-tip="自动异常和手动打点均记录前后网络快照。" aria-label="自动异常和手动打点均记录前后网络快照。">i</button></h1>
      </div>
      <button type="button" class="pill" id="eRefresh">刷新</button>
    </div>

    <div class="apple-toolbar">
      <div class="seg" id="evSeg">
        <button type="button" data-f="all" class="on">全部</button>
        <button type="button" data-f="critical">严重</button>
        <button type="button" data-f="warn">警告</button>
        <button type="button" data-f="manual">仅手动打点</button>
      </div>
      <input id="eType" placeholder="异常类型 (如 延迟突增)" style="width:170px;border-radius:999px">
      <input id="eIp" placeholder="服务器 IP" style="width:140px;border-radius:999px">
      <input id="eMatch" placeholder="对局 ID" style="width:130px;border-radius:999px">
      <button type="button" class="primary sm pill" id="eQuery">检索</button>
      <button class="sm" id="eClear">查看全部异常</button>
    </div>

    <div class="panel flush"><div id="evTbl"></div></div>`;

  let sequence = 0;
  async function load() {
    const token = ++sequence;
    const q = new URLSearchParams();
    if (filterMode === 'critical' || filterMode === 'warn') q.set('severity', filterMode);
    if (filterMode === 'manual') q.set('manual', 'true');
    const ty = $('#eType', root).value.trim(), ip = $('#eIp', root).value.trim(), mid = $('#eMatch', root).value.trim();
    if (ty) q.set('type', ty); if (ip) q.set('ip', ip); if (mid) q.set('matchId', mid);
    try {
      const rows = await get('/cs2/anomalies' + (q.toString() ? '?' + q.toString() : ''));
      if (!dead && token === sequence) { items = rows; render(); }
    } catch (e) { if (!dead && token === sequence) $('#evTbl', root).innerHTML = `<div class="empty bad">${esc(e.message)}</div>`; }
  }

  function render() {
    const host = $('#evTbl', root);
    if (!items.length) {
      host.innerHTML = '<div class="empty"><h2>暂无异常或打点证据</h2></div>';
      return;
    }
    host.innerHTML = items.map(a => `
      <article class="tm-entry" data-id="${esc(a.id)}">
        <div class="tm-body">
          <b>${esc(a.type)}</b>
          <span class="badge ${a.severity === 'critical' ? 'bad' : a.severity === 'warn' ? 'warn' : 'plain'}">${({critical:'严重',bad:'异常',warn:'警告',info:'提示',ok:'正常'})[a.severity] || '未分级'}</span>
          ${a.isManual ? '手动标记 · ' : ''}${fmtTime(a.started,true)} · ${fmtOpt(a.durationMs/1000,' 秒')}
          <div>${esc(a.summary)}</div>
          <div class="mute">${esc(a.serverIp || '地址未知')} ${a.isSdr?'SDR 中继':''} · ${esc(a.diagnosis?.location || '暂未定位')}</div>
        </div>
        <div class="tm-actions">
          <button class="primary sm" data-act="view">查看前后对比</button>
          ${a.matchId ? `<button class="sm" data-act="report" data-match="${esc(a.matchId)}">对局报告</button>` : ''}
          <details><summary>更多</summary>
            <a href="/api/cs2/anomalies/${encodeURIComponent(a.id)}/evidence.zip">导出 ZIP</a>
            <button class="sm danger" data-act="del">删除</button>
          </details>
        </div>
      </article>`).join('');
  }

  async function viewEvidence(id) {
    try {
      const a = await get('/cs2/anomalies/' + encodeURIComponent(id));
      const row = (lbl, b, d, af, suf = '') => `<tr><td class="l">${lbl}</td><td>${fmtOpt(b, suf)}</td><td><b>${fmtOpt(d, suf)}</b></td><td>${fmtOpt(af, suf)}</td></tr>`;
      const html = `<div class="hd"><h2>异常取证详情 — ${esc(a.type)}</h2><span class="spacer"></span><span class="badge plain mono">${esc(a.id)}</span></div>
        <div class="bd">
          <div style="font-size:14px"><b>摘要：</b>${esc(a.summary)}${a.userNote ? `（备注：${esc(a.userNote)}）` : ''}</div>
          <details class="tm-variables"><summary>采集详情</summary>来源：${esc(({'manual+ringbuffer':'手动标记与滚动缓存','lifecycle+ringbuffer':'对局状态与滚动缓存','console.log+ringbuffer':'游戏日志与滚动缓存','etw+probe':'网络事件与主动探测'})[a.dataSource] || a.dataSource)} · 采样上下文 ${(a.contextSamples || []).length} 帧 · 日志 ${(a.rawLogLines || []).length} 行${a.pcapFile ? ` · PCAPNG：${esc(a.pcapFile)}` : ''}</details>
          <fieldset><legend>异常前 / 期间 / 恢复后对比</legend>
            <table><thead><tr><th class="l">指标</th><th>异常前</th><th>异常期间</th><th>恢复后</th></tr></thead><tbody>
              ${row('主动探测平均延迟', a.before?.avgRttMs, a.during?.avgRttMs, a.after?.avgRttMs, ' ms')}
              ${row('主动探测丢包率', a.before?.avgProbeLossPct, a.during?.avgProbeLossPct, a.after?.avgProbeLossPct, '%')}
              ${row('游戏报告丢包率', a.before?.avgGameLossPct, a.during?.avgGameLossPct, a.after?.avgGameLossPct, '%')}
              ${row('UDP 到达间隔抖动', a.before?.avgUdpIatJitterMs, a.during?.avgUdpIatJitterMs, a.after?.avgUdpIatJitterMs, ' ms')}
              ${row('UDP 最大到达间隔', a.before?.maxUdpIatGapMs, a.during?.maxUdpIatGapMs, a.after?.maxUdpIatGapMs, ' ms')}
              ${row('本地网关延迟', a.before?.avgGatewayRttMs, a.during?.avgGatewayRttMs, a.after?.avgGatewayRttMs, ' ms')}
              ${row('参考节点延迟', a.before?.avgReferenceRttMs, a.during?.avgReferenceRttMs, a.after?.avgReferenceRttMs, ' ms')}
            </tbody></table>
          </fieldset>
          ${a.diagnosis ? `<fieldset><legend>定位依据（可信度：${esc(a.diagnosis.confidenceLevel)} ${a.diagnosis.confidenceScore}/100）</legend>
            <div><b>${esc(a.diagnosis.location)}</b> — ${esc(a.diagnosis.summary)}</div>
            <div class="mute" style="margin-top:4px;font-size:12.5px">${esc((a.diagnosis.reasoning || []).join('；'))}</div>
            ${a.diagnosis.unruledOut?.length ? `<div class="warn" style="margin-top:4px;font-size:12.5px">未排除项：${esc(a.diagnosis.unruledOut.join('；'))}</div>` : ''}
          </fieldset>` : ''}
          <fieldset><legend>关联原始日志片段</legend>
            <pre class="cs2-pre">${esc((a.rawLogLines || []).join('\n') || '无关联日志（未启用 -condebug 或暂无输出）')}</pre>
          </fieldset>
        </div>
        <div class="ft">
          <a href="/api/cs2/anomalies/${encodeURIComponent(a.id)}/evidence.zip"><button type="button" class="primary pill">打包导出 ZIP</button></a>
          <button value="cancel" class="pill">关闭</button>
        </div>`;
      openDialog(html);
    } catch (e) { toast('读取证据失败：' + e.message, 'warn'); }
  }

  root.addEventListener('click', async e => {
    const act = e.target.closest('[data-act]'); if (!act) return;
    const id = act.closest('[data-id]').dataset.id;
    if (act.dataset.act === 'view') viewEvidence(id);
    else if (act.dataset.act === 'report') openMatchReport(act.dataset.match);
    else if (act.dataset.act === 'del') {
      if (!confirm('确认删除该条异常证据？')) return;
      await del('/cs2/anomalies/' + encodeURIComponent(id));
      toast('已删除');
      load();
    }
  });
  $('#evSeg', root).onclick = e => {
    const b = e.target.closest('button'); if (!b) return;
    filterMode = b.dataset.f;
    root.querySelectorAll('#evSeg button').forEach(x => x.classList.toggle('on', x === b));
    load();
  };
  $('#eMatch', root).value = new URLSearchParams(location.hash.split('?')[1]).get('matchId') || '';
  $('#eClear', root).onclick = () => {
    history.replaceState(null, '', '#/cs2/evidence');
    root.querySelectorAll('.apple-toolbar input').forEach(i => i.value = '');
    $('#evSeg button', root).click();
  };
  root.onkeydown = e => { if (e.key === 'Enter' && e.target.matches('input')) load(); };
  $('#eQuery', root).onclick = load;
  $('#eRefresh', root).onclick = load;
  load();
  return { destroy() { dead = true; } };
}
