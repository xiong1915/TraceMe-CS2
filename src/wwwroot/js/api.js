const messages = new Map(Object.entries({
  'Agent URL must be http(s).':'代理地址须使用 HTTP 或 HTTPS。',
  'Already running as administrator.':'已使用管理员权限运行。',
  'Changing the Windows Firewall needs administrator rights. Restart TraceMe as administrator first.':'修改防火墙需要管理员权限，请以管理员身份重新启动 TraceMe。',
  'Comment text is required (max 2000 characters).':'请输入备注，最多 2000 个字符。',
  'Elevation was cancelled.':'已取消申请管理员权限。',
  'host required':'请输入主机地址', 'invalid address':'地址无效', 'invalid gsi payload':'游戏状态数据无效',
  'lookup timed out':'查询超时', 'No session is running for this app.':'此应用当前没有监测任务。',
  'Remote access is off.':'远程访问已关闭。', 'Target limit (100) reached.':'监测目标已达到 100 个的上限。',
  'The listen address was set by start-up options (--url or TRACEME_URL). Change those instead.':'请在启动参数 --url 或环境变量 TRACEME_URL 中更改监听地址。',
  'The token was set by start-up options (--token or TRACEME_TOKEN).':'访问令牌由启动参数 --token 或环境变量 TRACEME_TOKEN 设置。',
  'unauthorized':'未获授权', 'Unknown trace method.':'无法识别追踪方式。', 'wrong token':'访问令牌错误'
}));

/** Thin fetch wrapper. State-changing calls carry X-TraceMe, which the server requires as a CSRF defence. */
export async function api(path, { method = 'GET', body, signal } = {}) {
  const res = await fetch('/api' + path, {
    method, signal,
    headers: { 'X-TraceMe': '1', ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}) },
    body: body !== undefined ? JSON.stringify(body) : undefined,
  }).catch(error => {
    if (error.name === "AbortError") throw error;
    throw new Error("无法连接到本机监测服务，请检查服务是否正在运行");
  });
  if (res.status === 401) { document.dispatchEvent(new CustomEvent('tm-unauthorized')); throw new Error('需要登录验证'); }
  if (res.status === 204) return null;
  let data = null;
  const text = await res.text();
  try { data = text ? JSON.parse(text) : null; } catch { data = text; }
  if (!res.ok) {
    const msg = (data && data.error) || (typeof data === 'string' && data) || `请求失败（状态码 ${res.status}）`;
    throw new Error(messages.get(msg) || msg);
  }
  return data;
}
export const get = (p, o) => api(p, o);
export const post = (p, body, o) => api(p, { method: 'POST', body: body ?? {}, ...o });
export const put = (p, body) => api(p, { method: 'PUT', body });
export const del = p => api(p, { method: 'DELETE' });
