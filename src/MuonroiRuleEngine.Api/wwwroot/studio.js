'use strict';
/* Muonroi Studio — vanilla JS, self-contained (no CDN), works offline-ish on Render Free. */
const $ = id => document.getElementById(id);
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
const money = v => Number(v || 0).toLocaleString('en-US', {minimumFractionDigits:2, maximumFractionDigits:2});
const debounce = (fn, ms) => { let t; return (...a) => { clearTimeout(t); t = setTimeout(() => fn(...a), ms); }; };
let toastTimer;
function toast(msg) {
  const el = $('toast'); el.textContent = msg; el.classList.add('show');
  clearTimeout(toastTimer); toastTimer = setTimeout(() => el.classList.remove('show'), 3600);
}
function apiHeaders() {
  const key = $('apiKey')?.value.trim();
  return key ? {'Content-Type':'application/json', 'X-Api-Key': key} : {'Content-Type':'application/json'};
}
async function api(path, options = {}) {
  const res = await fetch(path, {headers: apiHeaders(), ...options});
  const text = await res.text();
  let data = null; try { data = text ? JSON.parse(text) : null; } catch { /* keep text */ }
  if (!res.ok) {
    const msg = data?.error || data?.errors?.[0]?.message || text || ('Lỗi ' + res.status);
    const err = new Error(msg); err.data = data; err.status = res.status; throw err;
  }
  return data;
}

/* ───────────────────────── Workflow state ───────────────────────── */
const NODE_DEFS = {
  trigger:      {icon:'▶️', label:'Bắt đầu / Kích hoạt', group:'Bắt đầu', desc:'Khi nào quy trình chạy', generic:true},
  cart:         {icon:'🛒', label:'Giỏ hàng', group:'Tính giá', desc:'Điểm bắt đầu của đơn hàng', pricing:true, locked:true},
  stock:        {icon:'📦', label:'Kiểm tra tồn kho', group:'Tính giá', desc:'Hết hàng thì từ chối đơn', pricing:true, locked:true},
  tier:         {icon:'⭐', label:'Hạng khách', group:'Tính giá', desc:'VIP/Gold/Silver được giảm theo hạng', pricing:true},
  generatedDiscount:{icon:'✨', label:'Giảm thân thiết/mùa vụ', group:'Tính giá', desc:'Rule tự sinh trong engine', pricing:true, locked:true},
  decisionTable:{icon:'📊', label:'Bảng quyết định', group:'Tính giá', desc:'Bảng giảm giá/vận chuyển/thuế', pricing:true, generic:true},
  coupon:       {icon:'🎟️', label:'Coupon / Khuyến mãi', group:'Tính giá', desc:'Áp mã giảm giá cho đơn', pricing:true},
  customDiscount:{icon:'💸', label:'Giảm giá tùy chỉnh', group:'Tính giá', desc:'Giảm thêm % hoặc số tiền cố định', pricing:true},
  shipping:     {icon:'🚚', label:'Vận chuyển', group:'Tính giá', desc:'Miễn phí từ ngưỡng hoặc phí cố định', pricing:true},
  tax:          {icon:'🧾', label:'Thuế', group:'Tính giá', desc:'Thuế suất theo quốc gia hoặc tùy chỉnh', pricing:true},
  risk:         {icon:'🛡️', label:'Rủi ro', group:'Tính giá', desc:'Điểm rủi ro cao thì cần duyệt tay', pricing:true},
  final:        {icon:'🏁', label:'Tổng kết', group:'Tính giá', desc:'Chốt tổng tiền và quyết định', pricing:true, locked:true},
  pdfOutput:    {icon:'📄', label:'Xuất PDF', group:'Đầu ra', desc:'Hoá đơn / báo giá / báo cáo', pricing:true},
  condition:    {icon:'🔀', label:'Điều kiện Đúng/Sai', group:'Logic', desc:'Rẽ nhánh theo dữ liệu', generic:true},
  validation:   {icon:'🚫', label:'Kiểm tra & chặn', group:'Logic', desc:'Sai điều kiện thì chặn lưu', generic:true},
  setField:     {icon:'✏️', label:'Đặt / biến đổi trường', group:'Logic', desc:'Ví dụ: price * 1.05', generic:true},
  segment:      {icon:'👥', label:'Chọn nhóm khách', group:'Campaign', desc:'Ví dụ: khách VIP, chi tiêu cao', generic:true},
  discount:     {icon:'💸', label:'Mức giảm campaign', group:'Campaign', desc:'% giảm và giỏ hàng giả định', generic:true},
  createCoupon: {icon:'🎟️', label:'Tạo coupon', group:'Campaign', desc:'Tạo mã giảm giá thật trong hệ thống', generic:true},
  approval:     {icon:'✅', label:'Cần duyệt', group:'Hành động', desc:'Tạo yêu cầu duyệt trong hộp thư đi', generic:true},
  notification: {icon:'🔔', label:'Gửi thông báo', group:'Hành động', desc:'Ghi vào hộp thư đi (demo không gửi thật)', generic:true},
  generatePdf:  {icon:'📄', label:'Tạo PDF', group:'Hành động', desc:'Xếp hàng tạo PDF vào hộp thư đi', generic:true},
  end:          {icon:'🏁', label:'Kết thúc', group:'Bắt đầu', desc:'Điểm kết thúc quy trình', generic:true}
};
const LOCKED_TYPES = new Set(['cart','stock','generatedDiscount','final']);
const OPERATORS = [['eq','bằng'],['ne','khác'],['gt','lớn hơn'],['gte','lớn hơn hoặc bằng'],
  ['lt','nhỏ hơn'],['lte','nhỏ hơn hoặc bằng'],['contains','chứa chữ'],['in','thuộc danh sách'],
  ['isEmpty','đang trống'],['notEmpty','không trống']];

let templates = {};
let graph = null;
let templateType = 'pricing';
let selectedNodeId = null, selectedEdgeIdx = -1, connectFrom = null;
let zoom = 0.72, panX = 0, panY = 0;
let undoStack = [];
let simResult = null, genericResult = null, campaignResult = null;
let schemas = [];
const cart = {tenantId:'default', tier:'vip', unitPrice:600, quantity:1, stock:5,
  coupon:'WELCOME10', region:'VN-HCM', loyaltyYears:6, customerName:'An Nguyen'};

function snapshot() {
  undoStack.push(JSON.stringify(graph));
  if (undoStack.length > 40) undoStack.shift();
}
function nodeById(id) { return graph.nodes.find(n => n.id === id); }
function uid(prefix) { return prefix + '-' + Math.random().toString(36).slice(2, 8); }

function sentenceFor(node) {
  const c = node.config || {};
  const op = (OPERATORS.find(o => o[0] === c.operator) || [,'bằng'])[1];
  switch (node.type) {
    case 'trigger': return c.triggerKind === 'schedule' ? `Khi campaign bắt đầu (${c.schedule || 'thủ công'})`
      : c.triggerKind === 'manual' ? 'Khi bấm chạy thủ công'
      : c.triggerKind === 'webhook' ? 'Khi nhận webhook (mô phỏng)'
      : `Khi ${c.operation || 'Create'} dữ liệu ${c.entity || ''} (${c.timing === 'After' ? 'sau khi lưu' : 'trước khi lưu'})`;
    case 'cart': return 'Đọc giỏ hàng và tính tạm tính';
    case 'stock': return 'Kiểm tra tồn kho, hết hàng thì từ chối';
    case 'tier': return c.tierOverride ? `Coi khách như hạng ${c.tierOverride} để tính giảm` : 'Giảm giá theo hạng khách';
    case 'generatedDiscount': return 'Áp giảm thân thiết/mùa vụ/đơn đầu (rule tự sinh)';
    case 'decisionTable': return `Tra bảng quyết định “${c.tableId || 'discount-pricing'}”`;
    case 'coupon': return `Áp coupon ${c.code || '(chưa nhập mã)'}`;
    case 'customDiscount': return Number(c.value) > 0
      ? `Giảm thêm ${c.mode === 'fixed' ? money(c.value) : c.value + '%'}${c.minSubtotal ? ` cho đơn từ ${money(c.minSubtotal)}` : ''}${c.requiredTier ? `, chỉ hạng ${c.requiredTier}` : ''}`
      : 'Giảm giá tùy chỉnh (chưa đặt mức giảm)';
    case 'shipping': return c.mode === 'flat' && Number(c.flatFee) > 0
      ? `Phí vận chuyển cố định ${money(c.flatFee)}`
      : Number(c.freeShippingThreshold) > 0 ? `Miễn phí vận chuyển cho đơn từ ${money(c.freeShippingThreshold)}`
      : 'Tính phí vận chuyển theo bảng giá';
    case 'tax': return c.taxRatePercent != null && c.taxRatePercent !== ''
      ? `Thuế suất tùy chỉnh ${c.taxRatePercent}%` : 'Thuế theo quốc gia của đơn';
    case 'risk': return `Điểm rủi ro từ ${c.reviewThreshold ?? 'ngưỡng của shop'} thì cần duyệt tay`;
    case 'final': return 'Chốt tổng tiền: duyệt / duyệt tay / từ chối';
    case 'pdfOutput': case 'generatePdf':
      return `Xuất PDF ${{invoice:'hoá đơn',quotation:'báo giá','decision-report':'báo cáo quyết định'}[c.documentType] || 'hoá đơn'}`;
    case 'condition': case 'segment': return `Nếu ${c.field || 'trường'} ${op} ${c.value ?? ''} thì đi nhánh Đúng, ngược lại nhánh Sai`;
    case 'validation': return `Chặn lưu khi ${c.field || 'trường'} ${op} ${c.value ?? ''}: “${c.message || 'Dữ liệu không hợp lệ'}”`;
    case 'setField': return `Đặt ${c.field || 'trường'} = ${c.formula || '(chưa có công thức)'}`;
    case 'discount': return `Giảm ${c.percent || 0}% (giỏ giả định ${money(c.assumedBasket || 200)})`;
    case 'createCoupon': return `Tạo coupon ${c.code || 'STUDIO10'} giảm ${c.percent || 10}%`;
    case 'approval': return `Tạo yêu cầu duyệt: ${c.message || 'Cần duyệt'}`;
    case 'notification': return `Gửi ${c.channel || 'email'}: “${c.message || ''}” (hộp thư đi)`;
    case 'end': return 'Kết thúc';
    default: return node.label;
  }
}

function renderSentence() {
  if (!graph) return;
  const ordered = topoOrder(graph);
  $('wfSentence').innerHTML = '<strong>Quy trình đọc như sau:</strong> ' +
    ordered.map((n, i) => `${i + 1}. ${esc(sentenceFor(n))}`).join(' → ') + '.';
  $('wfJson').value = JSON.stringify(graph, null, 2);
}

function topoOrder(g) {
  const indeg = new Map(g.nodes.map(n => [n.id, 0]));
  const out = new Map(g.nodes.map(n => [n.id, []]));
  for (const e of g.edges) if (indeg.has(e.from) && indeg.has(e.to)) {
    out.get(e.from).push(e.to); indeg.set(e.to, indeg.get(e.to) + 1);
  }
  const ready = g.nodes.filter(n => indeg.get(n.id) === 0)
    .sort((a, b) => (a.order || 0) - (b.order || 0));
  const result = [];
  while (ready.length) {
    const n = ready.shift(); result.push(n);
    for (const to of out.get(n.id)) {
      indeg.set(to, indeg.get(to) - 1);
      if (indeg.get(to) === 0) {
        ready.push(g.nodes.find(x => x.id === to));
        ready.sort((a, b) => (a.order || 0) - (b.order || 0));
      }
    }
  }
  for (const n of g.nodes) if (!result.includes(n)) result.push(n);
  return result;
}

