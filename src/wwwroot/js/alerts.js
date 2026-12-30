import { get, post, put, del } from './api.js';
import { $, esc, store, toast } from './util.js';
import { alertDialog } from './forms.js';

const METRIC = { avg: '平均延迟', max: '最大延迟', last: '最新延迟', jitter: '抖动', loss: '丢包率', noresponse: '无响应', mos: 'MOS', routechange: '路由变更' };
const UNIT = { avg: ' ms', max: ' ms', last: ' ms', jitter: ' ms', loss: ' %' };

function describe(a) {
  const scope = a.scope === 'destination' ? '终点' : a.scope === 'any' ? '任意跳' : `第 ${a.hop} 跳`;
  const cond = a.metric === 'routechange' ? '发生路由变更'
    : a.metric === 'noresponse' ? `连续 ${a.samples} 次无响应`
      : `${METRIC[a.metric]} ${a.op === '>' ? '高于' : '低于'} ${a.value}${UNIT[a.metric] || ''}（近 ${a.samples} 采样${a.consecutiveRounds > 1 ? `，连续 ${a.consecutiveRounds} 轮` : ''}）`;
  return `${scope}：${cond}`;
}

export function mount(root) {
  let dead = false, rules = [];
  root.innerHTML = `<div class="row" style="margin-bottom:10px"><h2 class="grow">告警规则<button type="button" class="tm-info" data-tip="每轮探测后评估规则。触发时通知，恢复通知可选。" aria-label="每轮探测后评估规则。触发时通知，恢复通知可选。">i</button></h2><button class="primary" id="add">+ 新建告警</button></div>
    <div id="active"></div><div class="panel flush"><div id="list" class="list"></div></div>`;
  const tname = id => id ? (store.targets.find(t => t.id === id)?.displayName ?? id) : '全部目标';

  async function load() {
    const [r, t] = await Promise.all([get('/alerts'), get('/targets')]);
    rules = r; store.targets = t; render();
  }
  function render() {
    if (dead) return;
    const active = store.targets.filter(t => t.alerts?.length);
    $('#active', root).innerHTML = active.length ? `<div class="banner err" style="margin:0 0 12px"><span class="grow"><b>当前触发中：</b>${active.map(t => `<a href="#/t/${t.id}">${esc(t.displayName)}</a> — ${t.alerts.map(a => esc(a.rule) + ' (第 ' + a.hop + ' 跳)').join(', ')}`).join(' · ')}</span></div>` : '';
    $('#list', root).innerHTML = rules.length ? rules.map(a => `
      <div class="item" data-id="${a.id}">
        <label class="ck" title="启用"><input type="checkbox" data-act="toggle" ${a.enabled ? 'checked' : ''}></label>
        <div class="grow"><b>${esc(a.name)}</b> <span class="badge plain">${esc(tname(a.targetId))}</span><div class="mute">${esc(describe(a))} → ${a.actions.map(x => esc(({toast:'桌面提醒',sound:'提示音',webhook:'网络回调',email:'邮件',exec:'运行程序',script:'脚本'})[x.type] || x.type)).join(', ') || '仅记录日志'}</div></div>
        <button class="sm" data-act="test">测试</button><button class="sm" data-act="edit">编辑</button><button class="sm danger" data-act="del">删除</button>
      </div>`).join('') : '<div class="empty"><h2>尚未配置告警规则</h2><button class="primary" id="add2">创建第一条规则</button></div>';
    $('#add2', root)?.addEventListener('click', add);
  }
  async function add() {
    const r = await alertDialog(null, store.targets.length === 1 ? { targetId: store.targets[0].id } : {});
    if (r) load();
  }
  $('#add', root).onclick = add;
  root.addEventListener('click', async e => {
    const b = e.target.closest('[data-act]'); if (!b) return;
    const row = b.closest('[data-id]'); const a = rules.find(x => x.id === row?.dataset.id); if (!a) return;
    try {
      if (b.dataset.act === 'edit') { if (await alertDialog(a)) load(); }
      else if (b.dataset.act === 'del') { if (confirm(`确定删除告警规则「${a.name}」？`)) { await del('/alerts/' + a.id); load(); } }
      else if (b.dataset.act === 'test') { await post(`/alerts/${a.id}/test`); toast('已发送测试通知', 'info'); }
      else if (b.dataset.act === 'toggle') { await put('/alerts/' + a.id, { ...a, enabled: b.checked }); load(); }
    } catch (err) { toast(err.message, 'warn'); load(); }
  });
  load();
  const t = setInterval(() => { if (!document.hidden && !$('#dlg').open) get('/targets').then(x => { store.targets = x; render(); }).catch(() => { }); }, 3000);
  return { destroy() { dead = true; clearInterval(t); } };
}
