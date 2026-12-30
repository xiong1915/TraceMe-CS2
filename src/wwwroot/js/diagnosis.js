import { esc, fmtMs, fmtPct } from './util.js';

const SIDE = {
  none: ['✔', 'good', '当前网络路径正常'],
  yours: ['✖', 'bad', '问题出在本地/路由器侧'],
  isp: ['✖', 'bad', '问题出在宽带运营商网络'],
  internet: ['⚠', 'warn', '问题出在跨网互联/中间路由'],
  server: ['⚠', 'warn', '问题在服务器/中继侧，非本地网络'],
};

export function headline(d) {
  if (!d || d.code === 'insufficient') return ['…', '', '正在采集数据…'];
  if (d.code === 'burst') return ['⚠', 'warn', '曾出现短暂丢包波动（当前已恢复）'];
  if (d.code === 'no_response') return ['⚠', 'warn', '全部节点无响应（可能禁 ICMP）'];
  if (d.code === 'latency') return ['⚠', d.status === 'bad' ? 'bad' : 'warn', '延迟偏高'];
  const [icon, cls, title] = SIDE[d.side] || ['…', '', '检测中…'];
  return [icon, d.status === 'warn' && cls === 'bad' ? 'warn' : cls, title];
}

export function sideChip(d) {
  const [, cls, title] = headline(d);
  return `<span class="chip ${cls}">${esc(title)}</span>`;
}

const STATUS_NAME = { good: '正常', warn: '波动', bad: '异常', unknown: '无数据' };
const SEG_ZH = { 'Your PC & router': '本地电脑与路由器', 'Your ISP': '宽带运营商', 'The internet': '跨网互联/骨干', 'Game server': '游戏服务器/中继' };

export function pathStrip(d) {
  if (!d?.segments?.length) return '<div class="mute">完成首轮探测后显示分段路径。</div>';
  const nodes = d.segments.map(s => `<div class="node ${s.status} ${s.culprit ? 'culprit' : ''}" title="${esc(STATUS_NAME[s.status] || '')}">
      <b>${esc(SEG_ZH[s.name] || s.name)}</b><span>${s.fromHop === s.toHop ? '第 ' + s.fromHop + ' 跳' : `第 ${s.fromHop}–${s.toHop} 跳`}</span>
      <span>${s.avg == null ? '无响应' : fmtMs(s.avg) + ' ms'} · ${fmtPct(s.lossPct)} 丢包</span></div>`);
  return `<div class="pathstrip"><div class="node you"><b>本机</b><span>当前电脑</span></div>${nodes.map(n => `<div class="arrow">→</div>${n}`).join('')}</div>`;
}

export function verdictCard(d, { advice = true, title } = {}) {
  const [icon, cls, head] = headline(d);
  const ev = (d?.evidence || []).map(e => `<li>${esc(e)}</li>`).join('');
  const adv = advice && d?.code && !['ok', 'insufficient'].includes(d.code) ? (d.advice || []).map(a => `<li>${esc(a)}</li>`).join('') : '';
  const confZh = { high: '高', medium: '中', low: '低' }[d?.confidence] || d?.confidence;
  return `<div class="panel verdict ${cls}"><div class="ico" aria-hidden="true">${icon}</div><div class="grow">
    ${title ? `<div class="mute" style="font-size:12px">${esc(title)}</div>` : ''}
    <h2>${esc(head)}</h2><div>${esc(d?.headline || '')}</div>
    ${ev ? `<ul class="mute">${ev}</ul>` : ''}
    ${adv ? `<details style="margin-top:8px" ${d.status === 'bad' ? 'open' : ''}><summary>排查建议</summary><ul>${adv}</ul></details>` : ''}
    ${d?.confidence && d.code !== 'insufficient' ? `<div class="mute" style="font-size:12px;margin-top:6px">可信度：${esc(confZh)} · 样本 ${d.samples}${d.mos ? ' · MOS ' + d.mos : ''}</div>` : ''}
  </div></div>`;
}