function validateClient() {
  const issues = [];
  if (!graph) return issues;
  const ordered = topoOrder(graph);
  const ids = new Set(graph.nodes.map(n => n.id));
  // cycle: topo incomplete
  const indeg = new Map(graph.nodes.map(n => [n.id, 0]));
  for (const e of graph.edges) if (ids.has(e.from) && ids.has(e.to)) indeg.set(e.to, indeg.get(e.to) + 1);
  // simple cycle check via DFS
  const state = new Map(); let cycleNode = null;
  const out = new Map(graph.nodes.map(n => [n.id, []]));
  for (const e of graph.edges) if (out.has(e.from)) out.get(e.from).push(e.to);
  const dfs = id => {
    state.set(id, 1);
    for (const to of out.get(id) || []) {
      if (state.get(to) === 1) { cycleNode = to; return true; }
      if (!state.get(to) && dfs(to)) return true;
    }
    state.set(id, 2); return false;
  };
  for (const n of graph.nodes) if (!state.get(n.id) && dfs(n.id)) break;
  if (cycleNode) issues.push({level:'error', nodeId:cycleNode,
    message:`Quy trình có vòng lặp quanh bước “${nodeById(cycleNode)?.label}”. Hãy bấm vào một đường nối trong vòng và xoá nó.`});
  if (templateType === 'pricing' && !graph.nodes.some(n => n.type === 'final'))
    issues.push({level:'error', message:'Thiếu bước Tổng kết. Hãy kéo bước “Tổng kết” từ cột trái vào và nối vào cuối quy trình.'});
  const start = graph.nodes.find(n => n.type === 'cart' || n.type === 'trigger');
  if (start && graph.nodes.length > 1) {
    const seen = new Set([start.id]); const queue = [start.id];
    while (queue.length) for (const to of out.get(queue.shift()) || [])
      if (!seen.has(to)) { seen.add(to); queue.push(to); }
    for (const n of graph.nodes) if (!seen.has(n.id))
      issues.push({level:'warning', nodeId:n.id,
        message:`Bước “${n.label}” chưa được nối vào quy trình nên chưa có tác dụng. Bấm nút ● của bước trước rồi bấm vào bước này để nối.`});
  }
  $('wfValidation').innerHTML = issues.map(i =>
    `<div class="issue ${i.level}">${i.level === 'error' ? '⛔' : '⚠️'} ${esc(i.message)}</div>`).join('');
  return issues;
}

/* ───────────────────────── Palette ───────────────────────── */
function renderPalette() {
  const pricing = templateType === 'pricing';
  const groups = {};
  for (const [type, def] of Object.entries(NODE_DEFS)) {
    if (pricing ? !def.pricing && type !== 'pdfOutput' : !def.generic) continue;
    (groups[def.group] ||= []).push([type, def]);
  }
  $('palette').innerHTML = Object.entries(groups).map(([group, items]) =>
    `<div class="palette-group">${esc(group)}</div>` + items.map(([type, def]) =>
      `<button class="palette-item" draggable="true" data-add-node="${type}"
        title="${esc(def.desc)}. Kéo vào canvas hoặc bấm để thêm.">
        <span aria-hidden="true">${def.icon}</span>
        <span>${esc(def.label)}<span class="desc">${esc(def.desc)}</span></span>
      </button>`).join('')
  ).join('');
  document.querySelectorAll('[data-add-node]').forEach(el => {
    el.addEventListener('click', () => addNode(el.dataset.addNode));
    el.addEventListener('dragstart', e => e.dataTransfer.setData('text/node-type', el.dataset.addNode));
  });
}

function defaultConfig(type) {
  return {
    trigger:{triggerKind: templateType === 'campaign' ? 'schedule' : 'crud', entity:'products', operation:'Create', timing:'Before', schedule:'Chạy thủ công'},
    condition:{field:'tier', operator:'eq', value:'vip'},
    segment:{field:'tier', operator:'eq', value:'vip'},
    validation:{field:'price', operator:'lte', value:'0', message:'Giá phải lớn hơn 0.'},
    setField:{field:'price', formula:'price * 1.05'},
    decisionTable:{tableId:'discount-pricing'},
    coupon:{code:'WELCOME10'}, customDiscount:{mode:'percent', value:10, minSubtotal:0, requiredTier:''},
    shipping:{mode:'threshold', freeShippingThreshold:300, flatFee:0},
    tax:{taxRatePercent:null}, risk:{reviewThreshold:null}, tier:{tierOverride:''},
    discount:{percent:15, assumedBasket:200}, createCoupon:{code:'STUDIO10', percent:10, maxDiscount:100},
    approval:{message:'Đơn cần duyệt'}, notification:{channel:'email', message:'Xin chào {name}!'},
    generatePdf:{documentType:'invoice'}, pdfOutput:{documentType:'invoice'}
  }[type] || {};
}

function addNode(type, x, y, afterId) {
  snapshot();
  const def = NODE_DEFS[type];
  const maxOrder = Math.max(0, ...graph.nodes.map(n => n.order || 0));
  const node = {id: uid(type), type, label: def.label, order: maxOrder + 10,
    x: x ?? (120 + (graph.nodes.length % 5) * 230), y: y ?? (120 + Math.floor(graph.nodes.length / 5) * 150),
    config: defaultConfig(type), metadata:{}};
  graph.nodes.push(node);
  if (afterId) {
    const nextEdges = graph.edges.filter(e => e.from === afterId);
    graph.edges = graph.edges.filter(e => e.from !== afterId);
    graph.edges.push({from: afterId, to: node.id, kind:'dependsOn'});
    for (const e of nextEdges) graph.edges.push({from: node.id, to: e.to, kind: e.kind});
  }
  selectedNodeId = node.id;
  refreshWorkflow();
  toast(`Đã thêm bước “${def.label}”. Bấm vào bước để cấu hình.`);
  return node;
}

function deleteNode(id) {
  snapshot();
  graph.nodes = graph.nodes.filter(n => n.id !== id);
  graph.edges = graph.edges.filter(e => e.from !== id && e.to !== id);
  if (selectedNodeId === id) selectedNodeId = null;
  refreshWorkflow();
  toast('Đã xoá bước.');
}

/* ───────────────────────── Canvas ───────────────────────── */
function effectFor(nodeId) {
  const list = simResult?.nodeEffects || [];
  return list.find(e => e.nodeId === nodeId);
}
function renderCanvas() {
  const wrap = $('nodes');
  const issues = validateClient();
  const errorIds = new Set(issues.filter(i => i.nodeId).map(i => i.nodeId));
  wrap.innerHTML = graph.nodes.map(n => {
    const def = NODE_DEFS[n.type] || {icon:'•'};
    const eff = effectFor(n.id);
    return `<div class="node ${n.id === selectedNodeId ? 'selected' : ''} ${n.id === connectFrom ? 'connecting' : ''}
      ${errorIds.has(n.id) ? 'error-node' : ''}" data-node="${n.id}" tabindex="0" role="button"
      aria-label="Bước ${esc(n.label)}" style="left:${n.x}px;top:${n.y}px">
      <div class="node-head">
        <div><div class="node-title">${def.icon} ${esc(n.label)}</div>
        <div class="node-type">${esc(n.type)}${n.metadata?.ruleCode ? ' · ' + esc(n.metadata.ruleCode) : ''}</div></div>
        ${LOCKED_TYPES.has(n.type) ? '<span class="lock" title="Rule hệ thống, không sửa trực tiếp">🔒 hệ thống</span>'
          : `<button class="del" data-del-node="${n.id}" aria-label="Xoá bước ${esc(n.label)}">✕</button>`}
      </div>
      <div class="node-summary">${esc(sentenceFor(n))}</div>
      ${eff ? `<div class="node-effect">${esc(eff.effectText)}</div>` : ''}
      <span class="port-in" aria-hidden="true"></span>
      <button class="port" data-port="${n.id}" aria-label="Nối từ bước ${esc(n.label)}" title="Kéo từ đây tới bước đích để nối (hoặc bấm rồi bấm bước đích)">●</button>
    </div>`;
  }).join('');
  renderEdges();
  $('canvas').style.transform = `translate(${panX}px,${panY}px) scale(${zoom})`;
  $('zoomLabel').textContent = Math.round(zoom * 100) + '%';

  wrap.querySelectorAll('.node').forEach(el => {
    el.addEventListener('pointerdown', e => {
      if (e.target.closest('.port,.del')) return;
      const id = el.dataset.node;
      if (connectFrom && connectFrom !== id) { finishConnect(id); return; }
      selectNode(id, true);
      startNodeDrag(e, el, id);
    });
    el.addEventListener('keydown', e => {
      if (e.key === 'Delete' && !LOCKED_TYPES.has(nodeById(el.dataset.node)?.type)) deleteNode(el.dataset.node);
      if (e.key === 'Enter') selectNode(el.dataset.node);
    });
  });
  wrap.querySelectorAll('[data-del-node]').forEach(b =>
    b.addEventListener('click', e => { e.stopPropagation(); deleteNode(b.dataset.delNode); }));
  wrap.querySelectorAll('[data-port]').forEach(b =>
    b.addEventListener('pointerdown', e => {
      e.stopPropagation(); e.preventDefault();
      startConnectDrag(e, b.dataset.port);
    }));
}

function nodeCenterRight(n) { return [n.x + 190, n.y + 45]; }
function nodeCenterLeft(n) { return [n.x, n.y + 45]; }
function renderEdges() {
  const svg = $('edges');
  svg.innerHTML = graph.edges.map((e, i) => {
    const a = nodeById(e.from), b = nodeById(e.to);
    if (!a || !b) return '';
    const [x1, y1] = nodeCenterRight(a), [x2, y2] = nodeCenterLeft(b);
    const mid = Math.max(50, Math.abs(x2 - x1) / 2);
    const color = e.kind === 'true' ? '#137333' : e.kind === 'false' ? '#b3261e' : '#7d9999';
    const label = e.kind === 'true' ? 'Đúng' : e.kind === 'false' ? 'Sai' : '';
    return `<path d="M ${x1} ${y1} C ${x1 + mid} ${y1}, ${x2 - mid} ${y2}, ${x2} ${y2}"
      fill="none" stroke="${i === selectedEdgeIdx ? '#0c6b6b' : color}" stroke-width="${i === selectedEdgeIdx ? 4 : 2.5}"
      data-edge="${i}"><title>Đường nối ${esc(a.label)} → ${esc(b.label)}${label ? ' (' + label + ')' : ''}</title></path>
      ${label ? `<text class="edge-label" data-edge-label="${i}" x="${(x1 + x2) / 2}" y="${(y1 + y2) / 2 - 6}" text-anchor="middle">${label}</text>` : ''}`;
  }).join('');
  svg.querySelectorAll('[data-edge]').forEach(p =>
    p.addEventListener('click', () => selectEdge(Number(p.dataset.edge))));
}

function finishConnect(targetId) {
  snapshot();
  const from = nodeById(connectFrom);
  let kind = 'dependsOn';
  if (from && (from.type === 'condition' || from.type === 'segment')) {
    kind = graph.edges.some(e => e.from === from.id && e.kind === 'true') ? 'false' : 'true';
  }
  if (!graph.edges.some(e => e.from === connectFrom && e.to === targetId))
    graph.edges.push({from: connectFrom, to: targetId, kind});
  connectFrom = null;
  refreshWorkflow();
  toast(kind === 'true' ? 'Đã nối nhánh Đúng.' : kind === 'false' ? 'Đã nối nhánh Sai.' : 'Đã nối hai bước.');
}

