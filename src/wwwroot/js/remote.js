import { get, post } from './api.js';
import { $, esc, toast } from './util.js';

const sleep = ms => new Promise(r => setTimeout(r, ms));
const isLocal = () => ['127.0.0.1', 'localhost', '[::1]'].includes(location.hostname);

/** Waits for the restarted server, then reloads. */
async function afterRestart(msg) {
  toast(msg, 'info', 20000);
  await sleep(1500);
  for (let i = 0; i < 60; i++) {
    try { await get('/system'); location.reload(); return; } catch (e) { if (e.message === '需要登录验证') { location.reload(); return; } }
    await sleep(1000);
  }
  toast('TraceMe 未能重新启动，请从开始菜单手动启动。', 'warn', 15000);
}

/** The "Remote access" panel of the settings page: view TraceMe from a phone or another computer on the same network. */
export async function mountRemote(box) {
  let r, qrAddr = '', qrToken = true, reveal = false;
  async function load() {
    try { r = await get('/system/remote'); } catch (e) { box.innerHTML = `<div class="mute">${esc(e.message)}</div>`; return; }
    if (!qrAddr) qrAddr = (r.addresses.find(a => a.primary) || r.addresses[0] || {}).address || '';
    draw();
  }

  function draw() {
    const intro = `<p class="mute" style="margin:0">在同一局域网（Wi-Fi）的手机或其他电脑上打开 TraceMe。通信为明文 HTTP 并使用访问令牌保护，请仅在可信网络启用。</p>`;
    if (!r.active) {
      if (!r.managed) { box.innerHTML = `${intro}<div class="mute">当前监听地址由启动参数固定，无法在此修改。</div>`; return; }
      box.innerHTML = `${intro}
        <div class="row"><button class="primary" type="button" id="rOn">开启局域网访问…</button>
          <span class="mute">开启后将重启 TraceMe${r.firewall.canManage ? ' 并添加专用网络防火墙放行规则' : ''}。</span></div>
        ${r.firewall.canManage ? '' : '<div class="mute">当前非管理员权限，如需跨设备访问请自行放行防火墙端口。</div>'}`;
      $('#rOn', box).onclick = enable;
      return;
    }
    const sel = r.addresses.length > 1
      ? `<label class="f" style="max-width:360px">本机地址<select id="rAddr">${r.addresses.map(a => `<option value="${esc(a.address)}" ${a.address === qrAddr ? 'selected' : ''}>${esc(a.address)} — ${esc(a.name)}${a.virtual ? ' (virtual)' : ''}</option>`).join('')}</select></label>` : '';
    const cur = r.addresses.find(a => a.address === qrAddr);
    const url = cur ? cur.url : '';
    const q = `/api/system/remote/qr?addr=${encodeURIComponent(qrAddr)}${qrToken ? '&token=1' : ''}&_=${Date.now() % 100000}`;
    box.innerHTML = `${intro}
      <div class="rgrid">
        <div class="col" style="gap:10px">
          <div><b class="good">远程访问已开启。</b> 使用手机扫描二维码${qrToken ? '（扫码即可登录）' : ''}，或打开以下地址</div>
          ${url ? `<div class="mono" style="font-size:16px;word-break:break-all"><a href="${esc(url)}">${esc(url)}</a></div>` : '<div class="bad">未找到网络地址，请连接无线或有线网络。</div>'}
          ${sel}
          <label class="ck"><input type="checkbox" id="rQrTok" ${qrToken ? 'checked' : ''}> 二维码包含访问令牌（任何能看到二维码的人都可以登录）</label>
          <div class="row"><span class="mute">访问令牌</span> <span class="mono" id="rTok">${reveal ? esc(r.token) : '••••••••••••••••'}</span>
            <button type="button" class="sm" id="rShow">${reveal ? '隐藏' : '显示'}</button><button type="button" class="sm" id="rCopy">复制</button><button type="button" class="sm" id="rNew">新建令牌</button></div>
          <div class="row"><span class="mute">Windows 防火墙</span>
            ${r.firewall.exists ? '<span class="good">已允许专用网络访问</span>' : '<span class="bad">尚未配置规则</span>'}
            ${r.firewall.canManage ? `<button type="button" class="sm" id="rFw">${r.firewall.exists ? '移除规则' : '立即允许'}</button>` : '<span class="mute">（需要管理员权限）</span>'}</div>
          <div class="mute">若手机无法连接，请检查是否连接同一无线网络、Windows 网络类型是否为专用，以及路由器是否启用了访客网络隔离。</div>
          <div class="row">${r.managed ? '<button type="button" class="danger" id="rOff">关闭远程访问</button>' : '<span class="mute">由启动参数控制，请修改启动参数以关闭。</span>'}</div>
        </div>
        ${cur ? `<div class="qrbox"><img src="${q}" alt="手机访问 TraceMe 的二维码" width="200" height="200"></div>` : ''}
      </div>`;
    $('#rAddr', box)?.addEventListener('change', e => { qrAddr = e.target.value; draw(); });
    $('#rQrTok', box).onchange = e => { qrToken = e.target.checked; draw(); };
    $('#rShow', box).onclick = () => { reveal = !reveal; draw(); };
    $('#rCopy', box).onclick = async () => { try { await navigator.clipboard.writeText(r.token); toast('已复制令牌', 'info', 1500); } catch { toast('此处无法自动复制，请点击显示后手动复制。', 'warn'); } };
    $('#rNew', box).onclick = newToken;
    $('#rFw', box)?.addEventListener('click', async () => {
      try { await post('/system/remote/firewall', { allow: !r.firewall.exists }); toast(r.firewall.exists ? '已移除防火墙规则' : 'Windows 防火墙已允许专用网络访问', 'info'); load(); } catch (e) { toast(e.message, 'warn'); }
    });
    $('#rOff', box)?.addEventListener('click', disable);
  }

  async function enable() {
    if (!confirm('开启远程访问？\n\nTraceMe 将重启并监听局域网。局域网内持有访问令牌的人都可以查看和控制 TraceMe。连接未经加密，请仅在可信网络使用。')) return;
    try {
      const res = await post('/system/remote', { enabled: true });
      if (res.note) toast(res.note, 'warn', 15000);
      await afterRestart('正在重启 TraceMe 并启用远程访问…');
    } catch (e) { toast(e.message, 'warn'); }
  }
  async function disable() {
    if (!confirm('关闭远程访问？其他设备将无法连接本机。')) return;
    try {
      await post('/system/remote', { enabled: false });
      if (!isLocal()) { toast('远程访问已关闭，此设备无法继续连接。', 'info', 30000); return; }
      await afterRestart('正在重启 TraceMe…');
    } catch (e) { toast(e.message, 'warn'); }
  }
  async function newToken() {
    if (!confirm('生成新访问令牌？所有已登录设备（包括手机）都需要重新登录。')) return;
    try { await post('/system/remote/token'); if (!isLocal()) { toast('已生成新令牌，请使用新令牌重新登录。', 'info', 30000); return; } await afterRestart('正在使用新令牌重启…'); }
    catch (e) { toast(e.message, 'warn'); }
  }

  await load();
}
