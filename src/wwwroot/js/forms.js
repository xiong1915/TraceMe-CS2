import { get, post, put, del } from './api.js';
import { esc, openDialog, store, toast, closeDialog } from './util.js';
import { SOUNDS, playSound, unlockAudio } from './sound.js';

const sleep = ms => new Promise(r => setTimeout(r, ms));

export async function elevate() {
  if (!confirm('TraceMe 将以管理员权限重启，Windows 会弹出 UAC 确认框。\n\n重启后会自动恢复监测。')) return;
  try { await post('/system/elevate'); } catch (e) { toast(e.message, 'warn'); return; }
  toast('正在以管理员权限重启…', 'info', 15000);
  for (let i = 0; i < 90; i++) {
    await sleep(1000);
    try { const s = await get('/system'); if (s.elevated) { location.reload(); return; } } catch { /* restarting */ }
  }
  toast('未能检测到提权后的实例，请检查 UAC 提示。', 'warn');
}

const INTERVALS = [[200, '0.2 s'], [500, '0.5 s'], [1000, '1 s'], [2000, '2 s'], [2500, '2.5 s'], [5000, '5 s'], [10000, '10 s'], [30000, '30 s'], [60000, '1 min'], [300000, '5 min'], [600000, '10 min']];

function intervalOptions(cur) {
  const list = INTERVALS.some(([v]) => v === cur) ? INTERVALS : [...INTERVALS, [cur, `${cur} ms`]].sort((a, b) => a[0] - b[0]);
  return list.map(([v, l]) => `<option value="${v}" ${v === cur ? 'selected' : ''}>${l}</option>`).join('');
}

const METHOD_HELP = {
  icmp: '使用 Windows ICMP 接口发送回显请求，无需管理员权限。',
  udp: '逐步增加 UDP 数据包的 TTL，沿途路由器可返回超时，目标可返回端口不可达。读取路由地址需要管理员权限。',
  tcp: '逐步增加 TCP SYN 探测的 TTL。读取路由地址需要管理员权限。',
};