function startConnectDrag(e, fromId) {
  const from = nodeById(fromId);
  if (!from) return;
  connectFrom = fromId;
  document.querySelectorAll('.node').forEach(n => {
    n.classList.toggle('connecting', n.dataset.node === fromId);
    n.classList.toggle('connect-target', n.dataset.node !== fromId);
  });
  const svg = $('edges');
  const NS = 'http://www.w3.org/2000/svg';
  const temp = document.createElementNS(NS, 'path');
  temp.setAttribute('class', 'temp-edge');
  svg.appendChild(temp);
  const startX = e.clientX, startY = e.clientY;
  let moved = false, raf = 0, last = e;
  const draw = () => {
    raf = 0;
    const rect = $('canvas').getBoundingClientRect();
    const tx = (last.clientX - rect.left) / zoom, ty = (last.clientY - rect.top) / zoom;
    const [x1, y1] = nodeCenterRight(from);
    const mid = Math.max(50, Math.abs(tx - x1) / 2);
    temp.setAttribute('d', `M ${x1} ${y1} C ${x1 + mid} ${y1}, ${tx - mid} ${ty}, ${tx} ${ty}`);
    document.querySelectorAll('.node.connect-target').forEach(n => n.classList.remove('drop-hover'));
    const hover = document.elementFromPoint(last.clientX, last.clientY)?.closest?.('.node');
    if (hover && hover.dataset.node !== fromId) hover.classList.add('drop-hover');
  };
  const move = ev => {
    last = ev;
    if (Math.abs(ev.clientX - startX) + Math.abs(ev.clientY - startY) > 5) moved = true;
    if (!raf) raf = requestAnimationFrame(draw);
  };
  const cleanup = () => {
    document.removeEventListener('pointermove', move);
    document.removeEventListener('pointerup', up);
    if (raf) cancelAnimationFrame(raf);
    temp.remove();
    document.querySelectorAll('.node').forEach(n => n.classList.remove('connect-target', 'drop-hover'));
  };
  const up = ev => {
    cleanup();
    if (!moved) { toast('Đang nối: hãy bấm vào bước đích.'); return; }
    const target = document.elementFromPoint(ev.clientX, ev.clientY)?.closest?.('.node');
    if (target && target.dataset.node !== fromId) finishConnect(target.dataset.node);
    else { connectFrom = null; renderCanvas(); toast('Chưa nối được: hãy thả chuột ngay trên bước đích.'); }
  };
  document.addEventListener('pointermove', move, {passive: true});
  document.addEventListener('pointerup', up);
}
function edgePathD(a, b) {
  const [x1, y1] = nodeCenterRight(a), [x2, y2] = nodeCenterLeft(b);
  const mid = Math.max(50, Math.abs(x2 - x1) / 2);
  return `M ${x1} ${y1} C ${x1 + mid} ${y1}, ${x2 - mid} ${y2}, ${x2} ${y2}`;
}
function updateConnectedEdges(id) {
  const svg = $('edges');
  graph.edges.forEach((e, i) => {
    if (e.from !== id && e.to !== id) return;
    const a = nodeById(e.from), b = nodeById(e.to);
    if (!a || !b) return;
    const path = svg.querySelector(`[data-edge="${i}"]`);
    if (path) path.setAttribute('d', edgePathD(a, b));
    const label = svg.querySelector(`[data-edge-label="${i}"]`);
    if (label) {
      const [x1, y1] = nodeCenterRight(a), [x2, y2] = nodeCenterLeft(b);
      label.setAttribute('x', (x1 + x2) / 2);
      label.setAttribute('y', (y1 + y2) / 2 - 6);
    }
  });
}
function startNodeDrag(e, el, id) {
  const node = nodeById(id);
  const startX = e.clientX, startY = e.clientY, origX = node.x, origY = node.y;
  let moved = false, raf = 0, lastEvent = null;
  try { el.setPointerCapture(e.pointerId); } catch { /* older browsers */ }
  const apply = () => {
    raf = 0;
    if (!lastEvent) return;
    const dx = (lastEvent.clientX - startX) / zoom, dy = (lastEvent.clientY - startY) / zoom;
    if (Math.abs(dx) + Math.abs(dy) > 3 && !moved) {
      snapshot(); moved = true; el.classList.add('dragging');
    }
    if (!moved) return;
    node.x = Math.max(0, origX + dx); node.y = Math.max(0, origY + dy);
    el.style.transform = `translate3d(${node.x - origX}px,${node.y - origY}px,0)`;
    updateConnectedEdges(id);
  };
  const move = ev => {
    lastEvent = ev;
    if (!raf) raf = requestAnimationFrame(apply);
  };
  const up = () => {
    document.removeEventListener('pointermove', move);
    document.removeEventListener('pointerup', up);
    if (raf) cancelAnimationFrame(raf);
    el.classList.remove('dragging');
    el.style.transform = '';
    el.style.left = node.x + 'px'; el.style.top = node.y + 'px';
    if (moved) { renderSentence(); $('wfJson').value = JSON.stringify(graph, null, 2); }
  };
  document.addEventListener('pointermove', move, {passive: true});
  document.addEventListener('pointerup', up);
}

/* ───────────────────────── Wizard ───────────────────────── */
function renderWizard() {
  const ordered = topoOrder(graph);
  const paletteTypes = Object.entries(NODE_DEFS)
    .filter(([, d]) => templateType === 'pricing' ? d.pricing : d.generic);
  $('wizard').innerHTML =
    `<div class="toolbar-group" style="justify-content:center;margin-bottom:12px">
       <label class="inline">Thêm bước
         <select id="wizardAddType">${paletteTypes.map(([t, d]) =>
           `<option value="${t}">${d.icon} ${esc(d.label)}</option>`).join('')}</select></label>
       <span class="muted">Kéo để đổi thứ tự · bấm ＋ để chèn bước</span>
     </div>` +
    ordered.map((n, i) => `
      ${i > 0 ? `<div class="wizard-arrow">↓</div>
        <button class="wizard-add" data-insert-after="${ordered[i - 1].id}" aria-label="Chèn bước tại đây">＋</button>` : ''}
      <div class="wizard-step ${n.id === selectedNodeId ? 'selected' : ''}" draggable="true"
        data-wizard-node="${n.id}" tabindex="0" role="button" aria-label="Bước ${i + 1}: ${esc(n.label)}">
        <div class="wizard-num">${i + 1}</div>
        <div style="flex:1"><strong>${(NODE_DEFS[n.type] || {}).icon || '•'} ${esc(n.label)}</strong>
          <div>${esc(sentenceFor(n))}</div>
          ${effectFor(n.id) ? `<div class="muted">${esc(effectFor(n.id).effectText)}</div>` : ''}</div>
        ${LOCKED_TYPES.has(n.type) ? '<span class="lock">🔒 hệ thống</span>'
          : `<button class="del" data-del-node="${n.id}" aria-label="Xoá bước">✕</button>`}
      </div>`).join('') +
    `<div class="wizard-arrow">↓</div>
     <button class="wizard-add" data-insert-after="${ordered[ordered.length - 1]?.id || ''}" aria-label="Thêm bước cuối">＋</button>`;

  $('wizard').querySelectorAll('[data-wizard-node]').forEach(el => {
    el.addEventListener('click', e => {
      if (e.target.closest('[data-del-node]')) return;
      selectNode(el.dataset.wizardNode);
    });
    el.addEventListener('dragstart', e => e.dataTransfer.setData('text/wizard-node', el.dataset.wizardNode));
    el.addEventListener('dragover', e => e.preventDefault());
    el.addEventListener('drop', e => {
      e.preventDefault();
      const draggedId = e.dataTransfer.getData('text/wizard-node');
      if (!draggedId || draggedId === el.dataset.wizardNode) return;
      snapshot();
      const list = topoOrder(graph);
      const from = list.findIndex(n => n.id === draggedId);
      const to = list.findIndex(n => n.id === el.dataset.wizardNode);
      const [moved] = list.splice(from, 1); list.splice(to, 0, moved);
      list.forEach((n, i) => { n.order = (i + 1) * 10; n.y = 60 + i * 130; });
      refreshWorkflow();
      toast('Đã đổi thứ tự bước.');
    });
  });
  $('wizard').querySelectorAll('[data-insert-after]').forEach(b =>
    b.addEventListener('click', () => addNode($('wizardAddType').value, undefined, undefined, b.dataset.insertAfter || undefined)));
  $('wizard').querySelectorAll('[data-del-node]').forEach(b =>
    b.addEventListener('click', e => { e.stopPropagation(); deleteNode(b.dataset.delNode); }));
}

function selectNode(id, skipCanvas) {
  selectedNodeId = id; selectedEdgeIdx = -1;
  if (skipCanvas) {
    document.querySelectorAll('.node').forEach(n =>
      n.classList.toggle('selected', n.dataset.node === id));
  } else renderCanvas();
  renderWizard(); renderConfig();
}
function selectEdge(idx) {
  selectedEdgeIdx = idx; selectedNodeId = null;
  renderCanvas(); renderEdgeConfig();
}
function refreshWorkflow() {
  renderPalette(); renderCanvas(); renderWizard(); renderSentence(); renderConfig();
  scheduleSimulate();
}

/* ───────────────────────── Config forms ───────────────────────── */
function entityFields(entity) {
  const schema = schemas.find(s => s.entity === entity);
  return schema ? schema.fields : [];
}
function fieldOptions(selected) {
  const trigger = graph.nodes.find(n => n.type === 'trigger');
  const entity = trigger?.config?.entity || 'products';
  const fields = templateType === 'campaign' ? entityFields('customers')
    : templateType === 'crud' || templateType === 'blank' ? entityFields(entity)
    : [{name:'tier',label:'Hạng khách'},{name:'subtotal',label:'Tạm tính'},{name:'region',label:'Khu vực'}];
  const names = new Set(fields.map(f => f.name));
  if (selected && !names.has(selected)) fields.push({name:selected, label:selected});
  return fields.map(f => `<option value="${esc(f.name)}" ${f.name === selected ? 'selected' : ''}>${esc(f.label)} (${esc(f.name)})</option>`).join('');
}
function fieldHtml(label, inner, hint) {
  return `<div class="field"><label>${esc(label)}</label>${inner}${hint ? `<div class="hint">${esc(hint)}</div>` : ''}</div>`;
}
function textInput(key, value, type = 'text', step) {
  return `<input data-config="${key}" type="${type}" ${step ? `step="${step}"` : ''} value="${esc(value ?? '')}"/>`;
}
function selectInput(key, value, options) {
  return `<select data-config="${key}">${options.map(([v, l]) =>
    `<option value="${esc(v)}" ${String(value ?? '') === String(v) ? 'selected' : ''}>${esc(l)}</option>`).join('')}</select>`;
}

