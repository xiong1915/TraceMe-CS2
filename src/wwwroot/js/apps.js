import { get, post, put, del } from './api.js';
import { $, $$, esc, fmtTime, fmtMs, fmtPct, fmtDuration, store, toast, menu, copyText, lsGet, lsSet, latClass, lossClass, mosClass, setHtml, openMatchReport } from './util.js';
import { verdictCard, pathStrip, sideChip, headline } from './diagnosis.js';
import { appRuleDialog, elevate } from './forms.js';
import { drawSpark } from './graphs.js';

/** bytes/s -> human bit rate */
const rate = v => v == null ? '–' : v * 8 >= 1e6 ? (v * 8 / 1e6).toFixed(1) + ' Mbps' : v * 8 >= 1e3 ? (v * 8 / 1e3).toFixed(0) + ' kbps' : Math.round(v * 8) + ' bps';
const bytes = v => v == null ? '–' : v >= 1e9 ? (v / 1e9).toFixed(2) + ' GB' : v >= 1e6 ? (v / 1e6).toFixed(1) + ' MB' : v >= 1e3 ? (v / 1e3).toFixed(0) + ' KB' : v + ' B';
const ago = t => { const s = Math.max(0, Math.round((Date.now() - t) / 1000)); return s < 5 ? '刚刚' : s < 90 ? s + ' 秒前' : Math.round(s / 60) + ' 分钟前'; };
const ROLE = { game: ['游戏服务器', 'game'], udp: ['UDP 流量', ''], service: ['Web/服务', ''], tcp: ['TCP 连接', ''], local: ['局域网', ''], other: ['其他', ''] };
const modalOpen = () => $('#dlg').open || !$('#menu').hidden;

function captureBanner(c) {
  if (!c) return '';
  if (c.live) return '';
  const why = c.elevated ? esc(c.error || '实时抓包未运行。') : 'UDP 游戏流量仅在管理员权限下可见（Windows 限制内核网络事件采集）。';
  return `<div class="banner" style="margin:0 0 14px"><span class="grow"><b>受限模式：</b>${why} 当前仅列出已建立的 TCP 连接，大部分 UDP 联机游戏将无法识别。</span>${c.elevated ? '' : '<button id="capElev">以管理员权限重启</button>'}</div>`;
}