export async function targetDialog(t = null) {
  const edit = !!t, c = t?.config ?? {};
  const v = (k, d) => c[k] ?? d;
  let ifaces = [];
  try { ifaces = await get('/system/interfaces'); } catch { /* optional */ }
  const method = v('method', 'icmp');
  const html = `
    <div class="hd"><h2>${edit ? '目标设置' : '添加目标'}</h2></div>
    <div class="bd">
      <div class="fgrid" style="grid-template-columns:2fr 1.4fr 1fr">
        <label class="f">主机名或 IP 地址<input name="host" required maxlength="253" value="${esc(v('host', ''))}" placeholder="8.8.8.8 或 example.com" autocomplete="off" ${edit ? '' : 'autofocus'}></label>
        <label class="f">显示名称（可选）<input name="name" maxlength="80" value="${esc(v('name', ''))}"></label>
        <label class="f">分组<input name="group" maxlength="60" value="${esc(v('group', ''))}" list="groups"></label>
      </div>
      <datalist id="groups">${[...new Set(store.targets.map(x => x.group).filter(Boolean))].map(g => `<option value="${esc(g)}">`).join('')}</datalist>
      <div class="col">
        <div class="seg" id="methodSeg" role="radiogroup" aria-label="追踪方式">
          ${['icmp', 'udp', 'tcp'].map(m => `<button type="button" data-m="${m}" class="${m === method ? 'on' : ''}" role="radio" aria-checked="${m === method}">${m.toUpperCase()}</button>`).join('')}
        </div>
        <input type="hidden" name="method" value="${method}">
        <div class="mute" id="methodHelp"></div>
        <div id="adminWarn" class="banner" hidden>
          <span class="grow">当前未以管理员身份运行。UDP 和 TCP 可探测目标，但无法显示沿途路由器的地址。</span>
          <button type="button" id="elevBtn">以管理员身份重启</button>
        </div>
      </div>
      <div class="fgrid">
        <label class="f">追踪间隔<select name="intervalMs">${intervalOptions(v('intervalMs', 1000))}</select></label>
        <label class="f">超时 (ms)<input name="timeoutMs" type="number" min="100" max="30000" value="${v('timeoutMs', 2000)}"></label>
        <label class="f">最大跳数<input name="maxHops" type="number" min="1" max="64" value="${v('maxHops', 30)}"></label>
        <label class="f">起始跳数<input name="startHop" type="number" min="1" max="64" value="${v('startHop', 1)}"></label>
      </div>
      <details ${edit ? '' : ''}><summary class="mute" style="cursor:pointer">高级数据包、DNS 和自动化选项</summary>
        <div class="col" style="margin-top:12px">
          <div class="fgrid">
            <label class="f">数据包大小（字节）<input name="packetSize" type="number" min="0" max="9000" value="${v('packetSize', 56)}"></label>
            <label class="f" data-for="udp tcp">目标端口<input name="port" type="number" min="0" max="65535" value="${v('port', 0) || ''}" placeholder="${method === 'udp' ? '33434' : '80'}"></label>
            <label class="f">逐跳间隔 (ms)<input name="interHopDelayMs" type="number" min="0" max="1000" value="${v('interHopDelayMs', 20)}"></label>
            <label class="f">TOS / DSCP 字节<input name="tos" type="number" min="0" max="255" value="${v('tos', 0)}" title="未配置相应的 QoS 策略时，Windows 可能忽略此设置"></label>
            <label class="f">源地址<select name="sourceAddress"><option value="">自动</option>${ifaces.map(i => `<option value="${esc(i.address)}" ${i.address === v('sourceAddress', '') ? 'selected' : ''}>${esc(i.address)} — ${esc(i.name)}</option>`).join('')}</select></label>
            <label class="f">自动停止前的追踪次数<input name="stopAfterRounds" type="number" min="1" value="${v('stopAfterRounds', '') ?? ''}"></label>
            <label class="f">自动停止前的运行时间（分钟）<input name="stopAfterMinutes" type="number" min="1" value="${v('stopAfterMinutes', '') ?? ''}"></label>
          </div>
          <div class="row">
            <label class="ck" data-for="icmp"><input type="checkbox" name="dontFragment" ${v('dontFragment', true) ? 'checked' : ''}> 禁止分片（ICMP）</label>
            <label class="ck"><input type="checkbox" name="resolveNames" ${v('resolveNames', true) ? 'checked' : ''}> 解析主机名</label>
            <label class="ck"><input type="checkbox" name="preferIPv6" ${v('preferIPv6', false) ? 'checked' : ''}> 优先使用 IPv6</label>
          </div>
          <fieldset><legend>远程代理（可选）</legend>
            <div class="fgrid" style="grid-template-columns:2fr 1.4fr auto;align-items:end">
              <label class="f">代理地址<input name="agentUrl" value="${esc(v('agentUrl', ''))}" placeholder="http://agent-host:5055"></label>
              <label class="f">代理令牌<input name="agentToken" type="password" value="${esc(v('agentToken', ''))}" autocomplete="off"></label>
              <button type="button" id="agentTest">测试</button>
            </div>
            <div class="mute" style="margin-top:6px">探测在代理端执行，结果显示在本机。每次请求都会携带令牌，请仅在可信网络中使用。</div>
          </fieldset>
        </div>
      </details>
    </div>
    <div class="ft">
      ${edit ? '<button type="submit" value="delete" class="danger">删除目标</button><span class="spacer"></span>' : ''}
      <button type="submit" value="cancel" formnovalidate>取消</button>
      <button type="submit" value="save" class="primary">${edit ? '保存' : '开始追踪'}</button>
    </div>`;
  return openDialog(html, {
    onMount: (d, form) => {
      const sync = m => {
        form.method.value = m;
        form.querySelectorAll('#methodSeg button').forEach(b => { const on = b.dataset.m === m; b.classList.toggle('on', on); b.setAttribute('aria-checked', on); });
        d.querySelector('#methodHelp').textContent = METHOD_HELP[m];
        d.querySelectorAll('[data-for]').forEach(el => { const on = el.dataset.for.split(' ').includes(m); el.style.opacity = on ? 1 : .4; el.querySelectorAll('input').forEach(i => i.disabled = !on); });
        d.querySelector('#adminWarn').hidden = m === 'icmp' || store.system.elevated;
      };
      form.querySelectorAll('#methodSeg button').forEach(b => b.onclick = () => sync(b.dataset.m));
      sync(method);
      d.querySelector('#elevBtn').onclick = () => { closeDialog(); elevate(); };
      d.querySelector('#agentTest').onclick = async () => {
        try { const r = await post('/agent-test', { url: form.agentUrl.value, token: form.agentToken.value }); toast(`代理连接成功 — ${r.machine} v${r.version}${r.elevated ? '（管理员）' : ''}`, 'info'); }
        catch (e) { toast('代理测试失败：' + e.message, 'warn'); }
      };
    },
    onSubmit: async (fd, action) => {
      if (action === 'delete') {
        if (!confirm(`删除 ${t.displayName} 和全部历史记录？`)) return false;
        await del('/targets/' + t.id); return { deleted: true };
      }
      const n = k => { const x = fd.get(k); return x === null || x === '' ? undefined : Number(x); };
      const cfg = {
        host: fd.get('host'), name: fd.get('name'), group: fd.get('group'), method: fd.get('method'),
        intervalMs: n('intervalMs'), timeoutMs: n('timeoutMs'), maxHops: n('maxHops'), startHop: n('startHop'),
        packetSize: n('packetSize'), port: n('port') ?? 0, interHopDelayMs: n('interHopDelayMs'), tos: n('tos') ?? 0,
        sourceAddress: fd.get('sourceAddress') || null, stopAfterRounds: n('stopAfterRounds') ?? null, stopAfterMinutes: n('stopAfterMinutes') ?? null,
        dontFragment: fd.has('dontFragment') || fd.get('method') !== 'icmp', resolveNames: fd.has('resolveNames'), preferIPv6: fd.has('preferIPv6'),
        agentUrl: fd.get('agentUrl') || null, agentToken: fd.get('agentToken') || null,
      };
      return edit ? put('/targets/' + t.id, cfg) : post('/targets', cfg);
    },
  });
}

