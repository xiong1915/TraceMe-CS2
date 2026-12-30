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

const ADV_NAVS = new Set(['summary', 'apps', 'events', 'alerts', 'target']);

function syncThemeSeg() {
  const t = lsGet('theme', 'auto');
  $$('#themeSeg button').forEach(b => b.classList.toggle('on', b.dataset.theme === t));
}

function setTheme(next) {
  lsSet('theme', next);
  applyTheme();
  syncThemeSeg();
  document.dispatchEvent(new CustomEvent('tm-settings'));
}

function openGuide() {
  openDialog(`
    <div class="hd"><h2>TraceMe 使用说明</h2><span class="spacer"></span><button type="submit" value="cancel" class="ghost sm" aria-label="关闭">✕</button></div>
    <div class="bd">
      <div class="apple-group">
        <div class="apple-row">
          <div class="apple-step-num">1</div>
          <div class="apple-row-main">
            <b>准备好权限与官方状态接口</b>
            <span>确保左下角显示「管理员」，并在「实时监测」或「偏好设置」中一键写入 GSI 配置。仅写入官方回调配置文件，不改游戏文件或启动参数。</span>
          </div>
        </div>
        <div class="apple-row">
          <div class="apple-step-num">2</div>
          <div class="apple-row-main">
            <b>像平时一样启动 CS2 开打</b>
            <span>无需手动填 IP。进入对局后自动识别直连服或 Steam SDR 中继。点右上角 × 会缩到右下角托盘继续后台记录，右键托盘可完全退出。</span>
          </div>
        </div>
        <div class="apple-row">
          <div class="apple-step-num">3</div>
          <div class="apple-row-main">
            <b>突然卡顿？按 F8 留存现场证据</b>
            <span>卡顿发生后点击「标记卡顿 · F8」、按 F8 或右键托盘打点，自动截取卡顿前 30 秒 + 卡顿中 + 恢复后 20 秒的完整网络与路由证据。</span>
          </div>
        </div>
        <div class="apple-row">
          <div class="apple-step-num">4</div>
          <div class="apple-row-main">
            <b>打完一键导出中文排查报告</b>
            <span>在「历史对局」中点击「导出 ▾」，可选轻量 HTML 报告、PDF、CSV、JSON 或完整证据 ZIP，直接发给完美客服或宽带运营商排查。</span>
          </div>
        </div>
      </div>
      <div class="apple-note">ICMP 受限不代表游戏丢包。未在 Steam 启动选项手动添加 <code class="mono">-condebug</code> 时，游戏报告丢包与 Tick 遗漏显示「不可用」。</div>
    </div>
    <div class="ft"><button class="primary" value="cancel">知道了</button></div>
  `);
}

// 共享提示层，避免卡片裁切提示，也支持键盘和触屏。
const tip = document.createElement('div');
tip.className = 'tm-tooltip';
tip.setAttribute('role', 'tooltip');
tip.id = 'tm-tooltip';
function hideTip() {
  tip.remove();
  document.querySelector('[aria-describedby="tm-tooltip"]')?.removeAttribute('aria-describedby');
}
function showTip(event) {
  const owner = event.target.closest('[data-tip]');
  if (!owner || owner.disabled) return;
  hideTip();
  tip.textContent = owner.id === 'cs2DirIn' && owner.value ? owner.value : owner.dataset.tip;
  (owner.closest('dialog') || document.body).append(tip);
  owner.setAttribute('aria-describedby', tip.id);
  const r = owner.getBoundingClientRect();
  const x = Math.min(innerWidth - tip.offsetWidth - 10, r.left + (r.width - tip.offsetWidth) / 2);
  tip.style.left = Math.max(10, x) + 'px';
  tip.style.top = (r.bottom + tip.offsetHeight + 12 < innerHeight
    ? r.bottom + 7 : Math.max(6, r.top - tip.offsetHeight - 7)) + 'px';
}
for (const type of ['pointerover', 'focusin', 'click']) document.addEventListener(type, e => {
  if (e.target.closest('[data-tip]') && (type !== 'click' || e.target.closest('.tm-info'))) showTip(e);
  else if (tip.isConnected && type !== 'pointerover') hideTip();
});
for (const type of ['pointerout', 'focusout']) document.addEventListener(type, e => {
  if (tip.isConnected && e.target.closest('[data-tip]')) hideTip();
});
document.addEventListener('keydown', e => { if (e.key === 'Escape' && tip.isConnected) hideTip(); });
document.addEventListener('scroll', () => { if (tip.isConnected) hideTip(); }, true);
window.addEventListener('resize', hideTip);