// =========================================================================================================== list
function mountList(root) {
  let data = null, dead = false, timer = null, games = [];
  let f = lsGet('appsFilter', { q: '', games: false, all: false });

  root.innerHTML = `
    <div class="row pagehead" style="margin-bottom:12px">
      <div class="grow"><h2>应用追踪</h2><div class="mute">查看各程序的实时连接端点，自动追踪游戏服务器并诊断网络问题位置。</div></div>
      <input id="q" type="search" placeholder="筛选应用…" style="width:180px" aria-label="筛选应用" value="${esc(f.q)}">
      <label class="ck"><input type="checkbox" id="fg" ${f.games ? 'checked' : ''}> 仅看游戏</label>
      <label class="ck" title="显示全部运行中的进程"><input type="checkbox" id="fa" ${f.all ? 'checked' : ''}> 全部进程</label>
      <button class="primary" id="watch">+ 监控应用</button>
    </div>
    <div id="cap"></div><div id="body"></div>`;

  const save = () => lsSet('appsFilter', f);
  $('#q', root).oninput = e => { f.q = e.target.value; save(); render(); };
  $('#fg', root).onchange = e => { f.games = e.target.checked; save(); render(); };
  $('#fa', root).onchange = e => { f.all = e.target.checked; save(); load(); };
  $('#watch', root).onclick = async () => { if (await appRuleDialog()) load(); };

  async function load() {
    try { data = await get('/apps' + (f.all ? '?all=true' : '')); } catch (e) { if (!dead) $('#body', root).innerHTML = `<div class="empty bad">${esc(e.message)}</div>`; return; }
    if (!dead) render();
  }

  function render() {
    if (!data || dead) return;
    $('#cap', root).innerHTML = captureBanner(data.capture);
    $('#capElev', root)?.addEventListener('click', elevate);
    const q = f.q.trim().toLowerCase();
    let apps = data.apps.filter(a => (!f.games || a.isGame) && (!q || a.key.includes(q) || (a.friendly || '').toLowerCase().includes(q)));
    apps = apps.filter(a => f.all || a.endpoints > 0 || a.rule || a.running);
    apps.sort((a, b) => (!!b.session - !!a.session) || (b.gameEndpoints - a.gameEndpoints) || ((b.bpsIn + b.bpsOut) - (a.bpsIn + a.bpsOut)) || a.key.localeCompare(b.key));
    const body = $('#body', root);
    if (!apps.length) {
      body.innerHTML = `<div class="panel empty"><h2>${data.capture.live ? '当前没有应用使用网络' : '暂无可显示的应用'}</h2>
        <p>启动游戏或选择要监测的应用，连接服务器后将自动开始路由追踪。</p>
        <div class="row" style="justify-content:center">${popular().map(g => `<button class="sm" data-quick="${esc(g.exe)}">${esc(g.name)}</button>`).join('')}</div></div>`;
      loadGames();
      return;
    }
    setHtml(body, `<div class="panel flush"><table><thead><tr><th class="l">应用程序</th><th class="l hm">状态</th><th class="hm">实时流量</th><th class="l hm">端点</th><th class="l">自动追踪</th><th class="l hm">诊断结论</th><th class="hm"></th></tr></thead><tbody>${apps.map(row).join('')}</tbody></table></div>`);
  }

  function popular() { return (games.length ? games : [{ exe: 'cod.exe', name: 'Call of Duty' }, { exe: 'fortniteclient-win64-shipping.exe', name: 'Fortnite' }, { exe: 'valorant-win64-shipping.exe', name: 'VALORANT' }, { exe: 'cs2.exe', name: 'Counter-Strike 2' }, { exe: 'r5apex.exe', name: 'Apex Legends' }, { exe: 'dota2.exe', name: 'Dota 2' }]).slice(0, 8); }
  async function loadGames() { if (games.length) return; try { games = await get('/apps/games'); if (!dead && !data?.apps.length) render(); } catch { /* optional */ } }

  function row(a) {
    const v = a.verdict;
    return `<tr data-key="${esc(a.key)}" tabindex="0">
      <td class="l"><div class="appcell">${appIcon(a.key, a.friendly || a.name)}<div><b>${esc(a.friendly || a.name)}</b> ${a.friendly ? `<span class="mute mono">${esc(a.name)}</span>` : ''} ${a.isGame ? '<span class="chip game">游戏</span>' : ''}<div class="mob mute">${a.running ? '<span class="dot good"></span> 运行中' : '未运行'}${a.session ? ' · 监测中' : ''} · ↓ ${rate(a.bpsIn)} ↑ ${rate(a.bpsOut)}<br>${a.publicEndpoints} 个公网地址${a.gameEndpoints ? ` · <b>${a.gameEndpoints} 个疑似游戏服务器</b>` : ''}${a.tracedServers ? ` · ${a.tracedServers} 个追踪中` : ''}</div>${v ? `<div class="mob">${sideChip(v)} <span class="mute">${esc(v.headline)}</span></div>` : ''}</div></div></td>
      <td class="l hm">${a.running ? '<span class="dot good"></span> running' : '<span class="mute">未运行</span>'}${a.session ? ' · <span class="chip warn">会话进行中</span>' : ''}</td>
      <td class="nowrap hm">↓ ${rate(a.bpsIn)}<br><span class="mute">↑ ${rate(a.bpsOut)}</span></td>
      <td class="l hm">${a.publicEndpoints} 个公网地址${a.gameEndpoints ? ` · <b>${a.gameEndpoints} 个疑似游戏服务器</b>` : ''}${a.tracedServers ? `<div class="mute">${a.tracedServers} 个追踪中</div>` : ''}</td>
      <td class="l"><label class="switch" title="应用运行时自动追踪其服务器"><input type="checkbox" data-watch ${a.rule?.enabled ? 'checked' : ''}> ${a.rule?.enabled ? '开启' : '关闭'}</label></td>
      <td class="l hm">${v ? `${sideChip(v)}<div class="mute" style="font-size:12px;max-width:340px;white-space:normal">${esc(v.headline)}</div>` : '<span class="mute">–</span>'}</td>
      <td class="hm"><a href="#/apps/${encodeURIComponent(a.key)}">打开 →</a></td></tr>`;
  }

  root.addEventListener('click', async e => {
    const q = e.target.closest('[data-quick]');
    if (q) { try { await post(`/apps/${encodeURIComponent(q.dataset.quick)}/watch`, { enabled: true }); toast('正在监测 ' + q.dataset.quick + '，启动游戏后将自动追踪。', 'info'); location.hash = '#/apps/' + encodeURIComponent(q.dataset.quick); } catch (err) { toast(err.message, 'warn'); } return; }
    const w = e.target.closest('[data-watch]');
    if (w) {
      e.stopPropagation();
      const key = w.closest('tr').dataset.key;
      try { await post(`/apps/${encodeURIComponent(key)}/watch`, { enabled: w.checked }); toast(w.checked ? `正在监测 ${key}` : `已停止监测 ${key}`, 'info', 2500); } catch (err) { toast(err.message, 'warn'); }
      load(); return;
    }
    if (e.target.closest('a')) return;
    const tr = e.target.closest('tr[data-key]'); if (tr) location.hash = '#/apps/' + encodeURIComponent(tr.dataset.key);
  });
  root.addEventListener('keydown', e => { if (e.key === 'Enter' && e.target.matches('tr[data-key]')) location.hash = '#/apps/' + encodeURIComponent(e.target.dataset.key); });

  load();
  timer = setInterval(() => { if (!document.hidden && !modalOpen()) load(); }, 2000);
  return { destroy() { dead = true; clearInterval(timer); } };
}