// ------------------------------------------------------------------ alert rules

const METRICS = {
  avg: ['平均延迟', 'ms', true], max: ['最大延迟', 'ms', true], last: ['最近延迟', 'ms', true],
  jitter: ['抖动', 'ms', true], loss: ['丢包率', '%', true], noresponse: ['全部无响应', '', false],
  mos: ['MOS（语音质量）', '', true], routechange: ['路由变化', '', false],
};

export async function alertDialog(rule = null, prefill = {}) {
  const edit = !!rule?.id;
  const r = { name: '新建告警', enabled: true, targetId: null, scope: 'destination', hop: 1, metric: 'avg', op: '>', value: 100, samples: 10, consecutiveRounds: 1, notifyOnClear: true, repeatMinutes: 0, actions: [{ type: 'toast' }], ...(rule ?? {}), ...prefill };
  const act = type => r.actions.find(a => a.type === type);
  const allowExec = store.settings.allowExec;
  const html = `
    <div class="hd"><h2>${edit ? '编辑告警' : '新建告警'}</h2></div>
    <div class="bd">
      <div class="fgrid" style="grid-template-columns:2fr 2fr">
        <label class="f">名称<input name="name" required value="${esc(r.name)}"></label>
        <label class="f">适用范围<select name="targetId"><option value="">全部目标</option>${store.targets.map(t => `<option value="${t.id}" ${t.id === r.targetId ? 'selected' : ''}>${esc(t.displayName)}</option>`).join('')}</select></label>
      </div>
      <fieldset><legend>触发条件</legend>
        <div class="fgrid">
          <label class="f">监测对象<select name="scope"><option value="destination">目标地址</option><option value="any">任意一跳</option><option value="hop">指定跳点</option></select></label>
          <label class="f" id="hopF">跳数<input name="hop" type="number" min="1" max="64" value="${r.hop}"></label>
          <label class="f">指标<select name="metric">${Object.entries(METRICS).map(([k, [l]]) => `<option value="${k}">${l}</option>`).join('')}</select></label>
          <label class="f" id="opF">比较方式<select name="op"><option value=">">高于</option><option value="<">低于</option></select></label>
          <label class="f" id="valF"><span>阈值 <span id="unit"></span></span><input name="value" type="number" step="any" value="${r.value}"></label>
          <label class="f" id="smpF">最近样本数<input name="samples" type="number" min="1" max="600" value="${r.samples}"></label>
          <label class="f">连续满足条件的追踪次数<input name="consecutiveRounds" type="number" min="1" max="600" value="${r.consecutiveRounds}"></label>
          <label class="f">持续告警时重复通知的间隔（分钟，0 表示关闭）<input name="repeatMinutes" type="number" min="0" value="${r.repeatMinutes}"></label>
        </div>
        <div class="row" style="margin-top:10px"><label class="ck"><input type="checkbox" name="notifyOnClear" ${r.notifyOnClear ? 'checked' : ''}> 恢复正常时也通知</label>
        <label class="ck"><input type="checkbox" name="enabled" ${r.enabled ? 'checked' : ''}> Enabled</label></div>
      </fieldset>
      <fieldset><legend>通知方式</legend><div class="col">
        <label class="ck"><input type="checkbox" name="a_toast" ${act('toast') ? 'checked' : ''}> 在 TraceMe 中显示通知</label>
        <div class="row"><label class="ck"><input type="checkbox" name="a_sound" ${act('sound') ? 'checked' : ''}> 播放提示音</label>
          <select name="sound">${SOUNDS.map(s => `<option value="${s}" ${act('sound')?.sound === s ? 'selected' : ''}>${({sonar:'声呐',bell:'铃声',buzzer:'蜂鸣',goblet:'玻璃杯',tibetan:'颂钵'})[s]}</option>`).join('')}</select><button type="button" class="sm" id="snd">▶</button></div>
        <label class="ck"><input type="checkbox" name="a_email" ${act('email') ? 'checked' : ''}> 发送邮件（请先配置邮件服务器）</label>
        <div class="fgrid" data-sub="email"><label class="f">收件人<input name="email_to" value="${esc(act('email')?.to ?? '')}" placeholder="me@example.com, team@example.com"></label><label class="f">主题<input name="email_subject" value="${esc(act('email')?.subject ?? '')}" placeholder="[TraceMe] {message}"></label></div>
        <label class="ck"><input type="checkbox" name="a_webhook" ${act('webhook') ? 'checked' : ''}> 调用网络回调 (HTTP POST, JSON)</label>
        <div class="col" data-sub="webhook"><label class="f">URL<input name="wh_url" value="${esc(act('webhook')?.url ?? '')}" placeholder="https://hooks.example.com/…"></label>
          <label class="f">请求正文模板（可选 JSON），可用变量 {message} {target} {host} {hop} {hopHost} {metric} {value} {threshold} {state} {rule} {time}<textarea name="wh_body" rows="2">${esc(act('webhook')?.body ?? '')}</textarea></label></div>
        <label class="ck" title="${allowExec ? '' : '请先在设置的安全选项中启用'}"><input type="checkbox" name="a_exec" ${act('exec') ? 'checked' : ''} ${allowExec ? '' : 'disabled'}> 运行程序 ${allowExec ? '' : '（已在安全设置中禁用）'}</label>
        <div class="fgrid" data-sub="exec"><label class="f">程序<input name="ex_path" value="${esc(act('exec')?.path ?? '')}" placeholder="C:\\Tools\\notify.exe"></label><label class="f">参数<input name="ex_args" value="${esc(act('exec')?.args ?? '')}" placeholder='"{message}" {hop}'></label></div>
        <label class="ck"><input type="checkbox" name="a_script" ${act('script') ? 'checked' : ''}> 在沙箱中执行脚本（可用 <code>notify(text)</code> 和 <code>log(text)</code>）</label>
        <div data-sub="script"><textarea name="sc_body" rows="4" placeholder="if (Value > 200) notify('延迟过高的跳点 ' + Hop);">${esc(act('script')?.script ?? '')}</textarea></div>
      </div></fieldset>
    </div>
    <div class="ft">
      <span class="spacer"></span>
      <button type="submit" value="cancel" formnovalidate>取消</button>
      <button type="submit" value="save" class="primary">保存告警</button>
    </div>`;
  return openDialog(html, {
    onMount: (d, form) => {
      form.scope.value = r.scope; form.metric.value = r.metric; form.op.value = r.op;
      const sync = () => {
        const m = form.metric.value, meta = METRICS[m];
        d.querySelector('#unit').textContent = meta[1] ? `(${meta[1]})` : '';
        d.querySelector('#valF').hidden = d.querySelector('#opF').hidden = !meta[2];
        d.querySelector('#smpF').hidden = m === 'routechange';
        d.querySelector('#hopF').hidden = form.scope.value !== 'hop';
        form.scope.querySelector('option[value=any]').disabled = m === 'mos';
        if (m === 'mos') { form.scope.value = 'destination'; d.querySelector('#hopF').hidden = true; }
        d.querySelectorAll('[data-sub]').forEach(el => { const on = form['a_' + { email: 'email', webhook: 'webhook', exec: 'exec', script: 'script' }[el.dataset.sub]].checked; el.style.display = on ? '' : 'none'; });
      };
      form.addEventListener('change', sync); sync();
      d.querySelector('#snd').onclick = () => { unlockAudio(); if (!playSound(form.sound.value)) toast('请先与页面交互以允许播放声音', 'warn'); };
    },
    onSubmit: async fd => {
      const actions = [];
      if (fd.has('a_toast')) actions.push({ type: 'toast' });
      if (fd.has('a_sound')) actions.push({ type: 'sound', sound: fd.get('sound') });
      if (fd.has('a_email')) actions.push({ type: 'email', to: fd.get('email_to'), subject: fd.get('email_subject') || null });
      if (fd.has('a_webhook')) actions.push({ type: 'webhook', url: fd.get('wh_url'), body: fd.get('wh_body') || null });
      if (fd.has('a_exec')) actions.push({ type: 'exec', path: fd.get('ex_path'), args: fd.get('ex_args') });
      if (fd.has('a_script')) actions.push({ type: 'script', script: fd.get('sc_body') });
      const body = {
        name: fd.get('name'), enabled: fd.has('enabled'), targetId: fd.get('targetId') || null, scope: fd.get('scope'),
        hop: Number(fd.get('hop')), metric: fd.get('metric'), op: fd.get('op'), value: Number(fd.get('value')),
        samples: Number(fd.get('samples')), consecutiveRounds: Number(fd.get('consecutiveRounds')),
        notifyOnClear: fd.has('notifyOnClear'), repeatMinutes: Number(fd.get('repeatMinutes')), actions,
      };
      return edit ? put('/alerts/' + rule.id, body) : post('/alerts', body);
    },
  });
}

