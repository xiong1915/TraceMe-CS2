import { get, del } from './api.js';
import { $, esc, fmtTime, toast, openDialog } from './util.js';

const fmtOpt = (v, s = '', d = 1) => v == null ? '不可用' : Number(v).toFixed(d) + s;

export function mount(root) {
  let dead = false, items = [];

  root.innerHTML = `
    <div class="row pagehead" style="margin-bottom:10px">
      <div class="grow"><h2>异常证据库</h2><div class="mute">集中检索自动捕获的异常事件与手动 F8 打点，包含异常前/中/后对比上下文、网关/参考节点、路由与原始日志。</div></div>
      <button id="eRefresh">刷新</button>
    </div>
    <div class="panel" style="margin-bottom:12px"><div class="bd row">
      <select id="eSev"><option value="">全部严重度</option><option value="critical">严重</option><option value="warn">警告</option><option value="info">提示</option></select>
      <input id="eType" placeholder="异常类型 (如 延迟突增)" style="width:160px">
      <input id="eIp" placeholder="服务器 IP" style="width:140px">
      <input id="eMatch" placeholder="对局 ID" style="width:140px">
      <label class="ck"><input type="checkbox" id="eManual"> 仅看手动打点</label>
      <button class="primary sm" id="eQuery">检索</button>
    </div></div>
    <div class="panel flush"><div id="evTbl"></div></div>`;

  async function load() {
    const q = new URLSearchParams();
    const sev = $('#eSev', root).value, ty = $('#eType', root).value.trim(), ip = $('#eIp', root).value.trim(), mid = $('#eMatch', root).value.trim();
    if (sev) q.set('severity', sev); if (ty) q.set('type', ty); if (ip) q.set('ip', ip); if (mid) q.set('matchId', mid);
    if ($('#eManual', root).checked) q.set('manual', 'true');
    try {
      items = await get('/cs2/anomalies' + (q.toString() ? '?' + q.toString() : ''));
      if (!dead) render();
    } catch (e) { if (!dead) $('#evTbl', root).innerHTML = `<div class="empty bad">${esc(e.message)}</div>`; }
  }

  function render() {
    const host = $('#evTbl', root);
    if (!items.length) {
      host.innerHTML = '<div class="empty"><h2>暂无异常或打点证据</h2>按快捷键 F8 或等待异常检测自动捕获后显示在这里。</div>';
      return;
    }
    host.innerHTML = `<div style="overflow-x:auto"><table><thead><tr>
      <th class="l">时间</th><th class="l">类型</th><th class="l">严重度</th><th class="l">服务器</th><th>持续</th><th class="l">摘要</th><th class="l">定位</th><th class="l">操作</th>
    </tr></thead><tbody>${items.map(a => `
      <tr data-id="${esc(a.id)}">
        <td class="l nowrap">${fmtTime(a.started, true)}</td>
        <td class="l"><b>${esc(a.type)}</b>${a.isManual ? ' <span class="badge warn">手动</span>' : ''}</td>
        <td class="l"><span class="badge ${a.severity === 'critical' ? 'bad' : a.severity === 'warn' ? 'warn' : 'plain'}">${esc(a.severity)}</span></td>
        <td class="l mono">${esc(a.serverIp || '—')}${a.isSdr ? ' <span class="cs2-tag-sdr">SDR</span>' : ''}</td>
        <td>${(a.durationMs / 1000).toFixed(1)}s</td>
        <td class="l" style="white-space:normal;max-width:340px;font-size:12.5px">${esc(a.summary)}</td>
        <td class="l">${esc(a.diagnosis?.location || '—')}</td>
        <td class="l nowrap">
          <button class="sm" data-act="view">证据对比</button>
          <a href="/api/cs2/anomalies/${encodeURIComponent(a.id)}/evidence.zip"><button class="sm">导出ZIP</button></a>
          <button class="sm danger" data-act="del">删除</button>
        </td>
      </tr>`).join('')}</tbody></table></div>`;
  }

  async function viewEvidence(id) {
    try {
      const a = await get('/cs2/anomalies/' + encodeURIComponent(id));
      const row = (lbl, b, d, af, suf = '') => `<tr><td class="l">${lbl}</td><td>${fmtOpt(b, suf)}</td><td><b>${fmtOpt(d, suf)}</b></td><td>${fmtOpt(af, suf)}</td></tr>`;
      const html = `<div class="hd"><h2>异常取证详情 — ${esc(a.type)} (${esc(a.id)})</h2></div>
        <div class="bd" style="max-width:680px">
          <div><b>摘要：</b>${esc(a.summary)}${a.userNote ? `（备注：${esc(a.userNote)}）` : ''}</div>
          <div class="mute">来源：${esc(a.dataSource)} · 采样上下文 ${(a.contextSamples || []).length} 帧 · 日志 ${(a.rawLogLines || []).length} 行${a.pcapFile ? ` · PCAPNG：${esc(a.pcapFile)}` : ''}</div>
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
            <div class="mute" style="margin-top:4px">${esc((a.diagnosis.reasoning || []).join('；'))}</div>
            ${a.diagnosis.unruledOut?.length ? `<div class="warn" style="margin-top:4px">未排除项：${esc(a.diagnosis.unruledOut.join('；'))}</div>` : ''}
          </fieldset>` : ''}
          <fieldset><legend>关联原始日志片段</legend>
            <pre class="cs2-pre">${esc((a.rawLogLines || []).join('\n') || '无关联日志（未启用 -condebug 或暂无输出）')}</pre>
          </fieldset>
        </div>
        <div class="ft">
          <a href="/api/cs2/anomalies/${encodeURIComponent(a.id)}/evidence.zip"><button type="button" class="primary">打包导出 ZIP</button></a>
          <button value="cancel">关闭</button>
        </div>`;
      openDialog(html);
    } catch (e) { toast('读取证据失败：' + e.message, 'warn'); }
  }

  root.addEventListener('click', async e => {
    const act = e.target.closest('[data-act]'); if (!act) return;
    const id = act.closest('tr').dataset.id;
    if (act.dataset.act === 'view') viewEvidence(id);
    else if (act.dataset.act === 'del') {
      if (!confirm('确认删除该条异常证据？')) return;
      await del('/cs2/anomalies/' + encodeURIComponent(id));
      toast('已删除'); load();
    }
  });
  $('#eQuery', root).onclick = load;
  $('#eRefresh', root).onclick = load;
  load();
  return { destroy() { dead = true; } };
}