// ========================================================================================================= icons
// The program's own icon, from /api/apps/{key}/icon; a coloured letter stays underneath when none can be read.
const noIcon = new Map();
document.addEventListener('error', e => {
  const img = e.target;
  if (img instanceof HTMLImageElement && img.dataset.aico) { noIcon.set(img.dataset.aico, Date.now()); img.remove(); }
}, true);
function appIcon(key, label, large = false) {
  const letter = (String(label || key).match(/[a-z0-9]/i) || ['?'])[0].toUpperCase();
  let h = 0; for (const c of key) h = (h * 31 + c.charCodeAt(0)) % 360;
  const failed = noIcon.get(key) && Date.now() - noIcon.get(key) < 30000;
  return `<span class="aico${large ? ' lg' : ''}" style="--accent:hsl(${h} 55% 45%);--accent-soft:hsl(${h} 55% 45% / .16)" aria-hidden="true">${letter}${failed ? '' : `<img data-aico="${esc(key)}" src="/api/apps/${encodeURIComponent(key)}/icon" alt="" width="${large ? 48 : 32}" height="${large ? 48 : 32}" loading="lazy">`}</span>`;
}

// ========================================================================================================= detail
function mountDetail(root, key) {
  let d = null, dead = false, timer = null, sel = null, epf = lsGet('epFilter', { pub: true, active: true });
  const K = encodeURIComponent(key);

  root.innerHTML = `<div class="row" style="margin-bottom:10px" id="head"></div><div id="cap"></div>
    <div id="hero"></div>
    <div class="panel" style="margin-top:14px"><div class="hd"><h3>正在追踪的服务器</h3><span class="mute grow" id="srvhint"></span></div><div id="servers"></div></div>
    <div class="panel flush" style="margin-top:14px"><div class="hd"><h3>网络连接</h3><span class="mute grow">优先显示最可能的服务器地址</span>
      <label class="ck"><input type="checkbox" id="fpub" ${epf.pub ? 'checked' : ''}> 仅公网</label><label class="ck"><input type="checkbox" id="fact" ${epf.active ? 'checked' : ''}> 当前活跃</label></div>
      <div class="bd" id="eps"></div></div>
    <div class="panel flush" style="margin-top:14px"><div class="hd"><h3>会话记录</h3><span class="mute grow">监测期间每次运行游戏都会生成会话记录和报告</span></div><div id="sessions"></div></div>`;

  async function load() {
    try { d = await get('/apps/' + K); } catch (e) {
      if (!dead) { if (/not found/i.test(e.message)) root.innerHTML = `<div class="panel empty"><h2>${esc(key)} 尚未被识别</h2><p>启动应用后即可在此查看，也可以直接添加监测。</p><p><button class="primary" id="wnow">监测 ${esc(key)}</button> <a href="#/apps">返回应用列表</a></p></div>`, $('#wnow', root).onclick = async () => { await post(`/apps/${K}/watch`, { enabled: true }); location.reload(); }; else toast(e.message, 'warn'); }
      return;
    }
    if (!dead) render();
  }

  function worst() {
    const rank = s => ({ bad: 3, warn: 2, ok: 1 }[s.diagnosis.status] || 0);
    return [...d.servers].sort((a, b) => rank(b) - rank(a) || (b.diagnosis.destLoss || 0) - (a.diagnosis.destLoss || 0))[0];
  }
  const current = () => d.servers.find(s => s.target.id === sel) || worst();

  function render() {
    const title = d.friendly || d.name;
    const headHtml = `<a href="#/apps" class="ghost" style="padding:4px 8px" aria-label="返回应用列表">←</a>
      ${appIcon(d.key, title, true)}
      <div class="grow"><h2 style="font-size:19px">${esc(title)} ${d.isGame ? '<span class="chip game">游戏</span>' : ''} ${d.running ? '<span class="chip good">运行中</span>' : '<span class="chip">未运行</span>'}</h2>
        <div class="mute mono">${esc(d.name)}${d.pids.length ? ' · PID ' + d.pids.slice(0, 4).join(', ') : ''}${d.path ? ' · ' + esc(d.path) : ''}</div></div>
      <label class="switch" title="应用运行时自动追踪其服务器"><input type="checkbox" id="wsw" ${d.rule?.enabled ? 'checked' : ''}> 自动追踪</label>
      <button id="opts">选项…</button>
      ${d.session ? '<button id="endS" class="primary">结束会话并查看报告</button>' : ''}`;
    // Sections are only rewritten when their markup changed, so open <details> and focus survive the 1.5 s refresh.
    if (setHtml($('#head', root), headHtml)) {
      $('#wsw', root).onchange = async e => { try { await post(`/apps/${K}/watch`, { enabled: e.target.checked }); load(); } catch (err) { toast(err.message, 'warn'); } };
      $('#opts', root).onclick = async () => { if (await appRuleDialog(d.rule, d.rule ? {} : { processName: d.name, label: d.friendly || '' })) load(); };
      $('#endS', root)?.addEventListener('click', async () => {
        try { const s = await post(`/apps/${K}/session/stop`); toast('会话已结束', 'info'); openMatchReport(s.id, true); load(); } catch (err) { toast(err.message, 'warn'); }
      });
    }
    if (setHtml($('#cap', root), captureBanner(d.capture))) $('#capElev', root)?.addEventListener('click', elevate);

    const cur = d.servers.length ? current() : null;
    if (cur) sel = cur.target.id;
    const heroHtml = cur
      ? `${verdictCard(cur.diagnosis, { title: `${cur.target.host} — ${d.session ? '本次会话' : '最近 5 分钟'}` })}<div class="panel" style="margin-top:12px;padding:12px 14px">${pathStrip(cur.diagnosis)}</div>`
      : `<div class="panel verdict"><div class="ico">…</div><div class="grow"><h2>${d.running ? '正在识别游戏服务器…' : '等待应用启动'}</h2>
         <div class="mute">${d.rule?.enabled ? '自动追踪已开启。当 ' + esc(title) + ' 与服务器交换游戏数据时，TraceMe 将自动追踪并定位网络问题。' : '可启用自动追踪，或手动追踪下方的连接。'}</div>
         ${d.endpoints.some(e => e.role === 'game') ? '<p><button class="primary" id="traceTop">立即追踪可能的游戏服务器</button></p>' : ''}</div></div>`;
    if (setHtml($('#hero', root), heroHtml)) $('#traceTop', root)?.addEventListener('click', () => traceBest());

    $('#srvhint', root).textContent = d.servers.length ? '点击服务器可在上方查看诊断结果' : '';
    setHtml($('#servers', root), d.servers.length ? `<div class="srvcards">${d.servers.map(card).join('')}</div>` : '<div class="empty" style="padding:24px">尚未追踪服务器。</div>');
    for (const s of d.servers) { const c = $(`canvas[data-spark="${s.target.id}"]`, root); if (c) drawSpark(c, s.target.series || []); }
    renderEndpoints(); renderSessions();
  }

  function card(s) {
    const t = s.target, g = s.diagnosis;
    return `<div class="srv ${t.id === sel ? 'on' : ''}" data-srv="${t.id}">
      <div class="row"><b class="grow mono" style="overflow:hidden;text-overflow:ellipsis">${esc(t.host)}</b>${sideChip(g)}</div>
      <div class="mute" style="font-size:12px">${esc(t.method.toUpperCase())}${s.auto ? ' · 自动' : ' · 手动'}${t.status === 'paused' ? ' · 已暂停' : ''}${t.destHop ? ' · ' + t.destHop + ' 跳' : ''}</div>
      <div class="metrics" style="margin:6px 0"><div class="metric"><b class="${latClass(t.avg)}">${fmtMs(t.avg)}</b><span>平均延迟 (ms)</span></div><div class="metric"><b>${fmtMs(t.jitter)}</b><span>抖动</span></div>
        <div class="metric"><b class="${lossClass(t.lossPct)}">${fmtPct(t.lossPct)}</b><span>丢包率</span></div><div class="metric"><b class="${mosClass(t.mos)}">${t.mos ?? '–'}</b><span>MOS</span></div></div>
      <canvas data-spark="${t.id}" style="width:100%;height:30px;display:block"></canvas>
      <div class="row" style="margin-top:6px"><a href="#/t/${t.id}">查看路由 →</a><span class="spacer"></span>
        <button class="ghost sm" data-pause="${t.id}" data-paused="${t.status === 'paused' || t.status === 'stopped'}">${t.status === 'paused' || t.status === 'stopped' ? '▶ 继续' : '❚❚ 暂停'}</button>
        <button class="ghost sm" data-rm="${t.id}" aria-label="Remove trace">✕</button></div></div>`;
  }

  function renderEndpoints() {
    let eps = d.endpoints.filter(e => (!epf.pub || e.kind === 'public') && (!epf.active || e.active));
    const host = $('#eps', root);
    if (!eps.length) { setHtml(host, `<div class="empty" style="padding:30px">${d.running ? '暂无匹配的连接。' : '应用未运行。'}</div>`); return; }
    host.style.padding = '0';
    setHtml(host, `<div style="overflow-x:auto"><table><thead><tr><th class="l">远端地址</th><th class="l">用途</th><th class="l">端口</th><th>↓ 接收</th><th>↑ 发送</th><th>每秒包数</th><th>总量</th><th>最近活动</th><th></th></tr></thead><tbody>${eps.map(e => {
      const [rl, rc] = ROLE[e.role] || ROLE.other;
      const ports = e.ports.map(p => `${p.proto} ${p.port}`).slice(0, 3).join(', ');
      return `<tr data-ip="${esc(e.ip)}" class="${e.active ? '' : 'dim'}"><td class="l"><div class="hostcell"><span class="mono">${esc(e.ip)}</span>${e.host ? `<span class="ip">${esc(e.host)}</span>` : ''}</div>${e.asn && !e.asn.private ? `<div class="mute" style="font-size:12px">${esc([e.asn.asn, e.asn.name, e.asn.country].filter(Boolean).join(' · '))}</div>` : ''}</td>
        <td class="l"><span class="chip ${rc}">${esc(rl)}</span></td><td class="l mono">${esc(ports)}</td>
        <td>${e.countersAvailable ? rate(e.bpsIn) : '–'}</td><td>${e.countersAvailable ? rate(e.bpsOut) : '–'}</td><td>${e.countersAvailable ? (e.ppsIn + e.ppsOut).toFixed(1) : '–'}</td>
        <td class="mute">${e.countersAvailable ? bytes(e.bytesIn + e.bytesOut) : '–'}</td><td class="mute">${ago(e.last)}</td>
        <td class="nowrap">${e.targetId ? `<a href="#/t/${e.targetId}">追踪中 →</a>` : e.kind === 'public' ? `<button class="sm" data-trace="${esc(e.ip)}">追踪 ▾</button>` : ''}
          <button class="ghost sm" data-copy="${esc(e.ip)}" aria-label="复制 IP">⧉</button></td></tr>`;
    }).join('')}</tbody></table></div>`);
  }

  function renderSessions() {
    const host = $('#sessions', root);
    if (!d.sessions.length) { setHtml(host, '<div class="empty" style="padding:24px">暂无会话。启用自动追踪后会自动记录。</div>'); return; }
    setHtml(host, `<div class="list">${d.sessions.map(s => {
      const sm = s.summary, live = s.status === 'running';
      return `<div class="item"><span class="t">${fmtTime(s.started, true)}</span><div class="grow"><div>${live ? '<span class="chip warn">进行中</span> ' : sm ? sideChip(sm) + ' ' : ''}${esc(sm?.headline || (live ? '会话进行中…' : s.status === 'interrupted' ? '会话已中断（TraceMe 已重启）' : '暂无诊断结果'))}</div>
        <div class="mute" style="font-size:12px">${s.ended ? fmtDuration(s.ended - s.started) : '运行中'} · ${s.servers} 台服务器${sm?.servers?.length ? ' · ' + sm.servers.map(v => `${esc(v.ip)}: ${fmtMs(v.avg)} ms, ${fmtPct(v.lossPct)} 探测丢包`).join(' · ') : ''}</div></div>
        <button class="sm" data-sessreport="${esc(s.id)}">报告</button><button class="sm danger" data-delsess="${s.id}">删除</button></div>`;
    }).join('')}</div>`);
  }

  async function trace(ip, method, port) {
    try { const t = await post(`/apps/${K}/trace`, { ip, method, port }); toast(`正在追踪 ${ip} (${method.toUpperCase()})`, 'info'); sel = t.id; load(); } catch (e) { toast(e.message, 'warn'); }
  }
  function traceBest() {
    const best = d.endpoints.filter(e => e.kind === 'public').sort((a, b) => b.score - a.score)[0];
    if (best) trace(best.ip, 'icmp', 0);
  }

  root.addEventListener('click', async e => {
    const srv = e.target.closest('[data-srv]');
    const act = e.target.closest('[data-pause],[data-rm],[data-trace],[data-copy],[data-delsess],[data-sessreport]');
    if (!act && srv && !e.target.closest('a')) { sel = srv.dataset.srv; render(); return; }
    if (!act) return;
    if (act.dataset.sessreport) return openMatchReport(act.dataset.sessreport, true);
    if (act.dataset.pause) { await post(`/targets/${act.dataset.pause}/pause`, { paused: act.dataset.paused !== 'true' }); load(); }
    else if (act.dataset.rm) { if (confirm('移除此追踪及其历史记录？')) { await del('/targets/' + act.dataset.rm); load(); } }
    else if (act.dataset.copy) copyText(act.dataset.copy);
    else if (act.dataset.delsess) { if (confirm('删除此会话记录？')) { await del('/apps/sessions/' + act.dataset.delsess); load(); } }
    else if (act.dataset.trace) {
      const ep = d.endpoints.find(x => x.ip === act.dataset.trace);
      menu(act, [
        { label: '使用 ICMP 追踪路径', fn: () => trace(ep.ip, 'icmp', 0) },
        { label: ep.udpPort ? `使用 UDP 追踪 (端口 ${ep.udpPort})` : '使用 UDP 追踪 (端口 33434)', fn: () => trace(ep.ip, 'udp', ep.udpPort || 33434) },
        { label: ep.tcpPort ? `使用 TCP 追踪 (端口 ${ep.tcpPort})` : '使用 TCP 追踪 (端口 443)', fn: () => trace(ep.ip, 'tcp', ep.tcpPort || 443) },
      ]);
    }
  });
  $('#fpub', root).onchange = e => { epf.pub = e.target.checked; lsSet('epFilter', epf); renderEndpoints(); };
  $('#fact', root).onchange = e => { epf.active = e.target.checked; lsSet('epFilter', epf); renderEndpoints(); };

  load();
  timer = setInterval(() => { if (!document.hidden && !modalOpen()) load(); }, 1500);
  return { destroy() { dead = true; clearInterval(timer); } };
}

export function mount(root, key) { return key ? mountDetail(root, key) : mountList(root); }
