import { get, post } from './api.js';
import { $, $$, esc, store, toast, clock, lsGet, lsSet, applyTheme, openDialog } from './util.js';
import { setSoundEnabled, playSound } from './sound.js';
import { elevate } from './forms.js';
import * as summary from './summary.js';
import * as target from './target.js';
import * as events from './events.js';
import * as apps from './apps.js';
import * as alerts from './alerts.js';
import * as settings from './settings.js';
import * as cs2Live from './cs2-live.js';
import * as cs2Matches from './cs2-matches.js';
import * as cs2Servers from './cs2-servers.js';
import * as cs2Evidence from './cs2-evidence.js';

applyTheme();
setSoundEnabled(lsGet('sound', true));

let current = null, unread = 0, soundHinted = false;

function route() {
  const h = location.hash || '#/cs2';
  current?.destroy?.(); current = null;
  const root = $('#view'); root.innerHTML = '';
  document.title = 'TraceMe — CS2 网络监测';
  let nav = 'summary';
  if (h.startsWith('#/cs2/matches')) { nav = 'cs2-matches'; current = cs2Matches.mount(root); }
  else if (h.startsWith('#/cs2/servers')) { nav = 'cs2-servers'; current = cs2Servers.mount(root); }
  else if (h.startsWith('#/cs2/evidence')) { nav = 'cs2-evidence'; current = cs2Evidence.mount(root); }
  else if (h.startsWith('#/cs2')) { nav = 'cs2'; current = cs2Live.mount(root); }
  else if (h.startsWith('#/t/')) current = target.mount(root, decodeURIComponent(h.slice(4)));
  else if (h.startsWith('#/apps')) { nav = 'apps'; const k = h.slice(6).replace(/^\//, ''); current = apps.mount(root, k ? decodeURIComponent(k) : null); }
  else if (h.startsWith('#/events')) { nav = 'events'; unread = 0; showCount(); current = events.mount(root); }
  else if (h.startsWith('#/alerts')) { nav = 'alerts'; current = alerts.mount(root); }
  else if (h.startsWith('#/settings')) { nav = 'settings'; current = settings.mount(root); }
  else current = summary.mount(root);
  $$('#nav a').forEach(a => a.classList.toggle('on', a.dataset.nav === nav));
}

function showCount() { const c = $('#evCount'); c.hidden = !unread; c.textContent = unread > 99 ? '99+' : unread; }

function renderBanners() {
  const limited = store.targets.filter(t => t.method !== 'icmp' && !t.agent);
  const el = $('#banners');
  if (!store.system.elevated && limited.length) {
    el.innerHTML = `<div class="banner"><span class="grow"><b>${limited.length} 个 UDP/TCP 追踪目标</b>仅能探测到终点，无法读取中间路由地址：Windows 仅向管理员交付 ICMP “超时”消息。</span><button id="bElev">以管理员身份重启</button></div>`;
    $('#bElev').onclick = elevate;
  } else el.innerHTML = '';
}

function startEventStream() {
  const es = new EventSource('/api/events/stream');
  es.onmessage = ev => {
    const m = JSON.parse(ev.data), e = m.event;
    document.dispatchEvent(new CustomEvent('tm-event', { detail: m }));
    if (m.toast) toast(e.message, e.severity === 'warn' ? 'warn' : e.severity === 'critical' ? 'critical' : 'info', e.severity === 'info' ? 6000 : 12000);
    if (m.sound && !playSound(m.sound) && !soundHinted && lsGet('sound', true)) { soundHinted = true; toast('点击页面任意位置一次即可启用提示音。', 'info'); }
    if (lsGet('notify', false) && e.type === 'alert' && e.severity !== 'info' && 'Notification' in window && Notification.permission === 'granted') new Notification('TraceMe 告警', { body: e.message });
    if (e.severity !== 'info' && !location.hash.startsWith('#/events')) { unread++; showCount(); }
  };
}

// 全局快捷键 F8：快速打点“我刚卡顿了”
document.addEventListener('keydown', async e => {
  if (e.key !== 'F8') return;
  const tag = (document.activeElement?.tagName || '').toLowerCase();
  if (tag === 'input' || tag === 'textarea' || tag === 'select') return;
  e.preventDefault();
  try {
    const ev = await post('/cs2/mark', { note: '快捷键 F8 标记卡顿' });
    toast(`已标记卡顿并截取前后缓冲证据（ID: ${ev.id}）`, 'warn', 6000);
    document.dispatchEvent(new CustomEvent('tm-cs2-mark', { detail: ev }));
  } catch (err) { toast('打点失败：' + err.message, 'warn'); }
});

function login() {
  if ($('#dlg').open) return;
  openDialog(`<div class="hd"><h2>需要访问令牌</h2></div><div class="bd">
      <p class="mute">当前 TraceMe 实例已启用访问保护，请输入控制台输出的令牌或 <span class="mono">TRACEME_TOKEN</span>。</p>
      <label class="f">访问令牌<input name="token" type="password" autofocus autocomplete="current-password"></label></div>
      <div class="ft"><button class="primary" value="ok">登录</button></div>`,
    { onSubmit: async fd => { await post('/login', { token: fd.get('token') }); location.reload(); } });
}
document.addEventListener('tm-unauthorized', login);

$('#themeBtn').onclick = () => {
  const order = ['auto', 'light', 'dark'], next = order[(order.indexOf(lsGet('theme', 'auto')) + 1) % 3];
  const label = { auto: '跟随系统', light: '浅色', dark: '深色' }[next];
  lsSet('theme', next); applyTheme(); toast('主题：' + label, 'info', 1500);
  document.dispatchEvent(new CustomEvent('tm-settings'));
};

async function fragmentLogin() {
  const m = /^#t=([^&]+)/.exec(location.hash);
  if (!m) return;
  history.replaceState(null, '', location.pathname + location.search);
  try { await post('/login', { token: decodeURIComponent(m[1]) }); } catch { /* 弹窗登录兜底 */ }
}

async function boot() {
  await fragmentLogin();
  try {
    store.system = await get('/system');
    clock.offset = store.system.time - Date.now();
    store.settings = await get('/settings');
  } catch (e) {
    if (e.message !== 'Authentication required') $('#view').innerHTML = `<div class="empty bad">无法连接到 TraceMe 服务：${esc(e.message)}</div>`;
    return;
  }
  const b = $('#adminBadge');
  b.textContent = store.system.elevated ? '管理员' : '普通用户';
  b.className = 'badge ' + (store.system.elevated ? 'good' : 'plain');
  b.title = store.system.elevated ? '已启用 ETW UDP 采集与完整 UDP/TCP 逐跳探测' : '点击以管理员权限重启（UDP 识别与逐跳探测需要）';
  b.style.cursor = store.system.elevated ? '' : 'pointer';
  b.onclick = () => { if (!store.system.elevated) elevate(); };
  document.addEventListener('tm-settings', async () => { try { store.settings = await get('/settings'); } catch { } });
  document.addEventListener('tm-targets', renderBanners);
  try { store.targets = await get('/targets'); } catch { }
  renderBanners(); startEventStream();
  addEventListener('hashchange', route); route();
}
boot();
