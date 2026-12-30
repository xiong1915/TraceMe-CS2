import { get, post, put } from './api.js';
import { $, $$, esc, store, toast, download, lsGet, lsSet, applyTheme, copyText } from './util.js';
import { setSoundEnabled } from './sound.js';
import { elevate } from './forms.js';
import { mountRemote } from './remote.js';

function colBlock(c) {
  return `<fieldset data-col="${esc(c.id)}"><legend>${esc(c.name)}</legend>
    <div class="fgrid colgrid">
      <label class="f">列名<input data-f="name" value="${esc(c.name)}" maxlength="30"></label>
      <label class="f">小数位<input data-f="decimals" type="number" min="0" max="6" value="${c.decimals}"></label>
      <label class="ck"><input type="checkbox" data-f="visible" ${c.visible !== false ? 'checked' : ''}> 显示</label>
      <button type="button" class="danger sm" data-act="rm">移除</button>
    </div>
    <label class="f" style="margin-top:8px">JavaScript 函数体（返回数值或文本）<textarea data-f="script" rows="5" spellcheck="false">${esc(c.script)}</textarea></label>
    <div class="row" style="margin-top:6px"><button type="button" class="sm" data-act="test">使用示例值测试</button><span class="mute" data-out></span></div>
  </fieldset>`;
}