function renderConfig() {
  const node = nodeById(selectedNodeId);
  if (!node) {
    $('configTitle').textContent = 'Cấu hình bước';
    $('configBody').innerHTML = '<p class="muted">Bấm vào một bước trên canvas để sửa tại đây. ' +
      'Kéo bước mới từ cột trái, hoặc bấm ＋ trong chế độ Từng bước.</p>';
    return;
  }
  const c = node.config || {};
  $('configTitle').textContent = `${(NODE_DEFS[node.type] || {}).icon || ''} ${node.label}`;
  let html = fieldHtml('Tên bước', `<input id="cfgLabel" value="${esc(node.label)}"/>`);
  if (LOCKED_TYPES.has(node.type)) {
    html += `<p class="muted">🔒 Đây là rule hệ thống chạy thật trong engine
      (${esc(node.metadata?.ruleCode || node.type)}). Bạn có thể di chuyển/nối lại,
      nhưng không sửa logic trực tiếp để tránh phá vỡ tính giá.</p>`;
  }
  switch (node.type) {
    case 'trigger':
      html += fieldHtml('Khi nào chạy?', selectInput('triggerKind', c.triggerKind || 'crud',
        [['crud','Khi dữ liệu thay đổi (CRUD)'],['schedule','Theo lịch / campaign'],['manual','Chạy thủ công'],['webhook','Webhook (mô phỏng)']]));
      html += fieldHtml('Loại dữ liệu', selectInput('entity', c.entity || 'products',
        schemas.map(s => [s.entity, s.label])));
      html += fieldHtml('Thao tác', selectInput('operation', c.operation || 'Create',
        [['Create','Tạo mới'],['Update','Cập nhật'],['Delete','Xoá']]));
      html += fieldHtml('Thời điểm', selectInput('timing', c.timing || 'Before',
        [['Before','Trước khi lưu (chặn/sửa được)'],['After','Sau khi lưu (thông báo/duyệt)']]));
      html += fieldHtml('Lịch chạy (campaign)', textInput('schedule', c.schedule),
        'Ví dụ: “9h sáng thứ 2 hằng tuần”. Bản demo chạy khi bạn bấm nút.');
      break;
    case 'condition': case 'segment': case 'validation':
      html += fieldHtml('Trường dữ liệu', `<select data-config="field">${fieldOptions(c.field)}</select>`);
      html += fieldHtml('So sánh', selectInput('operator', c.operator || 'eq', OPERATORS));
      html += fieldHtml('Giá trị', textInput('value', c.value),
        'Ví dụ: vip, 0, 1000. Danh sách cách nhau bằng dấu phẩy khi chọn “thuộc danh sách”.');
      if (node.type === 'validation')
        html += fieldHtml('Thông báo khi chặn', textInput('message', c.message),
          'Người dùng sẽ thấy câu này khi dữ liệu bị chặn.');
      break;
    case 'setField':
      html += fieldHtml('Trường cần đặt', `<select data-config="field">${fieldOptions(c.field)}</select>`);
      html += fieldHtml('Công thức', textInput('formula', c.formula),
        'Ví dụ: price * 1.05, totalSpent + 100, hoặc chữ trong dấu nháy đơn.');
      break;
    case 'decisionTable':
      html += fieldHtml('Bảng quyết định', selectInput('tableId', c.tableId || 'discount-pricing',
        [['discount-pricing','Giảm giá theo hạng & giá trị đơn'],['shipping-pricing','Phí vận chuyển theo khu vực'],['tax-pricing','Thuế theo quốc gia']]));
      break;
    case 'coupon':
      html += fieldHtml('Mã coupon', textInput('code', c.code), 'Ví dụ WELCOME10, SALE20, FREESHIP, VIPONLY.');
      break;
    case 'customDiscount':
      html += fieldHtml('Kiểu giảm', selectInput('mode', c.mode || 'percent',
        [['percent','Theo phần trăm (%)'],['fixed','Số tiền cố định']]));
      html += fieldHtml('Mức giảm', textInput('value', c.value, 'number', '0.01'));
      html += fieldHtml('Đơn tối thiểu', textInput('minSubtotal', c.minSubtotal ?? 0, 'number', '1'));
      html += fieldHtml('Chỉ hạng khách', selectInput('requiredTier', c.requiredTier || '',
        [['','Mọi hạng'],['silver','Silver'],['gold','Gold'],['vip','VIP']]));
      break;
    case 'shipping':
      html += fieldHtml('Cách tính', selectInput('mode', c.mode || 'threshold',
        [['threshold','Miễn phí từ ngưỡng đơn'],['flat','Phí cố định']]));
      html += fieldHtml('Miễn phí khi đơn từ', textInput('freeShippingThreshold', c.freeShippingThreshold ?? 0, 'number', '1'));
      html += fieldHtml('Phí cố định', textInput('flatFee', c.flatFee ?? 0, 'number', '0.01'));
      break;
    case 'tax':
      html += fieldHtml('Thuế suất % (để trống = theo quốc gia)', textInput('taxRatePercent', c.taxRatePercent, 'number', '0.1'));
      break;
    case 'risk':
      html += fieldHtml('Ngưỡng điểm cần duyệt (để trống = của shop)', textInput('reviewThreshold', c.reviewThreshold, 'number', '1'),
        'Điểm rủi ro từ ngưỡng này trở lên sẽ cần duyệt tay.');
      break;
    case 'tier':
      html += fieldHtml('Coi khách như hạng', selectInput('tierOverride', c.tierOverride || '',
        [['','Giữ nguyên hạng thật'],['standard','Standard'],['silver','Silver'],['gold','Gold'],['vip','VIP']]));
      break;
    case 'discount':
      html += fieldHtml('Giảm (%)', textInput('percent', c.percent, 'number', '0.1'));
      html += fieldHtml('Giỏ hàng giả định để ước tính', textInput('assumedBasket', c.assumedBasket ?? 200, 'number', '1'));
      break;
    case 'createCoupon':
      html += fieldHtml('Mã coupon', textInput('code', c.code));
      html += fieldHtml('Giảm (%)', textInput('percent', c.percent, 'number', '0.1'));
      html += fieldHtml('Giảm tối đa', textInput('maxDiscount', c.maxDiscount, 'number', '1'));
      break;
    case 'approval':
      html += fieldHtml('Nội dung yêu cầu duyệt', textInput('message', c.message));
      break;
    case 'notification':
      html += fieldHtml('Kênh', selectInput('channel', c.channel || 'email',
        [['email','Email'],['sms','SMS'],['zalo','Zalo']]));
      html += fieldHtml('Nội dung', `<textarea data-config="message" rows="3">${esc(c.message || '')}</textarea>`,
        'Chèn dữ liệu bằng {name}, {email}, {price}… Demo ghi vào hộp thư đi, không gửi thật.');
      break;
    case 'generatePdf': case 'pdfOutput':
      html += fieldHtml('Loại PDF', selectInput('documentType', c.documentType || 'invoice',
        [['invoice','Hoá đơn'],['quotation','Báo giá'],['decision-report','Báo cáo quyết định giá']]));
      break;
  }
  if (!LOCKED_TYPES.has(node.type))
    html += `<button class="btn secondary" id="cfgDelete">🗑 Xoá bước này</button>`;
  $('configBody').innerHTML = html;

  const rerenderSoon = debounce(() => { renderCanvas(); renderWizard(); renderSentence(); }, 120);
  $('cfgLabel').addEventListener('input', e => {
    node.label = e.target.value;
    rerenderSoon();
  });
  $('configBody').querySelectorAll('[data-config]').forEach(el => {
    el.addEventListener('input', () => {
      node.config ||= {};
      const raw = el.value;
      node.config[el.dataset.config] =
        el.type === 'number' ? (raw === '' ? null : Number(raw)) : raw;
      rerenderSoon();
      scheduleSimulate();
    });
    el.addEventListener('change', () => { renderConfig(); });
  });
  $('cfgDelete')?.addEventListener('click', () => deleteNode(node.id));
}

function renderEdgeConfig() {
  const edge = graph.edges[selectedEdgeIdx];
  if (!edge) return;
  $('configTitle').textContent = 'Đường nối';
  $('configBody').innerHTML =
    `<p><strong>${esc(nodeById(edge.from)?.label)}</strong> → <strong>${esc(nodeById(edge.to)?.label)}</strong></p>
     <div class="field"><label>Loại đường nối</label>
       <select id="edgeKind">
         <option value="dependsOn" ${edge.kind === 'dependsOn' ? 'selected' : ''}>Thường (chạy tiếp)</option>
         <option value="true" ${edge.kind === 'true' ? 'selected' : ''}>Nhánh Đúng</option>
         <option value="false" ${edge.kind === 'false' ? 'selected' : ''}>Nhánh Sai</option>
       </select>
       <div class="hint">Nhánh Đúng/Sai dùng sau bước Điều kiện.</div></div>
     <button class="btn secondary" id="edgeDelete">🗑 Xoá đường nối</button>`;
  $('edgeKind').addEventListener('change', e => {
    snapshot(); edge.kind = e.target.value; refreshWorkflow();
  });
  $('edgeDelete').addEventListener('click', () => {
    snapshot(); graph.edges.splice(selectedEdgeIdx, 1); selectedEdgeIdx = -1; refreshWorkflow();
    toast('Đã xoá đường nối.');
  });
}

/* ───────────────────────── Simulation panels ───────────────────────── */
function cartPayload() {
  return {
    tenantId: cart.tenantId,
    customer: {id:'studio-customer', name: cart.customerName, tier: cart.tier,
      loyaltyYears: Number(cart.loyaltyYears), isFirstOrder:false,
      ordersLastHour:0, failedPayments24h:0, couponUses24h:0},
    items: [{sku:'SKU1', name:'Sản phẩm mẫu', category:'electronics',
      unitPrice:Number(cart.unitPrice), quantity:Number(cart.quantity), stock:Number(cart.stock)}],
    couponCode: cart.coupon || null, region: cart.region, country:'VN',
    isCampaignPeriod:false, paymentMethod:'card'
  };
}

function renderSimPanel() {
  if (templateType === 'pricing') renderPricingSim();
  else if (templateType === 'campaign') renderCampaignSim();
  else renderGenericSim();
}

function renderPricingSim() {
  $('simTitle').textContent = 'Giỏ hàng mẫu & kết quả';
  const r = simResult?.result, b = simResult?.baseline;
  $('simBody').innerHTML = `
    <div class="toolbar-group">
      <button class="chip" data-cart-preset="vip">VIP + coupon</button>
      <button class="chip" data-cart-preset="standard">Khách thường</button>
      <button class="chip" data-cart-preset="stock">Hết hàng</button>
    </div>
    ${fieldHtml('Shop', selectInput('__tenant', cart.tenantId, [['default','Muonroi Store'],['fashion-shop','Fashion Shop']]))}
    ${fieldHtml('Hạng khách', selectInput('__tier', cart.tier, [['standard','Standard'],['silver','Silver'],['gold','Gold'],['vip','VIP']]))}
    <div style="display:grid;grid-template-columns:1fr 1fr;gap:10px">
      <div>${fieldHtml('Đơn giá', `<input data-cart="unitPrice" type="number" value="${cart.unitPrice}"/>`)}</div>
      <div>${fieldHtml('Số lượng', `<input data-cart="quantity" type="number" value="${cart.quantity}"/>`)}</div>
      <div>${fieldHtml('Tồn kho', `<input data-cart="stock" type="number" value="${cart.stock}"/>`)}</div>
      <div>${fieldHtml('Coupon', `<input data-cart="coupon" value="${esc(cart.coupon)}"/>`)}</div>
    </div>
    ${fieldHtml('Khu vực giao', selectInput('__region', cart.region,
      [['VN-HCM','TP.HCM'],['VN-HN','Hà Nội'],['VN-OTHER','Tỉnh khác'],['INTL','Quốc tế']]))}
    <div class="toolbar-group">
      <button class="btn primary" id="simRun">▶ Chạy thử</button>
      <button class="btn secondary" id="simPdf">⬇ Tải PDF kết quả</button>
    </div>
    <div id="simResult">${r ? pricingResultHtml(r, b) : '<p class="muted">Đang tính…</p>'}</div>`;
  $('simBody').querySelectorAll('[data-cart]').forEach(el =>
    el.addEventListener('input', () => { cart[el.dataset.cart] = el.value; scheduleSimulate(); }));
  $('simBody').querySelectorAll('select[data-config^="__"]').forEach(el =>
    el.addEventListener('change', () => {
      const key = {__tenant:'tenantId', __tier:'tier', __region:'region'}[el.dataset.config];
      cart[key] = el.value; scheduleSimulate();
    }));
  $('simBody').querySelectorAll('[data-cart-preset]').forEach(btn =>
    btn.addEventListener('click', () => {
      if (btn.dataset.cartPreset === 'vip') Object.assign(cart, {tier:'vip', unitPrice:600, quantity:1, stock:5, coupon:'WELCOME10', loyaltyYears:6});
      if (btn.dataset.cartPreset === 'standard') Object.assign(cart, {tier:'standard', unitPrice:120, quantity:1, stock:5, coupon:'', loyaltyYears:0});
      if (btn.dataset.cartPreset === 'stock') Object.assign(cart, {tier:'standard', unitPrice:300, quantity:2, stock:1, coupon:''});
      renderPricingSim(); scheduleSimulate();
    }));
  $('simRun').addEventListener('click', () => runPricingSim(true));
  $('simPdf').addEventListener('click', downloadSimPdf);
}

