import { eventText, eventType } from './util.js';
import { get, del } from './api.js';
import { $, esc, fmtTime, store, toast } from './util.js';

const TYPES = [['alert', '告警'], ['route', '路由变更'], ['error', '错误'], ['info', '信息']];

export function mount(root) {
  let tid = '', type = '', items = [], more = false, dead = false;
  root.innerHTML = `
    <div class="row" style="margin-bottom:10px"><h2 class="grow">事件记录</h2>
      <select id="ftid" aria-label="目标"><option value="">全部目标</option></select>
      <select id="ftype" aria-label="类型"><option value="">全部类型</option>${TYPES.map(([k, l]) => `<option value="${k}">${l}</option>`).join('')}</select>
      <button id="clear" class="danger">清空…</button></div>
    <div class="panel flush"><div id="list" class="list"></div></div>
    <p class="row" style="justify-content:center"><button id="more" hidden>加载更早事件</button></p>`;

  const name = id => store.targets.find(t => t.id === id)?.displayName ?? id;
  async function load(reset) {
    const before = !reset && items.length ? items[items.length - 1].id : '';
    const q = new URLSearchParams({ limit: 100 }); if (tid) q.set('tid', tid); if (type) q.set('type', type); if (before) q.set('before', before);
    const batch = await get('/events?' + q);
    items = reset ? batch : items.concat(batch); more = batch.length === 100;
    render();
  }
  function render() {
    if (dead) return;
    $('#list', root).innerHTML = items.length ? items.map(e =>
      `<div class="item"><span class="sev ${e.severity}"></span><span class="t">${fmtTime(e.t, true)}</span>
       <span class="grow">${esc(eventText(e))}</span>${e.tid ? `<a href="#/t/${e.tid}" class="badge plain">${esc(name(e.tid))}</a>` : ''}<span class="badge plain">${esc(eventType(e.type))}</span></div>`).join('')
      : '<div class="empty"><h2>暂无事件</h2>告警、路由变化、CS2 对局提醒及错误会显示在这里。</div>';
    $('#more', root).hidden = !more;
  }
  const fill = () => { $('#ftid', root).innerHTML = '<option value="">全部目标</option>' + store.targets.map(t => `<option value="${t.id}" ${t.id === tid ? 'selected' : ''}>${esc(t.displayName)}</option>`).join(''); };
  (async () => { if (!store.targets.length) { try { store.targets = await get('/targets'); } catch { } } fill(); load(true); })();
  $('#ftid', root).onchange = e => { tid = e.target.value; load(true); };
  $('#ftype', root).onchange = e => { type = e.target.value; load(true); };
  $('#more', root).onclick = () => load(false);
  $('#clear', root).onclick = async () => {
    if (!confirm(tid ? '确定删除该目标的所有事件？' : '确定清空全部事件记录？')) return;
    await del('/events' + (tid ? '?tid=' + tid : '')); toast('事件已清空'); load(true);
  };
  const onEv = e => {
    const ev = e.detail.event;
    if ((!tid || ev.tid === tid) && (!type || ev.type === type)) { items.unshift(ev); render(); }
  };
  document.addEventListener('tm-event', onEv);
  return { destroy() { dead = true; document.removeEventListener('tm-event', onEv); } };
}