export function mount(root) {
  let dead = false, s = null, cs2 = null, storage = null, gsi = null;
  root.innerHTML = '<div class="empty">加载中…</div>';

  async function load() {
    const [settings, system, cs2Cfg, stInfo, gsiSt] = await Promise.all([
      get('/settings'), get('/system'), get('/cs2/config'), get('/cs2/storage'), get('/cs2/gsi/status')
    ]);
    s = settings; store.system = system; cs2 = cs2Cfg; storage = stInfo; gsi = gsiSt;
    if (dead) return; render(system);
  }

  function render(system) {
    root.innerHTML = `<form id="f" class="col" style="gap:14px">
      <div class="row"><h2 class="grow">系统与监测设置</h2><button class="primary" type="submit">保存全部设置</button></div>

      <section class="panel"><div class="hd"><h3>CS2 完美平台监测设置</h3><span class="spacer"></span>
        <span class="badge ${gsi.level === 'A' ? 'good' : gsi.level === 'B' ? 'good' : gsi.level === 'C' ? 'warn' : 'bad'}">数据源 ${esc(gsi.level)} 级</span></div>
      <div class="bd col">
        <div class="row">
          <label class="ck"><input type="checkbox" id="cs2En" ${cs2.enabled ? 'checked' : ''}> 启用 CS2 自动监测</label>
          <label class="ck"><input type="checkbox" id="cs2Gw" ${cs2.probeGateway ? 'checked' : ''}> 同步探测本地默认网关</label>
          <label class="ck"><input type="checkbox" id="cs2Log" ${cs2.readConsoleLog ? 'checked' : ''}> 只读追踪 console.log</label>
          <label class="ck"><input type="checkbox" id="cs2NotifyA" ${cs2.notifyOnAnomaly ? 'checked' : ''}> 异常时桌面通知</label>
          <label class="ck"><input type="checkbox" id="cs2NotifyM" ${cs2.notifyOnMatchEnd ? 'checked' : ''}> 对局结束报告通知</label>
          <label class="ck"><input type="checkbox" id="cs2Tray" ${cs2.enableTray ? 'checked' : ''}> 挂载系统托盘图标</label>
          <label class="ck"><input type="checkbox" id="cs2Auto" ${cs2.autoStart ? 'checked' : ''}> 开机自动启动（可选）</label>
        </div>
        <div class="fgrid">
          <label class="f">监测采样间隔 (ms)<input id="cs2Int" type="number" min="1000" max="10000" value="${cs2.sampleIntervalMs}"></label>
          <label class="f">闲置轮询间隔 (ms)<input id="cs2Idle" type="number" min="1000" max="15000" value="${cs2.idlePollMs}"></label>
          <label class="f">自动路由探测协议<select id="cs2Method"><option value="icmp">ICMP（兼容性最好）</option><option value="udp">UDP（指向游戏端口）</option><option value="tcp">TCP</option></select></label>
          <label class="f">国内参考节点 IP<input id="cs2Ref" value="${esc(cs2.referenceHost)}"></label>
          <label class="f">高延迟阈值 (ms)<input id="cs2HighLat" type="number" value="${cs2.highLatencyMs}"></label>
          <label class="f">延迟突增增量 (ms)<input id="cs2SpkD" type="number" value="${cs2.latencySpikeDeltaMs}"></label>
          <label class="f">探测丢包警告 (%)<input id="cs2PLoss" type="number" step="0.1" value="${cs2.probeLossWarnPct}"></label>
          <label class="f">游戏丢包警告 (%)<input id="cs2GLoss" type="number" step="0.1" value="${cs2.gameLossWarnPct}"></label>
          <label class="f">抖动警告阈值 (ms)<input id="cs2Jit" type="number" step="0.5" value="${cs2.jitterWarnMs}"></label>
          <label class="f">UDP 最大间隔警告 (ms)<input id="cs2Iat" type="number" value="${cs2.udpIatGapWarnMs}"></label>
          <label class="f">异常持续触发 (秒)<input id="cs2Sus" type="number" min="1" max="60" value="${cs2.anomalySustainSeconds}"></label>
          <label class="f">断线重连合并窗口 (秒)<input id="cs2Rec" type="number" min="30" max="1800" value="${cs2.reconnectWindowSeconds}"></label>
        </div>
        <fieldset><legend>GSI 官方状态源与可选 -condebug 日志引导</legend>
          <div class="col" style="gap:8px;font-size:13px">
            <div><b>CS2 安装目录：</b><span class="mono">${esc(gsi.cs2InstallDir || '未自动检测到')}</span></div>
            <div><b>GSI 配置文件：</b>${gsi.gsiInstalled ? `<span class="good">已安装</span> <span class="mono mute">${esc(gsi.gsiConfigPath || '')}</span>` : '<span class="warn">未安装</span>'} · 回调状态：${gsi.gsiActive ? '<span class="good">在线接收中</span>' : '<span class="mute">等待 CS2 启动回调</span>'}</div>
            <div class="row">
              <input id="cs2DirIn" placeholder="如自动检测失败可手动填 CS2 根目录" value="${esc(gsi.cs2InstallDir || '')}" style="width:320px">
              <button type="button" class="sm primary" id="btnGsiInstall">确认并写入 GSI 配置</button>
              <span class="mute">（仅写入官方 gamestate_integration_traceme.cfg，不改游戏文件/启动参数）</span>
            </div>
            <div><b>console.log 状态：</b>${gsi.consoleLogAvailable ? `<span class="good">已检测到</span> <span class="mono mute">${esc(gsi.consoleLogPath || '')}</span>` : '<span class="mute">未检测到（未开启 -condebug 时游戏自身丢包/Tick 遗漏显示为「不可用」）</span>'}</div>
            <div class="row">
              <span class="mute">如需获取游戏自身遥测，请在 Steam → CS2 属性 → 启动选项中<b>自行手动添加</b>：</span>
              <code class="mono" style="background:var(--panel2);padding:2px 6px;border-radius:4px">-condebug</code>
              <button type="button" class="sm" id="btnCopyCondebug">复制 -condebug</button>
            </div>
            <label class="f">自定义 console.log 路径（可选）<input id="cs2LogPath" value="${esc(cs2.customConsoleLogPath || '')}" placeholder="留空则自动使用 CS2 安装目录\\game\\csgo\\console.log"></label>
          </div>
        </fieldset>
        <fieldset><legend>可选轻量 PCAPNG 抓包（默认关闭）</legend>
          <div class="row">
            <label class="ck"><input type="checkbox" id="cs2Pcap" ${cs2.enablePcap ? 'checked' : ''}> 启用元数据 PCAPNG 记录</label>
            <label class="f" style="flex-direction:row;align-items:center;gap:6px">空间上限 (MB)<input id="cs2PcapMb" type="number" min="10" max="2048" value="${cs2.pcapMaxMb}" style="width:90px"></label>
          </div>
          <div class="mute" style="margin-top:4px;font-size:12px">说明：Windows ETW 仅提供 IP/端口/方向/包长/时间戳元数据，不含游戏载荷；单文件满 20MB 自动轮转，超过总上限自动清理最旧文件。</div>
        </fieldset>
      </div></section>

      <section class="panel"><div class="hd"><h3>数据存储位置（默认 D 盘）与空间清理</h3></div><div class="bd col">
        <div class="row">
          <label class="f grow">数据保存目录（数据库、报告、证据与可选抓包）<input id="dataDirIn" class="mono" value="${esc(storage.dataDir)}"></label>
          <button type="button" id="btnSaveDataDir" style="margin-top:18px">保存路径配置</button>
        </div>
        <div class="mute">当前占用：总计 <b>${storage.totalMb} MB</b>（数据库 ${storage.dbMb} MB · 报告 ${storage.reportsMb} MB · 抓包 ${storage.pcapMb} MB）· 历史对局 ${storage.matchCount} 场 · 异常证据 ${storage.anomalyCount} 条 · DB Schema v${esc(storage.schemaVersion)}</div>
        <div class="fgrid">
          <label class="f">CS2 对局保留天数<input id="cs2RetDays" type="number" min="1" max="3650" value="${cs2.retentionDays}"></label>
          <label class="f">数据目录空间上限 (MB)<input id="cs2MaxMb" type="number" min="100" max="50000" value="${cs2.maxStorageMb}"></label>
          <label class="f">通用探测历史保留 (天)<input name="retentionDays" type="number" min="1" max="3650" value="${s.retentionDays}"></label>
        </div>
        <div class="row">
          <button type="button" id="btnCleanup" class="danger">立即按策略清理过期数据</button>
          <button type="button" id="wsExport">导出目标与设置…</button>
          <button type="button" id="wsImport">导入…</button><input type="file" id="wsFile" accept="application/json" hidden>
          <span class="mute">导出文件不包含任何密码或令牌。</span>
        </div>
      </div></section>

      <section class="panel"><div class="hd"><h3>外观与通用阈值</h3></div><div class="bd col">
        <div class="fgrid">
          <label class="f">界面主题<select id="theme"><option value="auto">跟随系统</option><option value="light">浅色</option><option value="dark">深色</option></select></label>
          <label class="f">延迟警告 (ms)<input name="latencyWarnMs" type="number" min="1" step="any" value="${s.latencyWarnMs}"></label>
          <label class="f">延迟严重 (ms)<input name="latencyCritMs" type="number" min="1" step="any" value="${s.latencyCritMs}"></label>
          <label class="f">丢包警告 (%)<input name="lossWarnPct" type="number" min="0" step="any" value="${s.lossWarnPct}"></label>
          <label class="f">丢包严重 (%)<input name="lossCritPct" type="number" min="0" step="any" value="${s.lossCritPct}"></label>
        </div>
        <div class="row"><label class="ck"><input type="checkbox" id="sound" ${lsGet('sound', true) ? 'checked' : ''}> 在浏览器中播放告警提示音</label>
          <label class="ck"><input type="checkbox" id="notif" ${lsGet('notify', false) ? 'checked' : ''}> 显示浏览器桌面通知</label></div>
      </div></section>

      <section class="panel"><div class="hd"><h3>自定义列</h3><span class="spacer"></span><button type="button" id="addCol" class="sm">+ 添加列</button></div><div class="bd col" id="cols">
        <div class="mute">每一列是在沙箱中执行的 JavaScript 函数，可用变量：<span class="mono">Average, Minimum, Maximum, Current, Jitter, LostPacketCount, TotalPacketCount, PacketLossPercent, HopNumber, IPAddress, HostName</span>。</div>
        ${s.columns.map(colBlock).join('')}
      </div></section>

      <section class="panel"><div class="hd"><h3>自定义主机别名</h3><span class="spacer"></span><button type="button" id="addAlias" class="sm">+ 添加</button></div><div class="bd col" id="aliases">
        <div class="mute">为特定路由器 IP 指定便于识别的中文名称。</div>
        ${Object.entries(s.aliases).map(([ip, n]) => aliasRow(ip, n)).join('')}
      </div></section>

      <section class="panel"><div class="hd"><h3>邮件通知 (SMTP)</h3></div><div class="bd col">
        <div class="fgrid">
          <label class="f">服务器<input name="smtp_host" value="${esc(s.smtp.host)}" placeholder="smtp.example.com"></label>
          <label class="f">端口<input name="smtp_port" type="number" value="${s.smtp.port}"></label>
          <label class="f">加密<select name="smtp_security"><option value="starttls">STARTTLS</option><option value="ssl">SSL/TLS</option><option value="none">无</option></select></label>
          <label class="f">用户名<input name="smtp_user" value="${esc(s.smtp.user)}" autocomplete="off"></label>
          <label class="f">密码<input name="smtp_password" type="password" value="${esc(s.smtp.password)}" autocomplete="new-password"></label>
          <label class="f">发件地址<input name="smtp_from" value="${esc(s.smtp.from)}" placeholder="traceme@example.com"></label>
        </div>
        <div class="row"><input id="mailTo" placeholder="测试收件人邮箱…" style="width:240px"><button type="button" id="mailTest">发送测试邮件</button></div>
      </div></section>

      <section class="panel"><div class="hd"><h3>局域网远程查看（手机/其他电脑）</h3></div><div class="bd col" id="remote"><div class="mute">加载中…</div></div></section>

      <section class="panel"><div class="hd"><h3>安全与外部查询</h3></div><div class="bd col">
        <label class="ck"><input type="checkbox" name="asnLookup" ${s.asnLookup ? 'checked' : ''}> 自动查询每一跳的 ASN/运营商（会将公网跳 IP 发送至 Team Cymru whois 服务）</label>
        <label class="ck"><input type="checkbox" name="allowExec" ${s.allowExec ? 'checked' : ''}> 允许告警动作运行本机外部程序</label>
        <fieldset><legend>远程代理节点（Agent 模式）</legend>
          <div class="fgrid" style="grid-template-columns:2fr auto;align-items:end"><label class="f">代理令牌（留空则关闭）<input name="agentToken" type="password" value="${esc(s.agentToken ?? '')}" autocomplete="off"></label>
          <button type="button" id="genTok">生成令牌</button></div>
        </fieldset>
      </div></section>

      <section class="panel"><div class="hd"><h3>关于当前运行实例</h3></div><div class="bd">
        <table style="max-width:680px"><tbody>
          <tr><td class="l mute">版本</td><td class="l">${esc(system.version)}（CS2 完美平台增强版）</td></tr>
          <tr><td class="l mute">主机与系统</td><td class="l">${esc(system.machine)} — ${esc(system.os)}</td></tr>
          <tr><td class="l mute">当前权限</td><td class="l">${system.elevated ? '<span class="good">管理员</span> — 已具备 ETW UDP 捕获与完整 UDP/TCP 逐跳探测能力' : '普通用户 — ICMP 可用，UDP/TCP 逐跳与实时抓包需提权 <button type="button" class="sm" id="elev">以管理员重启</button>'}</td></tr>
          <tr><td class="l mute">原始 ICMP 监听</td><td class="l">${system.rawIcmp.length ? system.rawIcmp.map(r => `${esc(r.local)}: ${r.ok ? `正常 (${r.matched} 匹配 / ${r.packets} 包)` : esc(r.error)}`).join('<br>') : '尚未启用'}</td></tr>
          <tr><td class="l mute">IPv6 支持</td><td class="l">${system.ipv6 ? '可用' : '不可用'}</td></tr>
        </tbody></table>
      </div></section>
    </form>`;

    const f = $('#f', root);
    f.smtp_security.value = s.smtp.security;
    $('#cs2Method', root).value = cs2.traceMethod;
    $('#theme', root).value = lsGet('theme', 'auto');
    $('#theme', root).onchange = e => { lsSet('theme', e.target.value); applyTheme(); };
    $('#sound', root).onchange = e => { lsSet('sound', e.target.checked); setSoundEnabled(e.target.checked); };
    $('#notif', root).onchange = async e => {
      if (e.target.checked && 'Notification' in window && Notification.permission !== 'granted') {
        const p = await Notification.requestPermission();
        if (p !== 'granted') { e.target.checked = false; toast('浏览器已阻止桌面通知权限', 'warn'); }
      }
      lsSet('notify', e.target.checked);
    };
    $('#elev', root)?.addEventListener('click', elevate);
    mountRemote($('#remote', root));

    $('#btnCopyCondebug', root).onclick = () => copyText('-condebug');
    $('#btnGsiInstall', root).onclick = async () => {
      const dir = $('#cs2DirIn', root).value.trim();
      if (!confirm(`确认将官方 GSI 配置文件写入以下 CS2 目录的 game\\csgo\\cfg\\ 下？\n\n${dir || '自动检测路径'}\n\n说明：不修改任何启动参数或游戏二进制文件。`)) return;
      try {
        const r = await post('/cs2/gsi/install', { cs2Dir: dir || null, confirmed: true });
        toast('GSI 配置文件已写入：' + r.path, 'info', 8000);
        load();
      } catch (err) { toast('写入失败：' + err.message, 'warn'); }
    };
    $('#btnSaveDataDir', root).onclick = async () => {
      const dir = $('#dataDirIn', root).value.trim();
      try {
        const r = await post('/cs2/storage/dir', { dir });
        toast(r.note || '已保存数据目录配置', 'info', 8000);
      } catch (err) { toast('保存失败：' + err.message, 'warn'); }
    };
    $('#btnCleanup', root).onclick = async () => {
      if (!confirm('确认按保留天数和空间上限清理过期对局与历史采样？')) return;
      try {
        const r = await post('/cs2/storage/cleanup', { retentionDays: Number($('#cs2RetDays', root).value) });
        toast(`清理完成：移除过期对局 ${r.removedMatches} 场，超额清理 ${r.removedByQuota || 0} 场，旧采样 ${r.removedSamples} 条`, 'info', 8000);
        load();
      } catch (err) { toast('清理失败：' + err.message, 'warn'); }
    };
    $('#cs2Auto', root).onchange = async e => {
      try {
        await post('/cs2/autostart', { enabled: e.target.checked });
        toast(e.target.checked ? '已开启开机自启' : '已关闭开机自启', 'info');
      } catch (err) { e.target.checked = !e.target.checked; toast('设置失败：' + err.message, 'warn'); }
    };

    $('#genTok', root).onclick = () => { const b = crypto.getRandomValues(new Uint8Array(18)); f.agentToken.type = 'text'; f.agentToken.value = [...b].map(x => x.toString(16).padStart(2, '0')).join(''); };
    $('#addCol', root).onclick = () => {
      const c = { id: Math.random().toString(16).slice(2, 8), name: '新列', decimals: 1, visible: true, script: 'return Average;' };
      $('#cols', root).insertAdjacentHTML('beforeend', colBlock(c));
    };
    $('#cols', root).addEventListener('click', async e => {
      const b = e.target.closest('[data-act]'); if (!b) return;
      const fs = b.closest('fieldset');
      if (b.dataset.act === 'rm') fs.remove();
      if (b.dataset.act === 'test') {
        try { const r = await post('/settings/test-column', { script: $('[data-f=script]', fs).value }); $('[data-out]', fs).textContent = r.error ? '错误：' + r.error : '结果：' + r.value; $('[data-out]', fs).className = r.error ? 'bad' : 'good'; }
        catch (err) { toast(err.message, 'warn'); }
      }
    });
    $('#addAlias', root).onclick = () => $('#aliases', root).insertAdjacentHTML('beforeend', aliasRow('', ''));
    $('#aliases', root).addEventListener('click', e => { if (e.target.closest('[data-rm]')) e.target.closest('.row').remove(); });
    $('#mailTest', root).onclick = async () => {
      try { await save(false); await post('/settings/smtp-test', { to: $('#mailTo', root).value }); toast('测试邮件已发送', 'info'); } catch (err) { toast(err.message, 'warn'); }
    };
    $('#wsExport', root).onclick = async () => { download('traceme-workspace.json', JSON.stringify(await get('/workspace/export'), null, 2), 'application/json'); };
    $('#wsImport', root).onclick = () => $('#wsFile', root).click();
    $('#wsFile', root).onchange = async e => {
      const file = e.target.files[0]; if (!file) return;
      try { const r = await post('/workspace/import', JSON.parse(await file.text())); toast(`已导入 ${r.targets} 个目标、${r.alerts} 条告警`, 'info'); load(); }
      catch (err) { toast('导入失败：' + err.message, 'warn'); }
    };

    f.onsubmit = async e => { e.preventDefault(); try { await save(true); } catch (err) { toast(err.message, 'warn'); } };
  }

  const aliasRow = (ip, n) => `<div class="row"><input data-ip placeholder="IP 地址" value="${esc(ip)}" style="width:200px"><input data-name placeholder="别名" value="${esc(n)}" style="width:260px"><button type="button" class="ghost sm" data-rm aria-label="移除">✕</button></div>`;

  async function save(announce) {
    const f = $('#f', root), n = k => Number(f[k].value);
    const aliases = {};
    $$('#aliases .row', root).forEach(r => { const ip = $('[data-ip]', r).value.trim(), nm = $('[data-name]', r).value.trim(); if (ip && nm) aliases[ip] = nm; });
    const columns = $$('#cols fieldset', root).map(fs => ({
      id: fs.dataset.col, name: $('[data-f=name]', fs).value.trim() || '列', decimals: Number($('[data-f=decimals]', fs).value),
      visible: $('[data-f=visible]', fs).checked, script: $('[data-f=script]', fs).value,
    }));
    const body = {
      latencyWarnMs: n('latencyWarnMs'), latencyCritMs: n('latencyCritMs'), lossWarnPct: n('lossWarnPct'), lossCritPct: n('lossCritPct'),
      retentionDays: n('retentionDays'), allowExec: f.allowExec.checked, asnLookup: f.asnLookup.checked,
      agentToken: f.agentToken.value || null, aliases, columns,
      smtp: { host: f.smtp_host.value, port: n('smtp_port'), user: f.smtp_user.value, password: f.smtp_password.value, security: f.smtp_security.value, from: f.smtp_from.value },
    };
    const cs2Body = {
      ...cs2,
      enabled: $('#cs2En', root).checked,
      probeGateway: $('#cs2Gw', root).checked,
      readConsoleLog: $('#cs2Log', root).checked,
      notifyOnAnomaly: $('#cs2NotifyA', root).checked,
      notifyOnMatchEnd: $('#cs2NotifyM', root).checked,
      enableTray: $('#cs2Tray', root).checked,
      autoStart: $('#cs2Auto', root).checked,
      sampleIntervalMs: Number($('#cs2Int', root).value),
      idlePollMs: Number($('#cs2Idle', root).value),
      traceMethod: $('#cs2Method', root).value,
      referenceHost: $('#cs2Ref', root).value.trim() || '223.5.5.5',
      highLatencyMs: Number($('#cs2HighLat', root).value),
      latencySpikeDeltaMs: Number($('#cs2SpkD', root).value),
      probeLossWarnPct: Number($('#cs2PLoss', root).value),
      gameLossWarnPct: Number($('#cs2GLoss', root).value),
      jitterWarnMs: Number($('#cs2Jit', root).value),
      udpIatGapWarnMs: Number($('#cs2Iat', root).value),
      anomalySustainSeconds: Number($('#cs2Sus', root).value),
      reconnectWindowSeconds: Number($('#cs2Rec', root).value),
      customConsoleLogPath: $('#cs2LogPath', root).value.trim() || null,
      enablePcap: $('#cs2Pcap', root).checked,
      pcapMaxMb: Number($('#cs2PcapMb', root).value),
      retentionDays: Number($('#cs2RetDays', root).value),
      maxStorageMb: Number($('#cs2MaxMb', root).value),
    };
    [s, cs2] = await Promise.all([put('/settings', body), put('/cs2/config', cs2Body)]);
    store.settings = s;
    document.dispatchEvent(new CustomEvent('tm-settings'));
    if (announce) toast('设置已保存', 'info');
  }

  load().catch(e => { root.innerHTML = `<div class="empty bad">${esc(e.message)}</div>`; });
  return { destroy() { dead = true; } };
}