function pricingResultHtml(r, b) {
  const decisionLabel = {approve:'✅ Duyệt tự động', review:'⚠️ Cần duyệt tay', reject:'⛔ Từ chối'}[r.decision] || r.decision;
  const max = Math.max(r.subtotal, 1);
  const bar = (label, value, cls) => `<div class="wf-row"><span>${label}</span>
    <div class="wf-bar"><div class="wf-fill ${cls || ''}" style="width:${Math.min(100, Math.abs(value) / max * 100)}%"></div></div>
    <span class="num">${money(value)}</span></div>`;
  return `<div class="result-big decision-${esc(r.decision)}">${decisionLabel}</div>
    <p>Tổng cộng <strong>${money(r.grandTotal)} ${esc(r.currency)}</strong>
    ${b ? `· so với quy trình gốc <strong>${simResult.deltaVsBaseline <= 0 ? 'giảm' : 'tăng'} ${money(Math.abs(simResult.deltaVsBaseline))}</strong>` : ''}</p>
    <div class="waterfall">
      ${bar('Tạm tính', r.subtotal)}
      ${bar('Giảm giá', -r.discountAmount, 'negative')}
      ${bar('Coupon', -r.couponDiscountAmount, 'negative')}
      ${bar('Vận chuyển', r.shippingFee)}
      ${bar('Thuế', r.taxAmount)}
      ${bar('Tổng cộng', r.grandTotal, 'total')}
    </div>
    <h3>Vì sao có giá này?</h3>
    <ul>${(simResult.explanations || []).map(e => `<li>${esc(e)}</li>`).join('') || '<li>Không có ưu đãi nào được áp dụng.</li>'}</ul>`;
}

async function runPricingSim(animate) {
  if (validateClient().some(i => i.level === 'error')) return;
  try {
    simResult = await api('/api/studio/workflows/simulate', {
      method:'POST', body: JSON.stringify({graph, request: cartPayload()})});
    renderCanvas(); renderWizard();
    const el = $('simResult');
    if (el) el.innerHTML = pricingResultHtml(simResult.result, simResult.baseline);
    if (animate) await animateNodes(simResult.executionOrder);
  } catch (e) {
    if (e.data?.errors) {
      $('wfValidation').innerHTML = e.data.errors.map(i =>
        `<div class="issue error">⛔ ${esc(i.message)}</div>`).join('');
    } else toast('Không chạy thử được: ' + e.message);
  }
}

async function animateNodes(order) {
  for (const id of order || []) {
    document.querySelectorAll('.node.running').forEach(n => n.classList.remove('running'));
    document.querySelector(`[data-node="${CSS.escape(id)}"]`)?.classList.add('running');
    await new Promise(r => setTimeout(r, 420));
  }
  document.querySelectorAll('.node.running').forEach(n => n.classList.remove('running'));
  toast('Chạy thử xong — xem giải thích ở cột kết quả.');
}

async function downloadSimPdf() {
  const type = simResult?.pdfDocumentType || 'invoice';
  const path = {invoice:'/api/pdf/invoice', quotation:'/api/pdf/quotation',
    'decision-report':'/api/pdf/decision-report'}[type] || '/api/pdf/invoice';
  const res = await fetch(path, {method:'POST', headers: apiHeaders(), body: JSON.stringify(cartPayload())});
  if (!res.ok) { toast('Không tạo được PDF.'); return; }
  const blob = await res.blob();
  const a = document.createElement('a');
  a.href = URL.createObjectURL(blob); a.download = type + '.pdf'; a.click();
  URL.revokeObjectURL(a.href);
  toast('Đã tải PDF kết quả.');
}

function triggerConfig() {
  return graph.nodes.find(n => n.type === 'trigger')?.config || {};
}
function renderGenericSim() {
  $('simTitle').textContent = 'Chạy thử quy tắc';
  const t = triggerConfig();
  const entity = t.entity || 'products';
  const fields = entityFields(entity);
  const sample = {products:{name:'Sản phẩm mẫu', sku:'SKU-MOI', price:-5, stock:3, category:'electronics'},
    customers:{name:'Khách mẫu', email:'khach@example.com', tier:'vip', totalSpent:1000, lastOrderDays:5},
    orders:{customerName:'Khách mẫu', total:500, quantity:1, status:'new'},
    promotions:{code:'MOI10', discountPercent:10, active:true}}[entity] || {};
  $('simBody').innerHTML = `
    <p class="muted">Nhập dữ liệu mẫu rồi bấm chạy thử. Đây là chạy khô — chưa lưu gì cả.
    Khi bạn <b>Xuất bản</b>, quy tắc sẽ áp dụng thật ở tab Dữ liệu của tôi.</p>
    ${fields.map(f => fieldHtml(f.label,
      f.type === 'select'
        ? `<select data-sample="${f.name}">${(f.options || []).map(o =>
            `<option ${String(sample[f.name]) === o ? 'selected' : ''}>${esc(o)}</option>`).join('')}</select>`
        : f.type === 'bool'
          ? `<select data-sample="${f.name}"><option value="true">Bật</option><option value="false">Tắt</option></select>`
          : `<input data-sample="${f.name}" type="${f.type === 'number' ? 'number' : 'text'}" value="${esc(sample[f.name] ?? '')}"/>`
    )).join('')}
    <button class="btn primary" id="genericRun">▶ Chạy thử quy tắc</button>
    <div id="genericResult">${genericResult ? genericResultHtml() : ''}</div>`;
  $('genericRun').addEventListener('click', async () => {
    const record = {};
    $('simBody').querySelectorAll('[data-sample]').forEach(el => {
      record[el.dataset.sample] = el.type === 'number' ? Number(el.value)
        : el.value === 'true' ? true : el.value === 'false' && el.tagName === 'SELECT' ? false : el.value;
    });
    try {
      genericResult = await api('/api/studio/workflows/simulate-generic', {method:'POST',
        body: JSON.stringify({graph, tenantId:'default', entity, operation: t.operation || 'Create', record})});
      $('genericResult').innerHTML = genericResultHtml();
      await animateNodes(genericResult.trace.map(x => x.nodeId));
    } catch (e) { toast('Không chạy thử được: ' + e.message); }
  });
}
function genericResultHtml() {
  const r = genericResult;
  return `${r.rejected
      ? `<div class="issue error" style="background:#fde8e8;border-radius:10px;padding:11px">⛔ <strong>Bị chặn:</strong> ${esc(r.rejectMessage)}</div>`
      : `<div class="issue" style="background:#e9f7ee;border-radius:10px;padding:11px">✅ <strong>Được lưu.</strong> Dữ liệu sau quy tắc: ${esc(JSON.stringify(r.record))}</div>`}
    <ul class="trace">${r.trace.map(t =>
      `<li class="${t.isSuccess ? 'ok' : 'bad'}"><strong>${esc(t.label)}:</strong> ${esc(t.effectText)}</li>`).join('')}</ul>`;
}

function renderCampaignSim() {
  $('simTitle').textContent = 'Campaign: chạy thử & chạy thật';
  const r = campaignResult;
  $('simBody').innerHTML = `
    <p class="muted">Chạy thử sẽ đếm khách khớp nhóm, ước tính chi phí và xem trước coupon.
    Chạy thật sẽ tạo coupon và ghi thông báo vào <b>Hộp thư đi</b> (demo không gửi email thật).</p>
    <div class="toolbar-group">
      <button class="btn primary" id="campaignSimBtn">▶ Chạy thử campaign</button>
      <button class="btn" id="campaignRunBtn">🚀 Chạy campaign</button>
    </div>
    <div id="campaignResult">${r ? campaignResultHtml() : '<p class="muted">Chưa chạy thử.</p>'}</div>`;
  $('campaignSimBtn').addEventListener('click', async () => {
    try {
      campaignResult = await api('/api/studio/campaigns/simulate', {method:'POST',
        body: JSON.stringify({graph, tenantId:'default'})});
      $('campaignResult').innerHTML = campaignResultHtml();
      toast(`Có ${campaignResult.matchedCount} khách khớp nhóm.`);
    } catch (e) { toast('Không chạy thử được: ' + e.message); }
  });
  $('campaignRunBtn').addEventListener('click', async () => {
    if (!confirm('Chạy campaign thật? Coupon sẽ được tạo và thông báo ghi vào hộp thư đi (không gửi email thật).')) return;
    try {
      campaignResult = await api('/api/studio/campaigns/run', {method:'POST',
        body: JSON.stringify({graph, tenantId:'default'})});
      $('campaignResult').innerHTML = campaignResultHtml();
      toast(`Campaign xong: ${campaignResult.matchedCount} khách, coupon ${campaignResult.couponCode}.`);
      loadOutbox();
    } catch (e) { toast('Không chạy được campaign: ' + e.message); }
  });
}
function campaignResultHtml() {
  const r = campaignResult;
  return `<div class="result-big">${r.matchedCount} khách khớp nhóm</div>
    <p>Coupon <strong>${esc(r.couponCodePreview || r.couponCode)}</strong> giảm ${r.discountPercent}% ·
    chi phí ước tính <strong>${money(r.estimatedCost)}</strong>
    ${r.outboxCreated != null ? `· đã ghi ${r.outboxCreated} thông báo vào hộp thư đi` : ''}</p>
    ${r.matched ? `<table><tr><th>Khách</th><th>Hạng</th><th class="num">Đã chi</th></tr>
      ${r.matched.map(m => `<tr><td>${esc(m.name)}<br/><span class="muted">${esc(m.email)}</span></td>
        <td>${esc(m.tier)}</td><td class="num">${money(m.totalSpent)}</td></tr>`).join('')}</table>` : ''}
    <p class="muted">${esc(r.note || '')}</p>
    ${r.trace ? `<ul class="trace">${r.trace.map(t =>
      `<li class="${t.isSuccess ? 'ok' : 'bad'}"><strong>${esc(t.label)}:</strong> ${esc(t.effectText)}</li>`).join('')}</ul>` : ''}`;
}

const scheduleSimulate = debounce(() => {
  if (templateType === 'pricing') runPricingSim(false);
}, 450);

/* ───────────────────────── Templates / save / load ───────────────────────── */
async function loadTemplate(key, name) {
  const tpl = templates[key];
  if (!tpl) return;
  graph = JSON.parse(JSON.stringify(tpl.graph));
  templateType = key;
  selectedNodeId = null; selectedEdgeIdx = -1; simResult = null;
  genericResult = null; campaignResult = null; undoStack = [];
  $('wfName').value = name || tpl.title;
  renderSimPanel();
  refreshWorkflow();
}
async function loadSavedWorkflows() {
  try {
    const list = await api('/api/studio/workflows?tenantId=default');
    $('wfSaved').innerHTML = '<option value="">— chọn để mở —</option>' +
      list.map(w => `<option value="${w.id}">${esc(w.name)} · v${w.version} · ${w.status === 'published' ? 'đã xuất bản' : 'nháp'}</option>`).join('');
  } catch { /* optional */ }
}
async function saveWorkflow(status) {
  try {
    const saved = await api('/api/studio/workflows', {method:'POST', body: JSON.stringify({
      tenantId:'default', name: $('wfName').value.trim() || 'Quy trình của tôi', status, graph})});
    toast(status === 'published'
      ? `Đã xuất bản “${saved.name}” (phiên bản ${saved.version}). Quy tắc bắt đầu áp dụng thật.`
      : `Đã lưu nháp “${saved.name}” (phiên bản ${saved.version}).`);
    loadSavedWorkflows();
  } catch (e) { toast('Không lưu được: ' + e.message); }
}