// ------------------------------------------------------------------ app watch rules

export async function appRuleDialog(rule = null, prefill = {}) {
  const edit = !!rule?.id;
  const r = { processName: '', label: '', method: 'icmp', maxServers: 3, minPps: 5, includeTcp: false, useServerPort: false, intervalMs: 1000, onExit: 'pause', enabled: true, ...(rule ?? {}), ...prefill };
  let games = [], running = [];
  try { [games, running] = await Promise.all([get('/apps/games'), get('/apps?all=true').then(x => x.apps)]); } catch { /* suggestions are optional */ }
  const names = new Map();
  for (const g of games) names.set(g.exe, g.name);
  for (const a of running) if (!names.has(a.key)) names.set(a.key, a.friendly || (a.running ? '正在运行' : ''));
  const html = `
    <div class="hd"><h2>${edit ? '监测设置' : '监测应用'}</h2></div>
    <div class="bd">
      <p class="mute" style="margin:0">应用运行期间，TraceMe 会追踪与游戏通信的服务器，帮助区分本地、运营商、跨网线路和服务器问题。应用关闭时自动保存报告。</p>
      <div class="fgrid" style="grid-template-columns:2fr 2fr">
        <label class="f">程序文件名<input name="processName" required list="exes" value="${esc(r.processName)}" placeholder="cod.exe" ${edit ? 'readonly' : 'autofocus'} autocomplete="off"></label>
        <label class="f">显示名称（可选）<input name="label" maxlength="60" value="${esc(r.label ?? '')}" placeholder="Call of Duty"></label>
      </div>
      <datalist id="exes">${[...names].map(([k, v]) => `<option value="${esc(k)}">${esc(v)}</option>`).join('')}</datalist>
      <fieldset><legend>服务器追踪方式</legend>
        <div class="fgrid">
          <label class="f">探测方式<select name="method"><option value="icmp">ICMP（探测服务器）</option><option value="udp">UDP（游戏端口）</option><option value="tcp">TCP</option></select></label>
          <label class="f">同时追踪的服务器数<input name="maxServers" type="number" min="1" max="10" value="${r.maxServers}"></label>
          <label class="f">游戏服务器最低每秒包数<input name="minPps" type="number" min="0.5" step="0.5" value="${r.minPps}" title="忽略低于此速率的 UDP 端点，如保活和聊天流量"></label>
          <label class="f">追踪间隔<select name="intervalMs"><option value="500">0.5 s</option><option value="1000">1 s</option><option value="2000">2 s</option><option value="5000">5 s</option></select></label>
        </div>
        <div class="mute" style="margin-top:6px">部分游戏服务器不响应 ICMP，可尝试用游戏端口进行 UDP 探测。路径只能显示到最后一个响应的路由器。</div>
        <div class="row" style="margin-top:8px"><label class="ck"><input type="checkbox" name="useServerPort" ${r.useServerPort ? 'checked' : ''}> 探测游戏实际使用的端口 (UDP/TCP)</label>
          <label class="ck"><input type="checkbox" name="includeTcp" ${r.includeTcp ? 'checked' : ''}> 同时追踪活跃的非网页 TCP 连接</label></div>
      </fieldset>
      <div class="fgrid"><label class="f">应用退出时<select name="onExit"><option value="pause">暂停追踪并保留历史</option><option value="keep">继续追踪</option><option value="delete">删除追踪并保留报告</option></select></label></div>
      <label class="ck"><input type="checkbox" name="enabled" ${r.enabled ? 'checked' : ''}> 自动监测</label>
    </div>
    <div class="ft">${edit ? '<button type="submit" value="delete" class="danger" formnovalidate>移除规则</button><span class="spacer"></span>' : ''}
      <button type="submit" value="cancel" formnovalidate>取消</button><button type="submit" value="save" class="primary">${edit ? '保存' : '开始监测'}</button></div>`;
  return openDialog(html, {
    onMount: (d, form) => { form.method.value = r.method; form.intervalMs.value = String(r.intervalMs); form.onExit.value = r.onExit; },
    onSubmit: async (fd, action) => {
      if (action === 'delete') { if (!confirm('移除此监测规则？已有追踪和会话记录将保留。')) return false; await del('/apps/rules/' + rule.id); return { deleted: true }; }
      const body = {
        processName: fd.get('processName'), label: fd.get('label') || null, method: fd.get('method'), maxServers: Number(fd.get('maxServers')),
        minPps: Number(fd.get('minPps')), intervalMs: Number(fd.get('intervalMs')), onExit: fd.get('onExit'),
        useServerPort: fd.has('useServerPort'), includeTcp: fd.has('includeTcp'), enabled: fd.has('enabled'),
      };
      return edit ? put('/apps/rules/' + rule.id, body) : post('/apps/rules', body);
    },
  });
}