function route() {
  hideTip();
  const h = location.hash || '#/cs2';
  const menuEl = $('#menu'); if (menuEl) menuEl.hidden = true;
  current?.destroy?.(); current = null;
  if ($('#dlg').open) $('#dlg').close();
  // 页面使用事件委托，切换时同时移除旧页面注册的监听器。
  const previous = $('#view');
  const root = previous.cloneNode(false);
  previous.replaceWith(root);
  document.title = 'TraceMe — CS2 网络监测';
  let nav = 'summary';
  if (h.startsWith('#/cs2/matches')) { nav = 'cs2-matches'; current = cs2Matches.mount(root); }
  else if (h.startsWith('#/cs2/servers')) { nav = 'cs2-servers'; current = cs2Servers.mount(root); }
  else if (h.startsWith('#/cs2/evidence')) { nav = 'cs2-evidence'; current = cs2Evidence.mount(root); }
  else if (h.startsWith('#/cs2')) { nav = 'cs2'; current = cs2Live.mount(root); }
  else if (h.startsWith('#/t/')) { nav = 'target'; current = target.mount(root, decodeURIComponent(h.slice(4))); }
  else if (h.startsWith('#/apps')) { nav = 'apps'; const k = h.slice(6).replace(/^\//, ''); current = apps.mount(root, k ? decodeURIComponent(k) : null); }
  else if (h.startsWith('#/events')) { nav = 'events'; unread = 0; showCount(); current = events.mount(root); }
  else if (h.startsWith('#/alerts')) { nav = 'alerts'; current = alerts.mount(root); }
  else if (h.startsWith('#/settings')) { nav = 'settings'; current = settings.mount(root); }
  else current = summary.mount(root);

  $$('#nav a').forEach(a => a.classList.toggle('on', a.dataset.nav === nav));
  $$('#mobTabs a').forEach(a => a.classList.toggle('on', a.dataset.nav === nav));
  if (ADV_NAVS.has(nav)) { const adv = $('#sbAdv'); if (adv) adv.open = true; }
  window.scrollTo({ top: 0 });
}

function showCount() {
  const c = $('#evCount');
  if (!c) return;
  c.hidden = !unread;
  c.textContent = unread > 99 ? '99+' : unread;
}

function renderBanners() {
  const limited = store.targets.filter(t => t.method !== 'icmp' && !t.agent);
  const el = $('#banners');
  if (!store.system.elevated && limited.length) {
    el.innerHTML = `<div class="banner"><span class="grow"><b>${limited.length} 个 UDP/TCP 追踪目标</b>仅能探测到终点，无法读取中间路由地址：Windows 仅向管理员交付 ICMP “超时”消息。</span><button class="sm" id="bElev">以管理员身份重启</button></div>`;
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

// 侧边栏实时监测状态点
document.addEventListener('tm-cs2-status', e => {
  const dot = $('#sbLiveDot');
  if (!dot) return;
  const s = e.detail;
  const cls = !s || s.idleMode ? '' : s.diagnosis?.severity === 'bad' ? 'bad' : s.diagnosis?.severity === 'warn' ? 'warn' : 'good';
  dot.className = 'sb-dot ' + cls;
  dot.title = !s || s.idleMode ? '待机中' : s.cs2Running ? 'CS2 监测中' : '等待游戏';
});

function login() {
  if ($('#dlg').open) return;
  openDialog(`<div class="hd"><h2>需要访问令牌</h2></div><div class="bd">
      <p class="mute" style="margin:0">当前 TraceMe 实例已启用访问保护，请输入控制台输出的令牌或 <span class="mono">TRACEME_TOKEN</span>。</p>
      <label class="f">访问令牌<input name="token" type="password" autofocus autocomplete="current-password"></label></div>
      <div class="ft"><button class="primary" value="ok">登录</button></div>`,
    { onSubmit: async fd => { await post('/login', { token: fd.get('token') }); location.reload(); } });
}
document.addEventListener('tm-unauthorized', login);

$('#themeSeg')?.addEventListener('click', e => {
  const b = e.target.closest('button[data-theme]');
  if (!b) return;
  setTheme(b.dataset.theme);
  const label = { auto: '跟随系统', light: '浅色', dark: '深色' }[b.dataset.theme];
  toast('外观：' + label, 'info', 1500);
});
$('#mobThemeBtn')?.addEventListener('click', () => {
  const order = ['auto', 'light', 'dark'], next = order[(order.indexOf(lsGet('theme', 'auto')) + 1) % 3];
  setTheme(next);
  toast('外观：' + { auto: '跟随系统', light: '浅色', dark: '深色' }[next], 'info', 1500);
});
$('#btnGuide')?.addEventListener('click', openGuide);
$('#mobGuide')?.addEventListener('click', openGuide);
document.addEventListener('tm-settings', syncThemeSeg);
syncThemeSeg();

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
    if (e.message !== '需要登录验证') $('#view').innerHTML = `<div class="empty bad">无法连接到 TraceMe 服务：${esc(e.message)}</div>`;
    return;
  }
  const b = $('#adminBadge');
  const elevated = !!store.system.elevated;
  b.className = 'sb-pill ' + (elevated ? 'good' : 'warn');
  b.innerHTML = `<span class="dot ${elevated ? 'good' : 'warn'}"></span><span>${elevated ? '管理员权限' : '普通用户 · 点击提权'}</span>`;
  b.title = elevated ? '已启用 ETW UDP 采集与完整 UDP/TCP 逐跳探测' : '点击以管理员权限重启（捕获 CS2 游戏 UDP 流量需要）';
  b.disabled = elevated;
  b.onclick = () => { if (!elevated) elevate(); };

  document.addEventListener('tm-settings', async () => { try { store.settings = await get('/settings'); } catch { } });
  document.addEventListener('tm-targets', renderBanners);
  try { store.targets = await get('/targets'); } catch { }
  renderBanners(); startEventStream();
  addEventListener('hashchange', route); route();
}
boot();