/* ───────────────────────── Data tab ───────────────────────── */
let currentEntity = 'products';
let editingRecordId = null;
async function loadSchemas() {
  schemas = await api('/api/dynamic/schemas');
  $('entityTabs').innerHTML = schemas.map(s =>
    `<button class="btn ${s.entity === currentEntity ? 'primary' : 'secondary'}" data-entity="${s.entity}">${esc(s.label)}</button>`).join('');
  $('entityTabs').querySelectorAll('[data-entity]').forEach(b =>
    b.addEventListener('click', () => { currentEntity = b.dataset.entity; editingRecordId = null; loadSchemas(); loadData(); }));
}
async function loadData() {
  const schema = schemas.find(s => s.entity === currentEntity);
  if (!schema) return;
  const records = await api(`/api/dynamic/${currentEntity}?tenantId=default`);
  $('dataTable').innerHTML = records.length ? `<table><tr>${schema.fields.map(f => `<th>${esc(f.label)}</th>`).join('')}<th></th></tr>
    ${records.map(r => `<tr>${schema.fields.map(f => `<td>${esc(r.data[f.name] ?? '')}</td>`).join('')}
      <td style="white-space:nowrap">
        <button class="btn secondary small" data-edit-record="${r.id}">Sửa</button>
        <button class="btn secondary small" data-del-record="${r.id}">Xoá</button></td></tr>`).join('')}</table>`
    : '<p class="muted">Chưa có dữ liệu. Hãy thêm bản ghi đầu tiên bằng form bên cạnh.</p>';
  $('dataTable').querySelectorAll('[data-edit-record]').forEach(b =>
    b.addEventListener('click', () => {
      const rec = records.find(r => r.id === Number(b.dataset.editRecord));
      editingRecordId = rec.id;
      $('dataFormTitle').textContent = 'Sửa bản ghi #' + rec.id;
      renderDataForm(rec.data);
    }));
  $('dataTable').querySelectorAll('[data-del-record]').forEach(b =>
    b.addEventListener('click', async () => {
      if (!confirm('Xoá bản ghi này? Quy tắc đã xuất bản (nếu có) sẽ chạy trước khi xoá.')) return;
      try {
        const result = await api(`/api/dynamic/${currentEntity}/${b.dataset.delRecord}?tenantId=default`, {method:'DELETE'});
        showDataTrace(result, 'Đã xoá bản ghi.');
        loadData();
      } catch (e) { showDataError(e); }
    }));
  renderDataForm({});
}
function renderDataForm(data) {
  const schema = schemas.find(s => s.entity === currentEntity);
  $('dataForm').innerHTML = schema.fields.map(f => fieldHtml(f.label,
    f.type === 'select'
      ? `<select data-field="${f.name}">${(f.options || []).map(o =>
          `<option ${String(data[f.name] ?? '') === o ? 'selected' : ''}>${esc(o)}</option>`).join('')}</select>`
      : f.type === 'bool'
        ? `<select data-field="${f.name}"><option value="true" ${data[f.name] ? 'selected' : ''}>Bật</option>
           <option value="false" ${!data[f.name] ? 'selected' : ''}>Tắt</option></select>`
        : `<input data-field="${f.name}" type="${f.type === 'number' ? 'number' : 'text'}"
             step="0.01" value="${esc(data[f.name] ?? '')}"/>`
  )).join('');
}
function readDataForm() {
  const schema = schemas.find(s => s.entity === currentEntity);
  const data = {};
  $('dataForm').querySelectorAll('[data-field]').forEach(el => {
    const field = schema.fields.find(f => f.name === el.dataset.field);
    data[el.dataset.field] = field?.type === 'number' ? Number(el.value)
      : field?.type === 'bool' ? el.value === 'true' : el.value;
  });
  return data;
}
function showDataTrace(result, headline) {
  $('dataTrace').innerHTML = `<div class="issue" style="background:#e9f7ee;border-radius:10px;padding:11px;margin-top:12px">
      ✅ <strong>${esc(headline)}</strong></div>
    ${(result.trace || []).length
      ? `<h3>Quy tắc đã chạy</h3><ul class="trace">${result.trace.map(t =>
          `<li class="${t.isSuccess ? 'ok' : 'bad'}"><strong>${esc(t.label)}:</strong> ${esc(t.effectText)}</li>`).join('')}</ul>`
      : '<p class="muted">Chưa có quy tắc đã xuất bản nào cho thao tác này.</p>'}`;
}
function showDataError(e) {
  const trace = e.data?.trace || [];
  $('dataTrace').innerHTML = `<div class="issue error" style="background:#fde8e8;border-radius:10px;padding:11px;margin-top:12px">
      ⛔ <strong>Bị chặn bởi quy tắc${e.data?.workflow ? ' “' + esc(e.data.workflow) + '”' : ''}:</strong> ${esc(e.message)}</div>
    ${trace.length ? `<ul class="trace">${trace.map(t =>
      `<li class="${t.isSuccess ? 'ok' : 'bad'}"><strong>${esc(t.label)}:</strong> ${esc(t.effectText)}</li>`).join('')}</ul>` : ''}`;
  toast('Bị chặn: ' + e.message);
}
async function saveDataRecord() {
  const data = readDataForm();
  try {
    const result = editingRecordId
      ? await api(`/api/dynamic/${currentEntity}/${editingRecordId}?tenantId=default`,
          {method:'PUT', body: JSON.stringify(data)})
      : await api(`/api/dynamic/${currentEntity}?tenantId=default`,
          {method:'POST', body: JSON.stringify(data)});
    showDataTrace(result, editingRecordId ? 'Đã cập nhật bản ghi.' : 'Đã tạo bản ghi mới.');
    toast('Đã lưu dữ liệu.');
    editingRecordId = null;
    $('dataFormTitle').textContent = 'Thêm mới';
    loadData(); loadOutbox();
  } catch (e) { showDataError(e); }
}

/* ───────────────────────── Outbox ───────────────────────── */
async function loadOutbox() {
  try {
    const items = await api('/api/studio/outbox?tenantId=default&take=50');
    $('outboxList').innerHTML = items.length
      ? `<table><tr><th>Thời gian</th><th>Loại</th><th>Người nhận</th><th>Nội dung</th></tr>
         ${items.map(o => `<tr><td>${esc(new Date(o.createdAt).toLocaleString('vi-VN'))}</td>
           <td>${esc(o.kind)}</td><td>${esc(o.recipient)}</td>
           <td><strong>${esc(o.subject)}</strong><br/><span class="muted">${esc(String(o.body).slice(0, 180))}</span></td></tr>`).join('')}</table>`
      : '<p class="muted">Hộp thư đi đang trống. Chạy campaign hoặc xuất bản quy tắc thông báo để thấy nội dung tại đây.</p>';
  } catch (e) { $('outboxList').textContent = e.message; }
}

/* ───────────────────────── PDF Designer ───────────────────────── */
const FIELD_GROUPS = [
  ['Shop', [['shop.name','Tên shop'],['shop.tenantId','Mã shop']]],
  ['Khách hàng', [['customer.name','Tên khách'],['customer.id','Mã khách'],['customer.tier','Hạng khách']]],
  ['Đơn hàng', [['order.subtotal','Tạm tính'],['order.discount','Giảm giá'],['order.coupon','Coupon'],
    ['order.shipping','Vận chuyển'],['order.tax','Thuế'],['order.total','Tổng cộng'],
    ['order.decision','Quyết định'],['order.riskScore','Điểm rủi ro'],['order.couponCode','Mã coupon'],
    ['order.region','Khu vực'],['order.country','Quốc gia'],['order.date','Ngày']]]
];
const TOOLBOX = [
  ['label','🏷️ Nhãn chữ','Chữ cố định hoặc kèm biến'],
  ['field','🔗 Trường dữ liệu','Gắn với dữ liệu đơn hàng'],
  ['heading','🔠 Tiêu đề','Chữ lớn, đậm'],
  ['brandHeader','🏪 Tên thương hiệu','Tên shop nổi bật'],
  ['imagePlaceholder','🖼️ Logo (khung chờ)','Khung logo/thương hiệu'],
  ['itemsTable','📋 Bảng sản phẩm','Danh sách mặt hàng'],
  ['discountLines','💸 Dòng giảm giá','Giảm giá + coupon'],
  ['totals','🧮 Bảng tổng tiền','Tạm tính → tổng cộng'],
  ['conditionalBadge','⭐ Nhãn điều kiện','Chỉ hiện khi VIP/cần duyệt/có coupon'],
  ['note','📝 Ghi chú','Lời cảm ơn, lưu ý'],
  ['terms','📜 Điều khoản','Điều khoản đổi trả…'],
  ['qrPlaceholder','▦ Mã QR (khung chờ)','Khung QR thanh toán'],
  ['signature','✍️ Chữ ký','Dòng ký tên'],
  ['line','➖ Đường kẻ','Đường phân cách'],
  ['spacer','↕️ Khoảng trống','Giãn cách dọc'],
  ['pageInfo','📄 Thông tin trang','Số trang / ngày']
];
const BAND_LABELS = {reportHeader:'Đầu báo cáo · Report Header', pageHeader:'Đầu trang · Page Header',
  detail:'Chi tiết · Detail', reportFooter:'Cuối báo cáo · Report Footer', pageFooter:'Cuối trang · Page Footer'};
let pdfTemplate = null;
let selectedControlId = null;
let pdfBlobUrl = null;

function allControls() {
  return (pdfTemplate?.bands || []).flatMap(b => b.controls.map(c => ({band: b, control: c})));
}
function findControl(id) { return allControls().find(x => x.control.id === id); }

function renderFieldList() {
  $('fieldList').innerHTML = FIELD_GROUPS.map(([group, fields]) =>
    `<div class="field-group">${esc(group)}</div>` + fields.map(([name, label]) =>
      `<button class="field-item" draggable="true" data-field-drag="${name}"
        title="Kéo vào một vùng của mẫu, hoặc bấm để thêm vào cuối báo cáo">
        ${esc(label)} <code>{{${esc(name)}}}</code></button>`).join('')
  ).join('');
  $('pdfToolbox').innerHTML = TOOLBOX.map(([type, label, desc]) =>
    `<button class="palette-item" draggable="true" data-tool-drag="${type}" title="${esc(desc)}">
      <span>${esc(label)}<span class="desc">${esc(desc)}</span></span></button>`).join('');
  document.querySelectorAll('[data-field-drag]').forEach(el => {
    el.addEventListener('dragstart', e => e.dataTransfer.setData('text/pdf-field', el.dataset.fieldDrag));
    el.addEventListener('click', () => addPdfControl('field', 'reportFooter', `{{${el.dataset.fieldDrag}}}`));
  });
  document.querySelectorAll('[data-tool-drag]').forEach(el => {
    el.addEventListener('dragstart', e => e.dataTransfer.setData('text/pdf-tool', el.dataset.toolDrag));
    el.addEventListener('click', () => addPdfControl(el.dataset.toolDrag,
      el.dataset.toolDrag === 'itemsTable' ? 'detail' : 'reportFooter'));
  });
}

function defaultControlText(type) {
  return {label:'Nhãn mới', field:'{{order.total}}', heading:'TIÊU ĐỀ', brandHeader:'{{shop.name}}',
    imagePlaceholder:'{{shop.name}}', conditionalBadge:'★ Ưu đãi dành cho khách VIP',
    note:'Cảm ơn {{customer.name}} đã mua hàng!', terms:'Điều khoản: đổi trả trong 7 ngày.',
    qrPlaceholder:'Quét mã để thanh toán {{order.total}}', signature:'Người bán ký tên',
    pageInfo:'Trang counter(page)/counter(pages)'}[type] || '';
}
function addPdfControl(type, bandType, text) {
  const band = pdfTemplate.bands.find(b => b.type === bandType) || pdfTemplate.bands[0];
  const control = {id: uid('ctrl'), type, text: text ?? defaultControlText(type),
    condition: type === 'conditionalBadge' ? 'vip' : 'always',
    expression: type === 'field' ? (text || '{{order.total}}') : null,
    format: 'text', widthPercent: 100,
    style: {color:null, align: type === 'conditionalBadge' ? 'center' : 'left',
      fontSize: type === 'heading' ? 16 : type === 'brandHeader' ? 20 : 11,
      bold: ['heading','brandHeader','conditionalBadge'].includes(type),
      background: type === 'conditionalBadge' ? '#fff3cd' : null}};
  band.controls.push(control);
  selectedControlId = control.id;
  renderBands(); renderPdfProps(); schedulePdfPreview();
  toast('Đã thêm khối vào mẫu PDF.');
}

function renderBands() {
  $('bands').innerHTML = pdfTemplate.bands.map(band => `
    <div class="band" data-band="${band.type}">
      <div class="band-title">${esc(BAND_LABELS[band.type] || band.label || band.type)}</div>
      ${band.controls.length ? band.controls.map(c => `
        <div class="control ${c.id === selectedControlId ? 'selected' : ''}" draggable="true"
          data-control="${c.id}" tabindex="0" role="button"
          aria-label="Khối ${esc(c.type)}: ${esc(c.text || '')}"
          style="width:${Math.min(100, Math.max(20, c.widthPercent || 100))}%">
          <span class="ctrl-text">
            <span class="ctrl-type">${esc(c.type)}${c.condition && c.condition !== 'always' ? ' · chỉ hiện: ' + esc(c.condition) : ''}</span><br/>
            <span style="font-size:${Math.min(22, c.style?.fontSize || 11)}px;${c.style?.bold ? 'font-weight:800;' : ''}
              ${c.style?.color ? 'color:' + esc(c.style.color) + ';' : ''}">${esc(c.text || '(khối dữ liệu)')}</span>
          </span>
          <button class="del" data-del-control="${c.id}" aria-label="Xoá khối">✕</button>
        </div>`).join('')
      : '<div class="band-empty">Kéo trường dữ liệu hoặc công cụ vào vùng này</div>'}
    </div>`).join('');
  $('pdfJson').value = JSON.stringify(pdfTemplate, null, 2);

  document.querySelectorAll('.band').forEach(bandEl => {
    bandEl.addEventListener('dragover', e => { e.preventDefault(); bandEl.classList.add('drag-over'); });
    bandEl.addEventListener('dragleave', () => bandEl.classList.remove('drag-over'));
    bandEl.addEventListener('drop', e => {
      e.preventDefault(); bandEl.classList.remove('drag-over');
      const field = e.dataTransfer.getData('text/pdf-field');
      const tool = e.dataTransfer.getData('text/pdf-tool');
      const moveId = e.dataTransfer.getData('text/pdf-control');
      if (field) addPdfControl('field', bandEl.dataset.band, `{{${field}}}`);
      else if (tool) addPdfControl(tool, bandEl.dataset.band);
      else if (moveId) moveControl(moveId, bandEl.dataset.band, null);
    });
  });
  document.querySelectorAll('[data-control]').forEach(el => {
    el.addEventListener('click', e => {
      if (e.target.closest('[data-del-control]')) return;
      selectedControlId = el.dataset.control;
      renderBands(); renderPdfProps();
    });
    el.addEventListener('dragstart', e => e.dataTransfer.setData('text/pdf-control', el.dataset.control));
    el.addEventListener('dragover', e => e.preventDefault());
    el.addEventListener('drop', e => {
      e.preventDefault(); e.stopPropagation();
      const moveId = e.dataTransfer.getData('text/pdf-control');
      if (moveId && moveId !== el.dataset.control) {
        const target = findControl(el.dataset.control);
        if (target) moveControl(moveId, target.band.type, el.dataset.control);
      }
    });
    el.addEventListener('keydown', e => {
      if (e.key === 'Delete') deleteControl(el.dataset.control);
      if (e.key === 'Enter') { selectedControlId = el.dataset.control; renderBands(); renderPdfProps(); }
    });
  });
  document.querySelectorAll('[data-del-control]').forEach(b =>
    b.addEventListener('click', e => { e.stopPropagation(); deleteControl(b.dataset.delControl); }));
}
function moveControl(id, bandType, beforeId) {
  const found = findControl(id);
  if (!found) return;
  found.band.controls = found.band.controls.filter(c => c.id !== id);
  const targetBand = pdfTemplate.bands.find(b => b.type === bandType);
  const idx = beforeId ? targetBand.controls.findIndex(c => c.id === beforeId) : -1;
  if (idx >= 0) targetBand.controls.splice(idx, 0, found.control);
  else targetBand.controls.push(found.control);
  selectedControlId = id;
  renderBands(); renderPdfProps(); schedulePdfPreview();
}
function deleteControl(id) {
  for (const band of pdfTemplate.bands)
    band.controls = band.controls.filter(c => c.id !== id);
  if (selectedControlId === id) selectedControlId = null;
  renderBands(); renderPdfProps(); schedulePdfPreview();
  toast('Đã xoá khối khỏi mẫu.');
}

function renderPdfProps() {
  const found = findControl(selectedControlId);
  if (!found) {
    $('pdfProps').innerHTML = '<p class="muted">Bấm vào một khối trong mẫu để sửa tại đây. ' +
      'Kéo trường dữ liệu từ cột trái vào vùng bất kỳ.</p>';
    return;
  }
  const c = found.control;
  c.style ||= {align:'left', fontSize:11, bold:false};
  $('pdfProps').innerHTML = `
    <p><strong>${esc(c.type)}</strong> <span class="muted">trong vùng ${esc(BAND_LABELS[found.band.type] || found.band.type)}</span></p>
    ${fieldHtml('Nội dung / biểu thức',
      `<textarea id="propText" rows="3">${esc(c.text || '')}</textarea>`,
      'Chèn biến bằng các chip bên dưới, ví dụ {{customer.name}} hoặc {{order.total}}.')}
    <div class="var-chips">${FIELD_GROUPS.flatMap(([, f]) => f).map(([name, label]) =>
      `<button class="var-chip" data-var="${name}" title="Chèn {{${name}}}">${esc(label)}</button>`).join('')}</div>
    ${fieldHtml('Chỉ hiện khi', selectInput('__condition', c.condition || 'always',
      [['always','Luôn hiện'],['vip','Khách VIP'],['requiresReview','Đơn cần duyệt'],
       ['couponApplied','Có coupon'],['approved','Đơn được duyệt'],['review','Đang duyệt tay'],['rejected','Đơn bị từ chối']]))}
    <div style="display:grid;grid-template-columns:1fr 1fr;gap:10px">
      <div>${fieldHtml('Cỡ chữ', `<input id="propFont" type="number" min="8" max="32" value="${c.style.fontSize || 11}"/>`)}</div>
      <div>${fieldHtml('Rộng (%)', `<input id="propWidth" type="number" min="10" max="100" value="${c.widthPercent || 100}"/>`)}</div>
      <div>${fieldHtml('Màu chữ', `<input id="propColor" type="color" value="${c.style.color || '#222222'}"/>`)}</div>
      <div>${fieldHtml('Màu nền', `<input id="propBg" type="color" value="${c.style.background || '#ffffff'}"/>`)}</div>
    </div>
    ${fieldHtml('Căn lề', selectInput('__align', c.style.align || 'left',
      [['left','Trái'],['center','Giữa'],['right','Phải']]))}
    <label class="inline"><input id="propBold" type="checkbox" ${c.style.bold ? 'checked' : ''}/> Chữ đậm</label>
    <div class="toolbar-group" style="margin-top:12px">
      <button class="btn secondary" id="propDelete">🗑 Xoá khối</button>
    </div>`;
  const update = debounce(() => { renderBands(); schedulePdfPreview(); }, 80);
  $('propText').addEventListener('input', e => { c.text = e.target.value; c.expression = e.target.value; update(); });
  $('pdfProps').querySelectorAll('[data-var]').forEach(chip =>
    chip.addEventListener('click', () => {
      c.text = (c.text || '') + `{{${chip.dataset.var}}}`;
      renderPdfProps(); update();
    }));
  $('pdfProps').querySelector('[data-config="__condition"]').addEventListener('change', e => {
    c.condition = e.target.value; update();
  });
  $('pdfProps').querySelector('[data-config="__align"]').addEventListener('change', e => {
    c.style.align = e.target.value; update();
  });
  $('propFont').addEventListener('input', e => { c.style.fontSize = Number(e.target.value); update(); });
  $('propWidth').addEventListener('input', e => { c.widthPercent = Number(e.target.value); update(); });
  $('propColor').addEventListener('input', e => { c.style.color = e.target.value; update(); });
  $('propBg').addEventListener('input', e => { c.style.background = e.target.value; update(); });
  $('propBold').addEventListener('change', e => { c.style.bold = e.target.checked; update(); });
  $('propDelete').addEventListener('click', () => deleteControl(c.id));
}

function pdfSampleRequest() {
  const mode = $('pdfSampleTier').value;
  return {
    tenantId:'default',
    customer:{id:'studio-customer', name: cart.customerName,
      tier: mode === 'vip' ? 'vip' : 'standard', loyaltyYears: mode === 'vip' ? 6 : 0,
      isFirstOrder:false, ordersLastHour: mode === 'review' ? 12 : 0,
      failedPayments24h: mode === 'review' ? 4 : 0, couponUses24h: mode === 'review' ? 9 : 0},
    items:[{sku:'SKU1', name:'Laptop Pro 14', category:'electronics', unitPrice:600, quantity:1, stock:5},
           {sku:'SKU7', name:'Chuột không dây', category:'electronics', unitPrice:25, quantity:2, stock:100}],
    couponCode: mode === 'vip' ? 'WELCOME10' : null,
    region:'VN-HCM', country:'VN', isCampaignPeriod:false, paymentMethod:'card'
  };
}
function syncPdfPageSettings() {
  pdfTemplate.name = $('pdfName').value;
  pdfTemplate.page = {size: $('pdfPageSize').value, orientation: $('pdfOrientation').value,
    marginMm: Number($('pdfMargin').value) || 15};
}
let pdfPreviewAbort = null;
async function renderPdfPreview() {
  if (!pdfTemplate) return;
  syncPdfPageSettings();
  $('pdfPreviewStatus').textContent = 'Đang tạo PDF thật…';
  pdfPreviewAbort?.abort();
  pdfPreviewAbort = new AbortController();
  try {
    const res = await fetch('/api/studio/pdf-templates/preview', {method:'POST',
      signal: pdfPreviewAbort.signal,
      headers: apiHeaders(), body: JSON.stringify({template: pdfTemplate, request: pdfSampleRequest()})});
    if (!res.ok) throw new Error('Máy chủ trả lỗi ' + res.status);
    const blob = await res.blob();
    if (pdfBlobUrl) URL.revokeObjectURL(pdfBlobUrl);
    pdfBlobUrl = URL.createObjectURL(blob);
    $('pdfPreview').src = pdfBlobUrl;
    $('pdfPreviewStatus').textContent =
      `PDF thật từ Muonroi PDF Engine · ${res.headers.get('X-Pdf-Page-Count') || '?'} trang · ${Math.round(blob.size / 1024)} KB`;
  } catch (e) {
    if (e.name === 'AbortError') return;
    $('pdfPreviewStatus').textContent = 'Không tạo được PDF: ' + e.message;
  }
}
const schedulePdfPreview = debounce(renderPdfPreview, 700);

async function loadSavedPdfTemplates() {
  try {
    const list = await api('/api/studio/pdf-templates?tenantId=default');
    $('pdfSaved').innerHTML = '<option value="">— chọn để mở —</option>' +
      list.map(t => `<option value="${t.id}">${esc(t.name)} · v${t.version} · ${t.status === 'published' ? 'đã xuất bản' : 'nháp'}</option>`).join('');
  } catch { /* optional */ }
}
async function savePdfTemplate(status) {
  syncPdfPageSettings();
  try {
    const saved = await api('/api/studio/pdf-templates', {method:'POST', body: JSON.stringify({
      tenantId:'default', name: $('pdfName').value.trim() || pdfTemplate.name, status, template: pdfTemplate})});
    toast(status === 'published'
      ? `Đã xuất bản mẫu “${saved.name}” (phiên bản ${saved.version}).`
      : `Đã lưu nháp mẫu “${saved.name}” (phiên bản ${saved.version}).`);
    loadSavedPdfTemplates();
  } catch (e) { toast('Không lưu được mẫu: ' + e.message); }
}

/* ───────────────────────── Navigation / demo / init ───────────────────────── */
function switchTab(name) {
  document.querySelectorAll('.tab').forEach(t => t.classList.toggle('active', t.dataset.tab === name));
  document.querySelectorAll('.tab-panel').forEach(p =>
    p.classList.toggle('active', p.id === 'tab-' + name));
  if (name === 'outbox') loadOutbox();
  if (name === 'data') loadData();
  if (name === 'pdf') renderPdfPreview();
}
async function startChoice(choice) {
  if (choice === 'pdf') { switchTab('pdf'); renderPdfPreview(); return; }
  switchTab('workflow');
  await loadTemplate(choice);
  document.querySelector('.studio-grid')?.scrollIntoView({behavior:'smooth', block:'start'});
}
async function runDemo(demo) {
  if (demo === 'negative-price') {
    switchTab('workflow');
    await loadTemplate('crud', 'Chặn sản phẩm giá âm');
    toast('Đang chạy thử với sản phẩm giá −5…');
    setTimeout(() => $('genericRun')?.click(), 350);
  } else if (demo === 'vip-campaign') {
    switchTab('workflow');
    await loadTemplate('campaign', 'Campaign khách VIP');
    setTimeout(() => $('campaignSimBtn')?.click(), 350);
  } else if (demo === 'invoice') {
    switchTab('pdf');
    toast('Đây là hoá đơn mẫu — kéo thả khối để sửa, PDF xem trước ở cột phải.');
    renderPdfPreview();
  } else if (demo === 'vip-discount') {
    switchTab('workflow');
    await loadTemplate('pricing', 'Giảm thêm 10% cho đơn VIP');
    const node = graph.nodes.find(n => n.type === 'customDiscount');
    if (node) { node.config = {mode:'percent', value:10, minSubtotal:0, requiredTier:''}; selectedNodeId = node.id; }
    Object.assign(cart, {tier:'vip', unitPrice:600, quantity:1, stock:5, coupon:'WELCOME10'});
    renderSimPanel(); refreshWorkflow();
    setTimeout(() => runPricingSim(true), 500);
  }
  document.querySelector('main')?.scrollIntoView({behavior:'smooth'});
}

async function init() {
  // Guide: show on first visit, dismissible, reopenable via ? button.
  const dismissed = localStorage.getItem('muonroi-studio-guide-dismissed');
  $('guidePanel').hidden = !!dismissed;
  $('guideClose').addEventListener('click', () => {
    $('guidePanel').hidden = true;
    localStorage.setItem('muonroi-studio-guide-dismissed', '1');
  });
  $('helpBtn').addEventListener('click', () => {
    $('guidePanel').hidden = false;
    $('guidePanel').scrollIntoView({behavior:'smooth'});
  });

  document.querySelectorAll('[data-start]').forEach(b =>
    b.addEventListener('click', () => startChoice(b.dataset.start)));
  document.querySelectorAll('[data-demo]').forEach(b =>
    b.addEventListener('click', () => runDemo(b.dataset.demo)));
  document.querySelectorAll('.tab').forEach(t =>
    t.addEventListener('click', () => switchTab(t.dataset.tab)));
  document.querySelectorAll('[data-template]').forEach(b =>
    b.addEventListener('click', () => loadTemplate(b.dataset.template)));

  $('viewCanvas').addEventListener('click', () => {
    $('canvasWrap').hidden = false; $('wizard').hidden = true;
    $('viewCanvas').classList.add('active'); $('viewWizard').classList.remove('active');
  });
  $('viewWizard').addEventListener('click', () => {
    $('canvasWrap').hidden = true; $('wizard').hidden = false;
    $('viewWizard').classList.add('active'); $('viewCanvas').classList.remove('active');
    renderWizard();
  });
  $('zoomIn').addEventListener('click', () => { zoom = Math.min(1.6, zoom + 0.1); renderCanvas(); });
  $('zoomOut').addEventListener('click', () => { zoom = Math.max(0.35, zoom - 0.1); renderCanvas(); });
  $('wfUndo').addEventListener('click', () => {
    const prev = undoStack.pop();
    if (!prev) { toast('Chưa có thay đổi nào để hoàn tác.'); return; }
    graph = JSON.parse(prev);
    refreshWorkflow(); toast('Đã hoàn tác.');
  });
  $('wfReset').addEventListener('click', () => loadTemplate(templateType));
  $('wfSaveDraft').addEventListener('click', () => saveWorkflow('draft'));
  $('wfPublish').addEventListener('click', () => saveWorkflow('published'));
  $('wfSaved').addEventListener('change', async e => {
    if (!e.target.value) return;
    const saved = await api('/api/studio/workflows/' + e.target.value);
    graph = saved.graph;
    templateType = graph.metadata?.templateType || 'blank';
    $('wfName').value = saved.name;
    renderSimPanel(); refreshWorkflow();
    toast(`Đã mở quy trình “${saved.name}” phiên bản ${saved.version}.`);
  });
  $('wfJsonApply').addEventListener('click', () => {
    try {
      snapshot();
      graph = JSON.parse($('wfJson').value);
      templateType = graph.metadata?.templateType || templateType;
      renderSimPanel(); refreshWorkflow();
      toast('Đã áp dụng JSON.');
    } catch (e) { toast('JSON không hợp lệ: ' + e.message); }
  });

  // Canvas pan + palette drop
  const wrap = $('canvasWrap');
  let panning = null;
  wrap.addEventListener('pointerdown', e => {
    if (e.target === wrap || e.target.id === 'canvas' || e.target.id === 'nodes' || e.target.id === 'edges')
      panning = {x: e.clientX - panX, y: e.clientY - panY};
  });
  let panRaf = 0, panEvent = null;
  document.addEventListener('pointermove', e => {
    if (!panning) return;
    panEvent = e;
    if (!panRaf) panRaf = requestAnimationFrame(() => {
      panRaf = 0;
      if (!panning || !panEvent) return;
      panX = panEvent.clientX - panning.x; panY = panEvent.clientY - panning.y;
      $('canvas').style.transform = `translate3d(${panX}px,${panY}px,0) scale(${zoom})`;
    });
  }, {passive: true});
  document.addEventListener('pointerup', () => { panning = null; });
  document.addEventListener('keydown', e => {
    if (e.key === 'Escape' && connectFrom) { connectFrom = null; renderCanvas(); toast('Đã huỷ nối.'); }
  });
  wrap.addEventListener('dragover', e => e.preventDefault());
  wrap.addEventListener('drop', e => {
    e.preventDefault();
    const type = e.dataTransfer.getData('text/node-type');
    if (!type) return;
    const rect = $('canvas').getBoundingClientRect();
    addNode(type, (e.clientX - rect.left) / zoom - 90, (e.clientY - rect.top) / zoom - 40);
  });

  // Data tab
  $('dataSave').addEventListener('click', saveDataRecord);
  $('dataClear').addEventListener('click', () => {
    editingRecordId = null; $('dataFormTitle').textContent = 'Thêm mới'; renderDataForm({});
  });
  $('dataDemoNegative').addEventListener('click', async () => {
    currentEntity = 'products'; await loadSchemas(); await loadData();
    renderDataForm({name:'Sản phẩm lỗi giá', sku:'BAD-PRICE', price:-5, stock:1, category:'general'});
    toast('Đã điền sản phẩm giá âm — bấm Lưu để xem quy tắc chặn (cần xuất bản quy tắc trước).');
  });

  // PDF tab
  $('pdfPreviewBtn').addEventListener('click', renderPdfPreview);
  $('pdfSaveDraft').addEventListener('click', () => savePdfTemplate('draft'));
  $('pdfPublish').addEventListener('click', () => savePdfTemplate('published'));
  $('pdfDownload').addEventListener('click', async () => {
    await renderPdfPreview();
    if (!pdfBlobUrl) return;
    const a = document.createElement('a');
    a.href = pdfBlobUrl; a.download = (pdfTemplate.documentType || 'invoice') + '.pdf'; a.click();
    toast('Đã tải PDF.');
  });
  ['pdfPageSize','pdfOrientation','pdfMargin','pdfSampleTier'].forEach(id =>
    $(id).addEventListener('change', schedulePdfPreview));
  $('pdfName').addEventListener('input', () => { if (pdfTemplate) pdfTemplate.name = $('pdfName').value; });
  $('pdfSaved').addEventListener('change', async e => {
    if (!e.target.value) return;
    const saved = await api('/api/studio/pdf-templates/' + e.target.value);
    pdfTemplate = saved.template;
    if (!pdfTemplate.bands?.length) {
      // normalize flat blocks client-side into reportFooter band
      pdfTemplate.bands = Object.keys(BAND_LABELS).map(t => ({id:t, type:t, label:BAND_LABELS[t], controls:[]}));
      pdfTemplate.bands.find(b => b.type === 'reportFooter').controls = pdfTemplate.blocks || [];
    }
    $('pdfName').value = saved.name;
    selectedControlId = null;
    renderBands(); renderPdfProps(); renderPdfPreview();
    toast(`Đã mở mẫu “${saved.name}” phiên bản ${saved.version}.`);
  });
  $('pdfJsonApply').addEventListener('click', () => {
    try {
      pdfTemplate = JSON.parse($('pdfJson').value);
      renderBands(); renderPdfProps(); schedulePdfPreview();
      toast('Đã áp dụng JSON mẫu PDF.');
    } catch (e) { toast('JSON không hợp lệ: ' + e.message); }
  });
  $('outboxRefresh').addEventListener('click', loadOutbox);

  // License badge (sanitized status only)
  try {
    const lic = await api('/api/license/status');
    $('licenseBadge').textContent = lic.tier === 'Free'
      ? 'License: Free (OSS)'
      : `License: ${lic.tier}${lic.valid ? ' ✓' : ' (không hợp lệ)'}`;
    $('licenseBadge').title = lic.expiresAt
      ? `Hết hạn: ${new Date(lic.expiresAt).toLocaleDateString('vi-VN')}` : 'Chưa cấu hình license';
  } catch { $('licenseBadge').textContent = 'License: Free (OSS)'; }

  const templateList = await api('/api/studio/workflow-templates');
  templates = Object.fromEntries(templateList.map(t => [t.key, t]));
  await loadSchemas();
  const pdfDefault = await api('/api/studio/pdf-templates/default');
  pdfTemplate = pdfDefault.template;
  renderFieldList(); renderBands(); renderPdfProps();
  await loadTemplate('pricing');
  loadSavedWorkflows(); loadSavedPdfTemplates(); loadData(); loadOutbox();
}
document.addEventListener('DOMContentLoaded', () => init().catch(e => toast('Lỗi khởi tạo: ' + e.message)));
