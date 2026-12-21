'use strict';
/* Muonroi Studio — vanilla JS, self-contained (no CDN), works offline-ish on Render Free. */
const $ = id => document.getElementById(id);
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
const money = v => Number(v || 0).toLocaleString('en-US', {minimumFractionDigits:2, maximumFractionDigits:2});
const debounce = (fn, ms) => { let t; return (...a) => { clearTimeout(t); t = setTimeout(() => fn(...a), ms); }; };
let toastTimer;
function toast(msg, ms = 3600) {
  const el = $('toast'); el.textContent = msg; el.classList.add('show');
  clearTimeout(toastTimer); toastTimer = setTimeout(() => el.classList.remove('show'), ms);
}
// ApiKey field: applies immediately, kept only for this browser session.
(function initApiKeyField() {
  const input = document.getElementById('apiKey');
  if (!input) return;
  const status = document.getElementById('apiKeyStatus');
  const saved = sessionStorage.getItem('muonroi-api-key');
  if (saved) { input.value = saved; if (status) status.textContent = 'Đã áp dụng khoá cho phiên này.'; }
  input.addEventListener('input', () => {
    const v = input.value.trim();
    if (v) sessionStorage.setItem('muonroi-api-key', v); else sessionStorage.removeItem('muonroi-api-key');
    if (status) status.textContent = v ? 'Đã áp dụng khoá cho phiên này — không cần lưu.' : '';
  });
  // Proactive check: /api/studio/logs is ApiKey-protected when the server
  // has ApiKey configured, so it doubles as a lightweight key probe.
  input.addEventListener('blur', async () => {
    const v = input.value.trim();
    if (!v || !status) return;
    status.textContent = 'Đang kiểm tra khoá…';
    try {
      const res = await fetch('/api/studio/logs?take=1', {headers: {'X-Api-Key': v}});
      status.textContent = res.ok
        ? 'Khoá hợp lệ (hoặc máy chủ chưa bật bảo vệ ApiKey).'
        : 'Khoá chưa đúng: dán giá trị ApiKey trong Render → Environment (không phải AgentApiKey).';
    } catch { status.textContent = 'Chưa kiểm tra được khoá (mạng/máy chủ). Khoá vẫn áp dụng cho phiên này.'; }
  });
})();
// 401 guidance: open + highlight the ApiKey field instead of a bare English error.
function handleApiKeyError(e, action) {
  if (e?.status !== 401) { toast(action + ': ' + e.message); return; }
  toast(action + ': khoá ApiKey chưa đúng. Mở mục “Nâng cao: khoá API” ở cột trái, ' +
    'dán giá trị ApiKey trong Render → Environment (không phải AgentApiKey), rồi thử lại.', 8000);
  const details = $('apiKeyDetails'), input = $('apiKey'), status = $('apiKeyStatus');
  if (details) { details.open = true; details.classList.add('api-key-highlight');
    setTimeout(() => details.classList.remove('api-key-highlight'), 4000);
    details.scrollIntoView({behavior:'smooth', block:'center'}); }
  if (status) status.textContent = 'Khoá chưa đúng: dán giá trị ApiKey trong Render → Environment (không phải AgentApiKey).';
  input?.focus(); input?.select();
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
  trigger:      {icon:'play', label:'Bắt đầu / Kích hoạt', group:'Bắt đầu', desc:'Khi dữ liệu thay đổi hoặc chạy tay', generic:true},
  'webhook-trigger': {icon:'link', label:'Nhận webhook', group:'Bắt đầu', desc:'Hệ thống khác gửi dữ liệu tới địa chỉ riêng', generic:true},
  'schedule-trigger': {icon:'clock', label:'Chạy theo lịch', group:'Bắt đầu', desc:'Tự chạy mỗi ngày / mỗi tuần / mỗi X phút', generic:true},
  'http-request': {icon:'globe', label:'Gọi API bên ngoài', group:'Tích hợp', desc:'Gọi Slack, CRM, hệ thống khác qua HTTP', generic:true},
  cart:         {icon:'cart', label:'Giỏ hàng', group:'Tính giá', desc:'Điểm bắt đầu của đơn hàng', pricing:true, locked:true},
  stock:        {icon:'package', label:'Kiểm tra tồn kho', group:'Tính giá', desc:'Hết hàng thì từ chối đơn', pricing:true, locked:true},
  tier:         {icon:'star', label:'Hạng khách', group:'Tính giá', desc:'VIP/Gold/Silver được giảm theo hạng', pricing:true},
  generatedDiscount:{icon:'sparkles', label:'Giảm thân thiết/mùa vụ', group:'Tính giá', desc:'Rule tự sinh trong engine', pricing:true, locked:true},
  decisionTable:{icon:'chart', label:'Bảng quyết định', group:'Kiểm tra & rẽ nhánh', desc:'Bảng giảm giá/vận chuyển/thuế', pricing:true, generic:true},
  coupon:       {icon:'ticket', label:'Coupon / Khuyến mãi', group:'Tính giá', desc:'Áp mã giảm giá cho đơn', pricing:true},
  customDiscount:{icon:'percent', label:'Giảm giá tùy chỉnh', group:'Tính giá', desc:'Giảm thêm % hoặc số tiền cố định', pricing:true},
  shipping:     {icon:'truck', label:'Vận chuyển', group:'Tính giá', desc:'Miễn phí từ ngưỡng hoặc phí cố định', pricing:true},
  tax:          {icon:'receipt', label:'Thuế', group:'Tính giá', desc:'Thuế suất theo quốc gia hoặc tùy chỉnh', pricing:true},
  risk:         {icon:'shield', label:'Rủi ro', group:'Tính giá', desc:'Điểm rủi ro cao thì cần duyệt tay', pricing:true},
  final:        {icon:'flag', label:'Tổng kết', group:'Tính giá', desc:'Chốt tổng tiền và quyết định', pricing:true, locked:true},
  pdfOutput:    {icon:'file', label:'Xuất PDF', group:'Đầu ra', desc:'Hoá đơn / báo giá / báo cáo', pricing:true},
  condition:    {icon:'branch', label:'Điều kiện Đúng/Sai', group:'Kiểm tra & rẽ nhánh', desc:'Rẽ nhánh theo dữ liệu', generic:true},
  validation:   {icon:'ban', label:'Kiểm tra & chặn', group:'Kiểm tra & rẽ nhánh', desc:'Sai điều kiện thì chặn lưu', generic:true},
  setField:     {icon:'pencil', label:'Đặt / biến đổi trường', group:'Xử lý dữ liệu', desc:'Ví dụ: price * 1.05', generic:true},
  segment:      {icon:'users', label:'Chọn nhóm khách', group:'Kiểm tra & rẽ nhánh', desc:'Ví dụ: khách VIP, chi tiêu cao', generic:true},
  discount:     {icon:'percent', label:'Mức giảm campaign', group:'Xử lý dữ liệu', desc:'% giảm và giỏ hàng giả định', generic:true},
  createCoupon: {icon:'ticket', label:'Tạo coupon', group:'Hành động', desc:'Tạo mã giảm giá thật trong hệ thống', generic:true},
  approval:     {icon:'checkCircle', label:'Cần duyệt', group:'Hành động', desc:'Tạo yêu cầu duyệt trong hộp thư đi', generic:true},
  notification: {icon:'bell', label:'Gửi thông báo', group:'Hành động', desc:'Ghi vào hộp thư đi (demo không gửi thật)', generic:true},
  generatePdf:  {icon:'file', label:'Tạo PDF', group:'Hành động', desc:'Xếp hàng tạo PDF vào hộp thư đi', generic:true},
  end:          {icon:'flag', label:'Kết thúc', group:'Bắt đầu', desc:'Điểm kết thúc quy trình', generic:true}
};
const LOCKED_TYPES = new Set(['cart','stock','generatedDiscount','final']);
const OPERATORS = [['eq','bằng'],['ne','khác'],['gt','lớn hơn'],['gte','lớn hơn hoặc bằng'],
  ['lt','nhỏ hơn'],['lte','nhỏ hơn hoặc bằng'],['contains','chứa chữ'],['in','thuộc danh sách'],
  ['isEmpty','đang trống'],['notEmpty','không trống']];

let templates = {};
let graph = null;
let templateType = 'pricing';
let selectedNodeId = null, selectedEdgeIdx = -1;
// Pending connection: {mode:'out'|'in', nodeId, kind} — 'out' = dragging/clicked
// an output port looking for a target; 'in' = dragging/clicked an input port
// looking for a predecessor. kind: 'dependsOn' | 'true' | 'false'.
let connectState = null;
const TRIGGER_TYPES = new Set(['trigger', 'webhook-trigger', 'schedule-trigger', 'cart']);
const BRANCH_TYPES = new Set(['condition', 'segment']);
const NO_OUTPUT_TYPES = new Set(['end', 'pdfOutput']);
let zoom = 0.72, panX = 0, panY = 0;
const NODE_W = 190; // must match .node width in studio.css (border-box)
let undoStack = [];
let simResult = null, genericResult = null, campaignResult = null;
let schemas = [];
let currentDescription = '';
let lastSavedWorkflow = null;
let paletteFilter = '';
let sampleFacts = [
  {key:'name', value:'Khách mẫu'}, {key:'email', value:'khach@example.com'},
  {key:'total', value:'250'}, {key:'tier', value:'vip'}
];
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
    case 'webhook-trigger': return 'Khi hệ thống khác gửi dữ liệu tới địa chỉ webhook';
    case 'schedule-trigger': return `Tự chạy ${scheduleDescribe(c)} (giờ Việt Nam)`;
    case 'http-request': return `Gọi API ${c.method || 'GET'} ${c.url || '(chưa nhập địa chỉ)'}`;
    case 'end': return 'Kết thúc';
    default: return node.label;
  }
}

const WEEKDAYS_VI = ['Chủ nhật','thứ 2','thứ 3','thứ 4','thứ 5','thứ 6','thứ 7'];
function scheduleDescribe(c) {
  if (c.scheduleKind === 'everyMinutes') return `mỗi ${c.everyMinutes || 30} phút`;
  if (c.scheduleKind === 'hourly') return `mỗi giờ vào phút thứ ${String(c.time || '09:00').split(':')[1] || '00'}`;
  if (c.scheduleKind === 'weekly') return `hằng tuần ${WEEKDAYS_VI[Number(c.weekday ?? 1)]} lúc ${c.time || '09:00'}`;
  return `hằng ngày lúc ${c.time || '09:00'}`;
}
function cronFromChoices(c) {
  const [h, m] = String(c.time || '09:00').split(':').map(Number);
  if (c.scheduleKind === 'everyMinutes') return `*/${Math.min(59, Math.max(1, Number(c.everyMinutes) || 30))} * * * *`;
  if (c.scheduleKind === 'hourly') return `${m || 0} * * * *`;
  if (c.scheduleKind === 'weekly') return `${m || 0} ${h || 0} * * ${Number(c.weekday ?? 1)}`;
  return `${m || 0} ${h || 0} * * *`;
}
function nextRunPreview(c) {
  // Client-side preview for the common choices (server computes the real one on publish).
  const now = new Date();
  const [h, m] = String(c.time || '09:00').split(':').map(Number);
  const next = new Date(now);
  if (c.scheduleKind === 'everyMinutes') {
    const step = Math.min(59, Math.max(1, Number(c.everyMinutes) || 30));
    next.setSeconds(0, 0);
    next.setMinutes(Math.floor(now.getMinutes() / step) * step + step);
  } else if (c.scheduleKind === 'hourly') {
    next.setMinutes(m || 0, 0, 0);
    if (next <= now) next.setHours(next.getHours() + 1);
  } else {
    next.setHours(h || 0, m || 0, 0, 0);
    if (c.scheduleKind === 'weekly') {
      let add = (Number(c.weekday ?? 1) - now.getDay() + 7) % 7;
      if (add === 0 && next <= now) add = 7;
      next.setDate(next.getDate() + add);
    } else if (next <= now) next.setDate(next.getDate() + 1);
  }
  return next.toLocaleString('vi-VN');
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
  const start = graph.nodes.find(n =>
    ['cart','trigger','webhook-trigger','schedule-trigger'].includes(n.type));
  if (!start && templateType !== 'pricing')
    issues.push({level:'warning',
      message:'Quy trình chưa có bước bắt đầu. Hãy kéo một bước trong nhóm “Bắt đầu” (webhook, theo lịch, dữ liệu thay đổi) vào đầu quy trình.'});
  for (const n of graph.nodes) {
    const c = n.config || {};
    if (n.type === 'http-request' && !String(c.url || '').trim())
      issues.push({level:'error', nodeId:n.id,
        message:`Bước “${n.label}” chưa có địa chỉ URL. Bấm vào bước này và nhập URL của API cần gọi.`});
    if (BRANCH_TYPES.has(n.type)) {
      const kinds = new Set(graph.edges.filter(e => e.from === n.id).map(e => e.kind));
      const missing = [!kinds.has('true') && 'Đúng', !kinds.has('false') && 'Sai'].filter(Boolean);
      if (missing.length)
        issues.push({level:'warning', nodeId:n.id,
          message:`Bước “${n.label}” chưa nối nhánh ${missing.join(' và ')}. ` +
            `Kéo từ cổng ${missing.join('/')} ở cạnh phải của bước tới bước tiếp theo.`});
    }
  }
  if (start && graph.nodes.length > 1) {
    const seen = new Set([start.id]); const queue = [start.id];
    while (queue.length) for (const to of out.get(queue.shift()) || [])
      if (!seen.has(to)) { seen.add(to); queue.push(to); }
    for (const n of graph.nodes) if (!seen.has(n.id))
      issues.push({level:'warning', nodeId:n.id,
        message:`Bước “${n.label}” chưa được nối vào quy trình nên chưa có tác dụng. Bấm nút ● của bước trước rồi bấm vào bước này để nối.`});
  }
  $('wfValidation').innerHTML = issues.map(i =>
    `<div class="issue ${i.level}" ${i.nodeId ? `data-issue-node="${esc(i.nodeId)}" title="Bấm để tới bước này"` : ''}>${icon(i.level === 'error' ? 'ban' : 'alert', 16)} ${esc(i.message)}</div>`).join('');
  document.querySelectorAll('[data-issue-node]').forEach(el =>
    el.addEventListener('click', () => selectNode(el.dataset.issueNode)));
  const empty = $('canvasEmpty');
  if (empty) empty.hidden = !(graph.edges.length === 0 && (graph.nodes.length === 0 ||
    (graph.nodes.length === 1 && ['trigger','webhook-trigger','schedule-trigger'].includes(graph.nodes[0].type))));
  return issues;
}

/* ───────────────────────── Palette ───────────────────────── */
const GROUP_ORDER = ['Bắt đầu','Kiểm tra & rẽ nhánh','Xử lý dữ liệu','Hành động','Tích hợp','Tính giá','Đầu ra'];
function renderPalette() {
  const pricing = templateType === 'pricing';
  const groups = {};
  const filter = paletteFilter.trim().toLowerCase();
  for (const [type, def] of Object.entries(NODE_DEFS)) {
    if (pricing ? !def.pricing && type !== 'pdfOutput' : !def.generic) continue;
    if (filter && !`${def.label} ${def.desc} ${type}`.toLowerCase().includes(filter)) continue;
    (groups[def.group] ||= []).push([type, def]);
  }
  const orderedGroups = Object.entries(groups)
    .sort((a, b) => GROUP_ORDER.indexOf(a[0]) - GROUP_ORDER.indexOf(b[0]));
  if (!orderedGroups.length) {
    $('palette').innerHTML = '<p class="muted">Không tìm thấy bước nào khớp. Thử từ khác, ví dụ “webhook”, “coupon”, “thông báo”.</p>';
    return;
  }
  $('palette').innerHTML = orderedGroups.map(([group, items]) =>
    `<div class="palette-group">${esc(group)}</div>` + items.map(([type, def]) =>
      `<button class="palette-item" draggable="true" data-add-node="${type}"
        title="${esc(def.desc)}. Kéo vào canvas hoặc bấm để thêm.">
        <span aria-hidden="true">${icon(def.icon, 19)}</span>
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
    generatePdf:{documentType:'invoice'}, pdfOutput:{documentType:'invoice'},
    'webhook-trigger':{secret:''},
    'schedule-trigger':{scheduleKind:'daily', time:'09:00', everyMinutes:30, weekday:1,
      cron:'0 9 * * *', timezone:'Asia/Bangkok'},
    'http-request':{method:'GET', url:'https://example.com/', headers:'', body:'',
      timeoutSeconds:15, retry:1, continueOnError:true}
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
    return `<div class="node ${n.id === selectedNodeId ? 'selected' : ''} ${n.id === connectState?.nodeId ? 'connecting' : ''}
      ${errorIds.has(n.id) ? 'error-node' : ''}" data-node="${n.id}" tabindex="0" role="button"
      aria-label="Bước ${esc(n.label)}" style="left:${n.x}px;top:${n.y}px">
      <div class="node-head">
        <div><div class="node-title">${icon(def.icon)} ${esc(n.label)}</div>
        <div class="node-type">${esc(n.type)}${n.metadata?.ruleCode ? ' · ' + esc(n.metadata.ruleCode) : ''}</div></div>
        ${LOCKED_TYPES.has(n.type) ? `<span class="lock" title="Rule hệ thống, không sửa trực tiếp">${icon('lock', 12)} hệ thống</span>`
          : `<button class="del" data-del-node="${n.id}" aria-label="Xoá bước ${esc(n.label)}">${icon('x', 15)}</button>`}
      </div>
      <div class="node-summary">${esc(sentenceFor(n))}</div>
      ${eff ? `<div class="node-effect">${esc(eff.effectText)}</div>` : ''}
      ${TRIGGER_TYPES.has(n.type) ? '' :
        `<button class="port-in" data-port-in="${n.id}" aria-label="Đầu vào của bước ${esc(n.label)}"
          title="Đầu vào — thả dây vào đây, hoặc kéo ngược từ đây tới bước trước"></button>`}
      ${NO_OUTPUT_TYPES.has(n.type) ? '' : BRANCH_TYPES.has(n.type) ?
        `<button class="port port-true" data-port="${n.id}" data-kind="true"
           aria-label="Nhánh Đúng của bước ${esc(n.label)}"
           title="Nhánh Đúng — kéo tới bước chạy khi điều kiện đúng"><span class="port-label">Đúng</span></button>
         <button class="port port-false" data-port="${n.id}" data-kind="false"
           aria-label="Nhánh Sai của bước ${esc(n.label)}"
           title="Nhánh Sai — kéo tới bước chạy khi điều kiện sai"><span class="port-label">Sai</span></button>` :
        `<button class="port" data-port="${n.id}" data-kind="dependsOn"
           aria-label="Đầu ra của bước ${esc(n.label)}"
           title="Đầu ra — kéo tới bước tiếp theo (hoặc bấm rồi bấm bước đích)"></button>`}
    </div>`;
  }).join('');
  renderEdges();
  $('canvas').style.transform = `translate(${panX}px,${panY}px) scale(${zoom})`;
  $('zoomLabel').textContent = Math.round(zoom * 100) + '%';

  wrap.querySelectorAll('.node').forEach(el => {
    el.addEventListener('pointerdown', e => {
      if (e.target.closest('.port,.port-in,.del')) return;
      const id = el.dataset.node;
      if (connectState && connectState.nodeId !== id) {
        if (connectState.mode === 'out')
          finishConnect(connectState.nodeId, id, connectState.kind);
        else if (BRANCH_TYPES.has(nodeById(id)?.type))
          toast('Bước này có hai cổng Đúng/Sai — hãy bấm đúng cổng ở cạnh phải của nó.');
        else
          finishConnect(id, connectState.nodeId, 'dependsOn');
        return;
      }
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
      if (connectState?.mode === 'in' && connectState.nodeId !== b.dataset.port) {
        finishConnect(b.dataset.port, connectState.nodeId, b.dataset.kind);
        return;
      }
      startConnectDrag(e, {mode: 'out', nodeId: b.dataset.port, kind: b.dataset.kind});
    }));
  wrap.querySelectorAll('[data-port-in]').forEach(b =>
    b.addEventListener('pointerdown', e => {
      e.stopPropagation(); e.preventDefault();
      if (connectState?.mode === 'out' && connectState.nodeId !== b.dataset.portIn) {
        finishConnect(connectState.nodeId, b.dataset.portIn, connectState.kind);
        return;
      }
      startConnectDrag(e, {mode: 'in', nodeId: b.dataset.portIn, kind: 'dependsOn'});
    }));
}

// Fit all nodes into the visible canvas (load/template/deep-link + button).
function fitToView() {
  if (!graph?.nodes?.length) { zoom = 0.72; panX = 0; panY = 0; renderCanvas(); return; }
  requestAnimationFrame(() => {
    const wrap = $('canvasWrap');
    const w = wrap?.clientWidth || 0, h = wrap?.clientHeight || 0;
    if (!w || !h) return; // canvas hidden (wizard view); user can press Vừa khung
    const pad = 36;
    const minX = Math.min(...graph.nodes.map(n => n.x)) - 16; // input port
    const minY = Math.min(...graph.nodes.map(n => n.y));
    const maxX = Math.max(...graph.nodes.map(n => n.x + NODE_W)) + 30; // output port + label
    const maxY = Math.max(...graph.nodes.map(n => n.y + nodeHeight(n)));
    const bw = Math.max(1, maxX - minX), bh = Math.max(1, maxY - minY);
    zoom = Math.min(1, Math.max(0.4, Math.min((w - pad * 2) / bw, (h - pad * 2) / bh)));
    panX = (w - bw * zoom) / 2 - minX * zoom;
    panY = Math.max(pad - minY * zoom, (h - bh * zoom) / 2 - minY * zoom);
    $('canvas').style.transform = `translate(${panX}px,${panY}px) scale(${zoom})`;
    $('zoomLabel').textContent = Math.round(zoom * 100) + '%';
  });
}
function nodeHeight(n) {
  return document.querySelector(`.node[data-node="${n.id}"]`)?.offsetHeight || 90;
}
function outAnchor(n, kind) {
  const h = nodeHeight(n);
  const frac = kind === 'true' ? 0.32 : kind === 'false' ? 0.68 : 0.5;
  return [n.x + NODE_W, n.y + h * frac];
}
function inAnchor(n) { return [n.x, n.y + nodeHeight(n) / 2]; }
function renderEdges() {
  const svg = $('edges');
  svg.innerHTML = graph.edges.map((e, i) => {
    const a = nodeById(e.from), b = nodeById(e.to);
    if (!a || !b) return '';
    const [x1, y1] = outAnchor(a, e.kind), [x2, y2] = inAnchor(b);
    const mid = Math.max(50, Math.abs(x2 - x1) / 2);
    const color = e.kind === 'true' ? '#137333' : e.kind === 'false' ? '#b3261e' : '#7d9999';
    const label = e.kind === 'true' ? 'Đúng' : e.kind === 'false' ? 'Sai' : '';
    return `<path d="M ${x1} ${y1} C ${x1 + mid} ${y1}, ${x2 - mid} ${y2}, ${x2} ${y2}"
      fill="none" stroke="${i === selectedEdgeIdx ? '#0c6b6b' : color}" stroke-width="${i === selectedEdgeIdx ? 4 : 2.5}"
      data-edge="${i}"><title>Đường nối ${esc(a.label)} → ${esc(b.label)}${label ? ' (' + label + ')' : ''}</title></path>
      ${label ? `<text class="edge-label edge-label-${e.kind}" data-edge-label="${i}" x="${(x1 + x2) / 2}" y="${(y1 + y2) / 2 - 6}" text-anchor="middle">${label}</text>` : ''}`;
  }).join('');
  svg.querySelectorAll('[data-edge]').forEach(p =>
    p.addEventListener('click', () => selectEdge(Number(p.dataset.edge))));
}

function finishConnect(fromId, toId, kind = 'dependsOn') {
  const from = nodeById(fromId), to = nodeById(toId);
  connectState = null;
  if (!from || !to) { renderCanvas(); return; }
  if (fromId === toId) {
    renderCanvas();
    toast('Không nối được: một bước không thể tự nối vào chính nó.');
    return;
  }
  if (TRIGGER_TYPES.has(to.type)) {
    renderCanvas();
    toast(`Không nối được: “${to.label}” là bước bắt đầu nên không có đầu vào.`);
    return;
  }
  if (NO_OUTPUT_TYPES.has(from.type)) {
    renderCanvas();
    toast(`Không nối được: “${from.label}” là bước cuối nên không có đầu ra.`);
    return;
  }
  if (graph.edges.some(e => e.from === fromId && e.to === toId && e.kind === kind)) {
    renderCanvas();
    toast('Hai bước này đã nối rồi.');
    return;
  }
  snapshot();
  graph.edges.push({from: fromId, to: toId, kind});
  refreshWorkflow();
  toast(kind === 'true' ? 'Đã nối nhánh Đúng.'
    : kind === 'false' ? 'Đã nối nhánh Sai.' : 'Đã nối hai bước.');
}

function startConnectDrag(e, state) {
  const anchorNode = nodeById(state.nodeId);
  if (!anchorNode) return;
  connectState = state;
  document.querySelectorAll('.node').forEach(n => {
    n.classList.toggle('connecting', n.dataset.node === state.nodeId);
    n.classList.toggle('connect-target', n.dataset.node !== state.nodeId);
  });
  const svg = $('edges');
  const NS = 'http://www.w3.org/2000/svg';
  const temp = document.createElementNS(NS, 'path');
  temp.setAttribute('class', 'temp-edge' +
    (state.kind === 'true' ? ' temp-true' : state.kind === 'false' ? ' temp-false' : ''));
  svg.appendChild(temp);
  const startX = e.clientX, startY = e.clientY;
  let moved = false, raf = 0, last = e;
  const hoverAt = ev => {
    const el = document.elementFromPoint(ev.clientX, ev.clientY);
    return {
      nodeEl: el?.closest?.('.node') || null,
      portEl: el?.closest?.('[data-port],[data-port-in]') || null
    };
  };
  const draw = () => {
    raf = 0;
    const rect = $('canvas').getBoundingClientRect();
    const tx = (last.clientX - rect.left) / zoom, ty = (last.clientY - rect.top) / zoom;
    // Always draw in flow direction: source output -> target input.
    const [x1, y1] = state.mode === 'out' ? outAnchor(anchorNode, state.kind) : [tx, ty];
    const [x2, y2] = state.mode === 'out' ? [tx, ty] : inAnchor(anchorNode);
    const mid = Math.max(50, Math.abs(x2 - x1) / 2);
    temp.setAttribute('d', `M ${x1} ${y1} C ${x1 + mid} ${y1}, ${x2 - mid} ${y2}, ${x2} ${y2}`);
    document.querySelectorAll('.node.drop-hover,.node.drop-invalid')
      .forEach(n => n.classList.remove('drop-hover', 'drop-invalid'));
    document.querySelectorAll('.port-hover').forEach(p => p.classList.remove('port-hover'));
    const {nodeEl, portEl} = hoverAt(last);
    if (portEl && portEl.closest('.node')?.dataset.node !== state.nodeId)
      portEl.classList.add('port-hover');
    if (nodeEl && nodeEl.dataset.node !== state.nodeId) {
      const target = nodeById(nodeEl.dataset.node);
      const invalid = state.mode === 'out'
        ? TRIGGER_TYPES.has(target?.type)
        : NO_OUTPUT_TYPES.has(target?.type);
      nodeEl.classList.add(invalid ? 'drop-invalid' : 'drop-hover');
    }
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
    document.querySelectorAll('.node')
      .forEach(n => n.classList.remove('connect-target', 'drop-hover', 'drop-invalid'));
    document.querySelectorAll('.port-hover').forEach(p => p.classList.remove('port-hover'));
  };
  const up = ev => {
    cleanup();
    if (!moved) {
      toast(state.mode === 'out'
        ? (state.kind === 'true' ? 'Đang nối nhánh Đúng: hãy bấm vào bước đích.'
          : state.kind === 'false' ? 'Đang nối nhánh Sai: hãy bấm vào bước đích.'
          : 'Đang nối: hãy bấm vào bước đích (hoặc cổng đầu vào của nó).')
        : 'Đang tìm bước trước: hãy bấm vào bước sẽ chạy trước bước này.');
      return;
    }
    const {nodeEl, portEl} = hoverAt(ev);
    if (!nodeEl) {
      connectState = null; renderCanvas();
      toast(state.mode === 'out'
        ? 'Chưa nối được: hãy thả chuột ngay trên bước đích hoặc cổng đầu vào của nó.'
        : 'Chưa nối được: hãy thả chuột ngay trên bước trước hoặc cổng đầu ra của nó.');
      return;
    }
    const otherId = nodeEl.dataset.node;
    if (state.mode === 'out') {
      finishConnect(state.nodeId, otherId, state.kind);
    } else if (portEl?.dataset.port && portEl.dataset.port === otherId) {
      finishConnect(otherId, state.nodeId, portEl.dataset.kind);
    } else if (BRANCH_TYPES.has(nodeById(otherId)?.type)) {
      connectState = null; renderCanvas();
      toast('Bước này có hai cổng Đúng/Sai — hãy thả dây vào đúng cổng ở cạnh phải của nó.');
    } else {
      finishConnect(otherId, state.nodeId, 'dependsOn');
    }
  };
  document.addEventListener('pointermove', move, {passive: true});
  document.addEventListener('pointerup', up);
}
function edgePathD(e) {
  const a = nodeById(e.from), b = nodeById(e.to);
  const [x1, y1] = outAnchor(a, e.kind), [x2, y2] = inAnchor(b);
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
    if (path) path.setAttribute('d', edgePathD(e));
    const label = svg.querySelector(`[data-edge-label="${i}"]`);
    if (label) {
      const [x1, y1] = outAnchor(a, e.kind), [x2, y2] = inAnchor(b);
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
    node.x = Math.max(16, origX + dx); node.y = Math.max(0, origY + dy);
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
           `<option value="${t}">${esc(d.label)}</option>`).join('')}</select></label>
       <span class="muted">Kéo để đổi thứ tự · bấm ＋ để chèn bước</span>
     </div>` +
    ordered.map((n, i) => `
      ${i > 0 ? `<div class="wizard-arrow">↓</div>
        <button class="wizard-add" data-insert-after="${ordered[i - 1].id}" aria-label="Chèn bước tại đây">＋</button>` : ''}
      <div class="wizard-step ${n.id === selectedNodeId ? 'selected' : ''}" draggable="true"
        data-wizard-node="${n.id}" tabindex="0" role="button" aria-label="Bước ${i + 1}: ${esc(n.label)}">
        <div class="wizard-num">${i + 1}</div>
        <div style="flex:1"><strong>${icon((NODE_DEFS[n.type] || {}).icon || 'file')} ${esc(n.label)}</strong>
          <div>${esc(sentenceFor(n))}</div>
          ${effectFor(n.id) ? `<div class="muted">${esc(effectFor(n.id).effectText)}</div>` : ''}</div>
        ${LOCKED_TYPES.has(n.type) ? `<span class="lock">${icon('lock', 12)} hệ thống</span>`
          : `<button class="del" data-del-node="${n.id}" aria-label="Xoá bước">${icon('x', 15)}</button>`}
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
const COMMON_FACTS = [
  {name:'name',label:'Tên'},{name:'email',label:'Email'},{name:'total',label:'Tổng tiền'},
  {name:'amount',label:'Số tiền'},{name:'status',label:'Trạng thái'},{name:'tier',label:'Hạng khách'},
  {name:'price',label:'Giá'},{name:'httpStatus',label:'Mã HTTP trả về'},
  {name:'scheduledAt',label:'Thời điểm chạy lịch'}];
function availableFacts() {
  const names = new Map(COMMON_FACTS.map(f => [f.name, f.label]));
  for (const f of sampleFacts) if (f.key.trim()) names.set(f.key.trim(), f.key.trim());
  return [...names.entries()].map(([name, label]) => ({name, label}));
}
function factChips(targetConfigKey, format) {
  return `<div class="fact-chips"><span class="muted">Chèn dữ liệu:</span>` +
    availableFacts().map(f =>
      `<button type="button" class="var-chip" data-insert-fact="${esc(f.name)}"
        data-insert-target="${targetConfigKey}" data-insert-format="${format}"
        title="Bấm để chèn ${esc(f.name)}">${esc(f.label)}</button>`).join('') + '</div>';
}
function fieldOptions(selected) {
  const trigger = graph.nodes.find(n => n.type === 'trigger');
  const entity = trigger?.config?.entity || 'products';
  const fields = templateType === 'campaign' ? entityFields('customers')
    : templateType === 'crud' ? entityFields(entity)
    : templateType === 'pricing'
      ? [{name:'tier',label:'Hạng khách'},{name:'subtotal',label:'Tạm tính'},{name:'region',label:'Khu vực'}]
      : [...availableFacts()];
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
  $('configTitle').innerHTML = `${icon((NODE_DEFS[node.type] || {}).icon || 'file', 19)} ${esc(node.label)}`;
  let html = fieldHtml('Tên bước', `<input id="cfgLabel" value="${esc(node.label)}"/>`);
  if (LOCKED_TYPES.has(node.type)) {
    html += `<p class="muted">${icon('lock', 14)} Đây là rule hệ thống chạy thật trong engine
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
      html += fieldHtml('Công thức', textInput('formula', c.formula) + factChips('formula', 'plain'),
        'Bấm tên dữ liệu để chèn vào công thức. Ví dụ: price * 1.05, totalSpent + 100, hoặc chữ trong dấu nháy đơn.');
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
        'Bấm chip bên dưới để chèn dữ liệu. Demo ghi vào hộp thư đi, không gửi thật.');
      html += factChips('message', 'brace1');
      break;
    case 'generatePdf': case 'pdfOutput':
      html += fieldHtml('Loại PDF', selectInput('documentType', c.documentType || 'invoice',
        [['invoice','Hoá đơn'],['quotation','Báo giá'],['decision-report','Báo cáo quyết định giá']]));
      break;
    case 'webhook-trigger':
      html += `<p class="muted">Hệ thống khác gửi dữ liệu (JSON) tới địa chỉ riêng của workflow này.
        Các trường trong JSON thành dữ liệu để các bước sau dùng (ví dụ <b>total</b>, <b>name</b>).
        Bấm <b>Xuất bản</b> để nhận địa chỉ webhook kèm nút sao chép và gửi thử.</p>`;
      html += fieldHtml('Khoá bí mật (tuỳ chọn)', textInput('secret', c.secret),
        'Nếu đặt, bên gửi phải kèm header X-Webhook-Secret đúng khoá này.');
      if (lastSavedWorkflow?.webhookPath)
        html += `<p class="muted">Địa chỉ hiện tại:<br/><code>${esc(location.origin + lastSavedWorkflow.webhookPath)}</code></p>`;
      break;
    case 'schedule-trigger':
      html += fieldHtml('Chạy khi nào?', selectInput('scheduleKind', c.scheduleKind || 'daily',
        [['everyMinutes','Mỗi X phút'],['hourly','Mỗi giờ'],['daily','Hằng ngày'],['weekly','Hằng tuần']]));
      if (c.scheduleKind === 'everyMinutes')
        html += fieldHtml('Mỗi bao nhiêu phút?', textInput('everyMinutes', c.everyMinutes ?? 30, 'number', '1'));
      if (c.scheduleKind === 'weekly')
        html += fieldHtml('Vào thứ mấy?', selectInput('weekday', c.weekday ?? 1,
          WEEKDAYS_VI.map((label, i) => [String(i), label])));
      if (c.scheduleKind !== 'everyMinutes')
        html += fieldHtml('Lúc mấy giờ? (giờ Việt Nam)', `<input data-config="time" type="time" value="${esc(c.time || '09:00')}"/>`);
      html += `<p class="muted">${icon('clock', 14)} Lần chạy tới dự kiến: <b>${esc(nextRunPreview(c))}</b> (giờ Việt Nam).
        Bấm <b>Xuất bản</b> để kích hoạt lịch. Lưu ý: bản demo miễn phí chỉ chạy lịch khi máy chủ đang thức —
        muốn chạy đều 24/7 cần gói máy chủ trả phí hoặc dịch vụ ping bên ngoài.</p>`;
      break;
    case 'http-request':
      html += fieldHtml('Cách gọi', selectInput('method', c.method || 'GET',
        [['GET','GET — lấy dữ liệu'],['POST','POST — gửi dữ liệu'],['PUT','PUT — cập nhật'],['DELETE','DELETE — xoá']]));
      html += fieldHtml('Địa chỉ API (URL)', textInput('url', c.url),
        'Địa chỉ công khai http/https. Bấm chip bên dưới để chèn dữ liệu, không cần gõ cú pháp.');
      html += factChips('url', 'brace2');
      html += fieldHtml('Header (mỗi dòng một cái)', `<textarea data-config="headers" rows="2" placeholder="Authorization: Bearer …">${esc(c.headers || '')}</textarea>`,
        'Khoá bí mật nên để trong biến môi trường máy chủ rồi chèn bằng chip env bên dưới — không lưu khoá thật vào workflow.');
      html += `<div class="fact-chips"><button type="button" class="var-chip"
        data-insert-fact="env:API_KEY" data-insert-target="headers" data-insert-format="brace2"
        title="Chèn tham chiếu biến môi trường">${icon('key', 14)} Chèn khoá từ biến môi trường</button></div>`;
      if ((c.method || 'GET') === 'POST' || c.method === 'PUT') {
        html += fieldHtml('Nội dung gửi đi (JSON)', `<textarea data-config="body" rows="4" placeholder='{"text":"Đơn mới"}'>${esc(c.body || '')}</textarea>`,
          'Bấm chip để chèn dữ liệu vào nội dung.');
        html += factChips('body', 'brace2');
      }
      html += fieldHtml('Chờ tối đa (giây)', textInput('timeoutSeconds', c.timeoutSeconds ?? 15, 'number', '1'));
      html += fieldHtml('Thử lại khi lỗi (lần)', textInput('retry', c.retry ?? 1, 'number', '1'),
        'Tối đa 3 lần, chỉ thử lại khi lỗi mạng hoặc máy chủ bên kia trả lỗi 5xx.');
      html += `<label class="inline" style="margin:8px 0"><input data-config="continueOnError" type="checkbox"
        ${c.continueOnError ? 'checked' : ''}/> Tiếp tục chạy các bước sau nếu gọi API lỗi</label>
        <p class="muted">Kết quả gọi API nằm ở dữ liệu <b>httpStatus</b> (mã trả về) và <b>httpBody</b> (nội dung) cho bước sau dùng.
        Địa chỉ nội bộ (localhost, mạng riêng) bị chặn để bảo vệ hệ thống.</p>`;
      break;
  }
  if (!LOCKED_TYPES.has(node.type))
    html += `<button class="btn secondary" id="cfgDelete">${icon('trash', 15)} Xoá bước này</button>`;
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
      node.config[el.dataset.config] = el.type === 'checkbox' ? el.checked
        : el.type === 'number' ? (raw === '' ? null : Number(raw)) : raw;
      if (node.type === 'schedule-trigger') {
        node.config.cron = cronFromChoices(node.config);
        node.config.timezone = 'Asia/Bangkok';
      }
      rerenderSoon();
      scheduleSimulate();
    });
    el.addEventListener('change', () => { renderConfig(); });
  });
  $('configBody').querySelectorAll('[data-insert-fact]').forEach(chip =>
    chip.addEventListener('click', () => {
      const target = $('configBody').querySelector(`[data-config="${chip.dataset.insertTarget}"]`);
      if (!target) return;
      const text = chip.dataset.insertFormat === 'plain' ? chip.dataset.insertFact
        : chip.dataset.insertFormat === 'brace1'
        ? `{${chip.dataset.insertFact}}` : `{{${chip.dataset.insertFact}}}`;
      const start = target.selectionStart ?? target.value.length;
      target.value = target.value.slice(0, start) + text + target.value.slice(target.selectionEnd ?? start);
      target.dispatchEvent(new Event('input', {bubbles: true}));
      target.focus();
    }));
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
     <button class="btn secondary" id="edgeDelete">${icon('trash', 15)} Xoá đường nối</button>`;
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
      <button class="btn primary" id="simRun">${icon('play', 15)} Chạy thử</button>
      <button class="btn secondary" id="simPdf">${icon('download', 15)} Tải PDF kết quả</button>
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
  const decisionLabel = {approve:'Duyệt tự động', review:'Cần duyệt tay', reject:'Từ chối'}[r.decision] || r.decision;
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
        `<div class="issue error">${icon('ban', 15)} ${esc(i.message)}</div>`).join('');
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
function factsFromRows() {
  const record = {};
  for (const row of sampleFacts) {
    const key = row.key.trim();
    if (!key) continue;
    const raw = String(row.value ?? '').trim();
    record[key] = raw !== '' && !Number.isNaN(Number(raw)) ? Number(raw)
      : raw === 'true' ? true : raw === 'false' ? false : row.value;
  }
  return record;
}
function factsFormHtml() {
  return `<p class="muted">Dữ liệu mẫu để chạy thử — mỗi dòng một thông tin (tên + giá trị),
    không cần viết JSON. Đây cũng là dữ liệu webhook/schedule sẽ nhận khi chạy thật.</p>
    ${sampleFacts.map((row, i) => `<div class="fact-row">
      <input data-fact-key="${i}" value="${esc(row.key)}" placeholder="Tên (vd total)" aria-label="Tên dữ liệu"/>
      <input data-fact-value="${i}" value="${esc(row.value)}" placeholder="Giá trị (vd 250)" aria-label="Giá trị"/>
      <button class="btn secondary small" data-fact-del="${i}" aria-label="Xoá dòng">${icon('x', 15)}</button>
    </div>`).join('')}
    <button class="btn secondary small" id="factAdd">＋ Thêm dòng dữ liệu</button>`;
}
function wireFactsForm() {
  $('simBody').querySelectorAll('[data-fact-key]').forEach(el =>
    el.addEventListener('input', () => { sampleFacts[Number(el.dataset.factKey)].key = el.value; }));
  $('simBody').querySelectorAll('[data-fact-value]').forEach(el =>
    el.addEventListener('input', () => { sampleFacts[Number(el.dataset.factValue)].value = el.value; }));
  $('simBody').querySelectorAll('[data-fact-del]').forEach(el =>
    el.addEventListener('click', () => {
      sampleFacts.splice(Number(el.dataset.factDel), 1);
      renderSimPanel();
    }));
  $('factAdd')?.addEventListener('click', () => {
    sampleFacts.push({key:'', value:''});
    renderSimPanel();
  });
}
async function runManualReal() {
  if (!confirm('Chạy thật ngay với dữ liệu mẫu? Các bước hành động (gọi API, tạo coupon, thông báo) sẽ thực thi thật và được ghi vào Lịch sử chạy.')) return;
  try {
    const result = await api('/api/studio/runs/manual', {method:'POST', body: JSON.stringify({
      tenantId:'default', name: $('wfName').value.trim() || 'Quy trình của tôi',
      workflowId: lastSavedWorkflow?.id ?? null, graph, record: factsFromRows()})});
    genericResult = {rejected: result.rejected, rejectMessage: result.rejectMessage,
      record: result.record, trace: result.trace};
    const el = $('genericResult');
    if (el) el.innerHTML = genericResultHtml();
    toast(result.status === 'success' ? 'Chạy thật xong. Xem chi tiết ở Lịch sử chạy.'
      : result.status === 'partial' ? 'Chạy xong nhưng có bước lỗi — xem Lịch sử chạy.'
      : 'Chạy thật bị lỗi/chặn — xem Lịch sử chạy để biết bước nào.');
    await animateNodes((result.trace || []).filter(t => t.status !== 'skipped').map(t => t.nodeId));
    switchTab('runs');
    await loadRuns(result.runId);
  } catch (e) { toast('Không chạy thật được: ' + e.message); }
}
function renderGenericSim() {
  if (templateType !== 'crud') return renderAutomationSim();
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
    <button class="btn primary" id="genericRun">${icon('play', 15)} Chạy thử quy tắc</button>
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
function renderAutomationSim() {
  $('simTitle').textContent = 'Chạy thử & chạy thật';
  $('simBody').innerHTML = `
    ${factsFormHtml()}
    <div class="toolbar-group" style="margin-top:12px">
      <button class="btn primary" id="genericRun">${icon('play', 15)} Chạy thử (khô)</button>
      <button class="btn" id="manualRunBtn">${icon('send', 15)} Chạy thật ngay</button>
    </div>
    <p class="muted">Chạy thử không gọi API thật và không lưu gì. Chạy thật thực thi mọi bước
      và ghi lại ở tab <b>Lịch sử chạy</b>.</p>
    <div id="genericResult">${genericResult ? genericResultHtml() : ''}</div>`;
  wireFactsForm();
  $('genericRun').addEventListener('click', async () => {
    try {
      genericResult = await api('/api/studio/workflows/simulate-generic', {method:'POST',
        body: JSON.stringify({graph, tenantId:'default', entity:'automation',
          operation:'Simulate', record: factsFromRows()})});
      $('genericResult').innerHTML = genericResultHtml();
      await animateNodes(genericResult.trace.filter(t => t.status !== 'skipped').map(t => t.nodeId));
    } catch (e) { toast('Không chạy thử được: ' + e.message); }
  });
  $('manualRunBtn').addEventListener('click', runManualReal);
}
function genericResultHtml() {
  const r = genericResult;
  return `${r.rejected
      ? `<div class="issue error" style="background:#fde8e8;border-radius:10px;padding:11px">${icon('ban', 15)} <strong>Bị chặn:</strong> ${esc(r.rejectMessage)}</div>`
      : `<div class="issue" style="background:#e9f7ee;border-radius:10px;padding:11px">${icon('checkCircle', 15)} <strong>Được lưu.</strong> Dữ liệu sau quy tắc: ${esc(JSON.stringify(r.record))}</div>`}
    <ul class="trace">${r.trace.map(t =>
      `<li class="${t.status === 'skipped' ? 'skipped' : t.status === 'error' || !t.isSuccess ? 'bad' : 'ok'}">
        <strong>${icon(t.status === 'skipped' ? 'skip' : t.status === 'error' ? 'ban' : 'checkCircle', 15)} ${esc(t.label)}:</strong>
        ${esc(t.effectText)}${t.durationMs ? ` <span class="muted">(${Math.round(t.durationMs)} ms)</span>` : ''}</li>`).join('')}</ul>`;
}

function renderCampaignSim() {
  $('simTitle').textContent = 'Campaign: chạy thử & chạy thật';
  const r = campaignResult;
  $('simBody').innerHTML = `
    <p class="muted">Chạy thử sẽ đếm khách khớp nhóm, ước tính chi phí và xem trước coupon.
    Chạy thật sẽ tạo coupon và ghi thông báo vào <b>Hộp thư đi</b> (demo không gửi email thật).</p>
    <div class="toolbar-group">
      <button class="btn primary" id="campaignSimBtn">${icon('play', 15)} Chạy thử campaign</button>
      <button class="btn" id="campaignRunBtn">${icon('send', 15)} Chạy campaign</button>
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
      toast(`Campaign xong: ${campaignResult.matchedCount} khách, coupon ${campaignResult.couponCode}. Xem ở Lịch sử chạy.`);
      loadOutbox();
      if (campaignResult.runId) { switchTab('runs'); loadRuns(campaignResult.runId); }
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
  currentDescription = '';
  lastSavedWorkflow = null;
  $('publishInfo').hidden = true;
  $('aiBanner').hidden = true;
  renderSimPanel();
  refreshWorkflow();
  fitToView();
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
      tenantId:'default', name: $('wfName').value.trim() || 'Quy trình của tôi',
      description: currentDescription || null, status, graph})});
    lastSavedWorkflow = saved;
    toast(status === 'published'
      ? `Đã xuất bản “${saved.name}” (phiên bản ${saved.version}). Quy tắc bắt đầu áp dụng thật.`
      : `Đã lưu nháp “${saved.name}” (phiên bản ${saved.version}).`);
    $('aiBanner').hidden = true;
    renderPublishInfo(saved, status);
    loadSavedWorkflows();
    loadMyWorkflows();
  } catch (e) { handleApiKeyError(e, 'Không lưu được'); }
}
function renderPublishInfo(saved, status) {
  const box = $('publishInfo');
  const parts = [];
  if (saved.webhookPath) {
    const url = location.origin + saved.webhookPath;
    parts.push(status === 'published'
      ? `<strong>${icon('link', 15)} Địa chỉ webhook của bạn</strong> — đưa cho hệ thống khác để họ gửi dữ liệu vào:
         <code id="webhookUrl">${esc(url)}</code>
         <button class="btn secondary small" id="copyWebhook">${icon('copy', 14)} Sao chép địa chỉ</button>
         <button class="btn secondary small" id="testWebhook">${icon('send', 14)} Gửi thử dữ liệu mẫu</button>
         <span class="muted">Gửi thử sẽ chạy workflow thật với dữ liệu mẫu ở cột phải và ghi vào Lịch sử chạy.</span>`
      : `<strong>${icon('link', 15)} Webhook</strong> sẽ hoạt động tại <code>${esc(url)}</code> sau khi bạn bấm <b>Xuất bản</b>.`);
  }
  if (saved.nextRunAtUtc)
    parts.push(`<strong>${icon('clock', 15)} Lịch đã kích hoạt.</strong> Lần chạy tới:
      <b>${esc(new Date(saved.nextRunAtUtc).toLocaleString('vi-VN'))}</b> (giờ máy của bạn).
      Lưu ý bản demo miễn phí chỉ chạy khi máy chủ đang thức.`);
  if (!parts.length) { box.hidden = true; box.innerHTML = ''; return; }
  box.innerHTML = parts.join('<hr style="border:0;border-top:1px solid #cfe3d4;margin:10px 0"/>');
  box.hidden = false;
  $('copyWebhook')?.addEventListener('click', async () => {
    try { await navigator.clipboard.writeText(location.origin + saved.webhookPath); toast('Đã sao chép địa chỉ webhook.'); }
    catch { toast('Không sao chép tự động được — hãy bôi đen địa chỉ và copy tay.'); }
  });
  $('testWebhook')?.addEventListener('click', async () => {
    const secret = graph.nodes.find(n => n.type === 'webhook-trigger')?.config?.secret;
    try {
      const res = await fetch(saved.webhookPath, {method:'POST',
        headers: {'Content-Type':'application/json', ...(secret ? {'X-Webhook-Secret': secret} : {})},
        body: JSON.stringify(factsFromRows())});
      const data = await res.json().catch(() => ({}));
      if (!res.ok) throw new Error(data.error || ('Lỗi ' + res.status));
      toast(`Webhook đã chạy: ${data.status === 'success' ? 'thành công' : data.status}. Xem từng bước ở Lịch sử chạy.`);
      switchTab('runs');
      loadRuns(data.runId);
    } catch (e) { toast('Gửi thử không được: ' + e.message); }
  });
}

/* ───────────────────────── Workflow của tôi ───────────────────────── */
const TRIGGER_LABELS = {webhook:'Webhook', schedule:'Theo lịch', crud:'Dữ liệu thay đổi',
  manual:'Chạy tay', pricing:'Tính giá', campaign:'Campaign'};
async function loadMyWorkflows() {
  try {
    const list = await api('/api/studio/workflows?tenantId=default');
    $('myWorkflows').innerHTML = list.length
      ? `<table><tr><th>Tên</th><th>Bắt đầu bằng</th><th>Trạng thái</th><th>Phiên bản</th><th>Cập nhật</th><th></th></tr>
        ${list.map(w => `<tr>
          <td><strong>${esc(w.name)}</strong>
            ${w.createdBy === 'agent' ? `<span class="agent-badge" title="Do agent ${esc(w.agentName || '')} tạo — bạn duyệt rồi xuất bản">${icon('bot', 13)} Agent tạo</span>` : ''}
            ${w.description ? `<br/><span class="muted">${esc(w.description)}</span>` : ''}</td>
          <td>${esc(TRIGGER_LABELS[w.triggerType] || w.triggerType || '—')}
            ${w.nextRunAtUtc ? `<br/><span class="muted">chạy tới ${esc(new Date(w.nextRunAtUtc).toLocaleString('vi-VN'))}</span>` : ''}</td>
          <td>${w.status === 'published' ? '<span class="run-badge ok">Đã xuất bản</span>' : '<span class="run-badge skipped">Nháp</span>'}</td>
          <td>v${w.version}</td>
          <td>${esc(new Date(w.updatedAt || w.createdAt).toLocaleString('vi-VN'))}</td>
          <td style="white-space:nowrap">
            <button class="btn secondary small" data-wf-open="${w.id}">Mở</button>
            <button class="btn secondary small" data-wf-dup="${w.id}">Nhân bản</button>
            <button class="btn secondary small" data-wf-rename="${w.id}" data-wf-name="${esc(w.name)}">Đổi tên</button>
            <button class="btn secondary small" data-wf-del="${w.id}" data-wf-name="${esc(w.name)}">Xoá</button>
          </td></tr>`).join('')}</table>`
      : '<p class="muted">Chưa có workflow nào. Bấm “＋ Tạo workflow mới” để dựng cái đầu tiên.</p>';
    $('myWorkflows').querySelectorAll('[data-wf-open]').forEach(b =>
      b.addEventListener('click', () => openSavedWorkflow(Number(b.dataset.wfOpen))));
    $('myWorkflows').querySelectorAll('[data-wf-dup]').forEach(b =>
      b.addEventListener('click', async () => {
        try {
          const copy = await api(`/api/studio/workflows/${b.dataset.wfDup}/duplicate`, {method:'POST'});
          toast(`Đã nhân bản thành “${copy.name}” (bản nháp).`);
          loadMyWorkflows(); loadSavedWorkflows();
        } catch (e) { toast('Không nhân bản được: ' + e.message); }
      }));
    $('myWorkflows').querySelectorAll('[data-wf-rename]').forEach(b =>
      b.addEventListener('click', async () => {
        const name = prompt('Tên mới cho workflow:', b.dataset.wfName);
        if (!name || name.trim() === b.dataset.wfName) return;
        try {
          await api(`/api/studio/workflows/${b.dataset.wfRename}/rename`,
            {method:'PUT', body: JSON.stringify({name: name.trim()})});
          toast('Đã đổi tên workflow.');
          loadMyWorkflows(); loadSavedWorkflows();
        } catch (e) { toast('Không đổi tên được: ' + e.message); }
      }));
    $('myWorkflows').querySelectorAll('[data-wf-del]').forEach(b =>
      b.addEventListener('click', async () => {
        if (!confirm(`Xoá workflow “${b.dataset.wfName}” và mọi phiên bản của nó? Lịch sử chạy vẫn được giữ.`)) return;
        try {
          await api(`/api/studio/workflows/${b.dataset.wfDel}`, {method:'DELETE'});
          toast('Đã xoá workflow.');
          loadMyWorkflows(); loadSavedWorkflows();
        } catch (e) { toast('Không xoá được: ' + e.message); }
      }));
  } catch (e) { $('myWorkflows').textContent = e.message; }
}
async function openSavedWorkflow(id) {
  const saved = await api('/api/studio/workflows/' + id);
  graph = saved.graph;
  templateType = graph.metadata?.templateType || 'blank';
  currentDescription = saved.description || '';
  lastSavedWorkflow = saved;
  selectedNodeId = null; selectedEdgeIdx = -1;
  simResult = null; genericResult = null; campaignResult = null; undoStack = [];
  $('wfName').value = saved.name;
  $('aiBanner').hidden = true;
  renderSimPanel();
  refreshWorkflow();
  renderPublishInfo(saved, saved.status);
  switchTab('workflow');
  fitToView();
  toast(`Đã mở “${saved.name}” phiên bản ${saved.version} (${saved.status === 'published' ? 'đã xuất bản' : 'nháp'}).`);
}

/* ───────────────────────── Lịch sử chạy ───────────────────────── */
const RUN_TRIGGER_LABELS = {webhook:'Webhook', schedule:'Theo lịch', manual:'Chạy tay',
  campaign:'Campaign', crud:'Quy tắc dữ liệu'};
const RUN_STATUS_LABELS = {success:['ok','Thành công'], failed:['error','Thất bại'],
  partial:['partial','Xong nhưng có lỗi']};
async function loadRuns(selectRunId) {
  try {
    const runs = await api('/api/studio/runs?tenantId=default&take=50');
    $('runsList').innerHTML = runs.length
      ? `<table><tr><th>Thời gian</th><th>Workflow</th><th>Kích hoạt</th><th>Kết quả</th><th>Thời lượng</th></tr>
        ${runs.map(r => {
          const [cls, label] = RUN_STATUS_LABELS[r.status] || ['skipped', r.status];
          return `<tr class="run-row" data-run-id="${r.id}">
            <td>${esc(new Date(r.startedAt).toLocaleString('vi-VN'))}</td>
            <td><strong>${esc(r.workflowName)}</strong>${r.workflowVersion ? ` <span class="muted">v${r.workflowVersion}</span>` : ''}
              ${r.createdBy === 'agent' ? `<span class="agent-badge">${icon('bot', 12)} Agent</span>` : ''}</td>
            <td>${esc(RUN_TRIGGER_LABELS[r.triggerType] || r.triggerType)}</td>
            <td><span class="run-badge ${cls}">${label}</span></td>
            <td>${r.durationMs >= 1000 ? (r.durationMs / 1000).toFixed(1) + ' giây' : Math.round(r.durationMs) + ' ms'}</td></tr>`;
        }).join('')}</table>`
      : '<p class="muted">Chưa có lần chạy thật nào. Xuất bản workflow webhook rồi gửi thử, ' +
        'hoặc bấm “Chạy thật ngay” ở cột chạy thử của workflow.</p>';
    $('runsList').querySelectorAll('[data-run-id]').forEach(row =>
      row.addEventListener('click', () => loadRunDetail(row.dataset.runId)));
    if (selectRunId) await loadRunDetail(selectRunId);
  } catch (e) { $('runsList').textContent = e.message; }
}
async function loadRunDetail(runId) {
  try {
    const r = await api('/api/studio/runs/' + runId);
    const [cls, label] = RUN_STATUS_LABELS[r.status] || ['skipped', r.status];
    $('runDetail').innerHTML = `
      <h3>${esc(r.workflowName)} — <span class="run-badge ${cls}">${label}</span></h3>
      <p class="muted">${esc(RUN_TRIGGER_LABELS[r.triggerType] || r.triggerType)} ·
        ${esc(new Date(r.startedAt).toLocaleString('vi-VN'))} ·
        ${r.durationMs >= 1000 ? (r.durationMs / 1000).toFixed(1) + ' giây' : Math.round(r.durationMs) + ' ms'}</p>
      ${r.error ? `<div class="issue error" style="background:#fde8e8;border-radius:10px;padding:11px">${icon('ban', 15)} ${esc(r.error)}</div>` : ''}
      <details><summary><strong>Dữ liệu đầu vào</strong></summary>
        <pre style="background:#f4f7f7;border-radius:8px;padding:9px;overflow:auto;font-size:12px">${esc(JSON.stringify(r.input, null, 2))}</pre></details>
      <ol class="step-timeline">
        ${r.steps.map(st => `<li class="${esc(st.status)}">
          <strong>${st.status === 'skipped' ? 'Bỏ qua' : st.status === 'error' ? 'Lỗi' : 'Đã chạy'} — ${esc(st.label)}</strong>
          ${st.durationMs ? `<span class="muted">(${Math.round(st.durationMs)} ms)</span>` : ''}
          <br/>${esc(st.effectText)}
          ${st.error && st.status === 'error' ? `<br/><span style="color:var(--bad)">${esc(st.error)}</span>` : ''}
          ${st.output && Object.keys(st.output).length
            ? `<details><summary class="muted">Dữ liệu sau bước này</summary><pre>${esc(JSON.stringify(st.output, null, 2))}</pre></details>` : ''}
        </li>`).join('')}
      </ol>`;
  } catch (e) { $('runDetail').textContent = e.message; }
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
      ${icon('checkCircle', 15)} <strong>${esc(headline)}</strong></div>
    ${(result.trace || []).length
      ? `<h3>Quy tắc đã chạy</h3><ul class="trace">${result.trace.map(t =>
          `<li class="${t.isSuccess ? 'ok' : 'bad'}"><strong>${esc(t.label)}:</strong> ${esc(t.effectText)}</li>`).join('')}</ul>`
      : '<p class="muted">Chưa có quy tắc đã xuất bản nào cho thao tác này.</p>'}`;
}
function showDataError(e) {
  const trace = e.data?.trace || [];
  $('dataTrace').innerHTML = `<div class="issue error" style="background:#fde8e8;border-radius:10px;padding:11px;margin-top:12px">
      ${icon('ban', 15)} <strong>Bị chặn bởi quy tắc${e.data?.workflow ? ' “' + esc(e.data.workflow) + '”' : ''}:</strong> ${esc(e.message)}</div>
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

/* ───────────────────────── Nhật ký hệ thống ───────────────────────── */
let logAutoTimer = null;
async function loadLogs() {
  const level = $('logLevel').value;
  const q = $('logSearch').value.trim();
  const params = new URLSearchParams({take: '100'});
  if (level) params.set('level', level);
  if (q) params.set('q', q);
  try {
    const data = await api('/api/studio/logs?' + params);
    const levelBadge = lvl => lvl === 'Error' || lvl === 'Critical' ? 'error'
      : lvl === 'Warning' ? 'partial' : lvl === 'Debug' ? 'skipped' : 'ok';
    $('logsList').innerHTML = data.entries.length
      ? `<table class="log-table"><tr><th>Thời gian</th><th>Mức</th><th>Nội dung</th></tr>
        ${data.entries.map(e => `<tr>
          <td style="white-space:nowrap">${esc(new Date(e.timeUtc).toLocaleTimeString('vi-VN'))}</td>
          <td><span class="run-badge ${levelBadge(e.level)}">${esc(e.level)}</span></td>
          <td><span class="log-msg">${esc(e.message)}</span>
            <br/><span class="muted">${esc(e.category.split('.').pop())}${
              e.properties?.CorrelationId ? ' · mã truy vết ' + esc(String(e.properties.CorrelationId).slice(0, 8)) : ''}${
              e.properties?.WorkflowRunId ? ' · lần chạy ' + esc(String(e.properties.WorkflowRunId).slice(0, 8)) : ''}</span></td>
        </tr>`).join('')}</table>`
      : '<p class="muted">Chưa có dòng log nào khớp. Hãy chạy thử một workflow hoặc tính giá rồi quay lại.</p>';
  } catch (e) {
    $('logsList').innerHTML = `<div class="issue warning" style="background:#fff3cd;border-radius:10px;padding:11px">
      Không đọc được nhật ký: ${esc(e.message)}.
      Nếu máy chủ bật ApiKey, hãy nhập khoá ở mục “Nâng cao: khoá API” trong tab Quy trình.</div>`;
  }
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
  ['label','tag','Nhãn chữ','Chữ cố định hoặc kèm biến'],
  ['field','link','Trường dữ liệu','Gắn với dữ liệu đơn hàng'],
  ['heading','type','Tiêu đề','Chữ lớn, đậm'],
  ['brandHeader','store','Tên shop','Tên shop nổi bật'],
  ['imagePlaceholder','image','Logo (khung chờ)','Khung logo/thương hiệu'],
  ['itemsTable','list','Bảng mặt hàng','Danh sách mặt hàng'],
  ['discountLines','percent','Dòng giảm giá','Giảm giá + coupon'],
  ['totals','calculator','Tổng tiền','Tạm tính đến tổng cộng'],
  ['conditionalBadge','star','Nhãn điều kiện','Chỉ hiện khi VIP/cần duyệt/có coupon'],
  ['note','note','Ghi chú','Lời cảm ơn, lưu ý'],
  ['terms','text','Điều khoản','Điều khoản đổi trả…'],
  ['qrPlaceholder','image','Khung QR','Khung QR thanh toán'],
  ['signature','note','Chữ ký','Dòng ký tên'],
  ['line','minus','Đường kẻ','Đường phân cách'],
  ['spacer','minus','Giãn cách','Giãn cách dọc'],
  ['pageInfo','file','Thông tin trang','Số trang / ngày']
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
  $('pdfToolbox').innerHTML = TOOLBOX.map(([type, iconName, label, desc]) =>
    `<button class="palette-item" draggable="true" data-tool-drag="${type}" title="${esc(desc)}">
      <span aria-hidden="true">${icon(iconName, 19)}</span>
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
    imagePlaceholder:'{{shop.name}}', conditionalBadge:'Ưu đãi dành cho khách VIP',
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
      bold: ['heading','type','conditionalBadge'].includes(type),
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
          <button class="del" data-del-control="${c.id}" aria-label="Xoá khối">${icon('x', 15)}</button>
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
      <button class="btn secondary" id="propDelete">${icon('trash', 15)} Xoá khối</button>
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
  } catch (e) { handleApiKeyError(e, 'Không lưu được mẫu'); }
}


/* ───────────────────────── Tạo workflow mới (wizard) ───────────────────────── */
let wizardState = null;
const WIZARD_TRIGGERS = [
  ['manual','Bấm chạy tay','Bạn bấm nút thì workflow chạy. Hợp để thử nghiệm và việc thủ công.'],
  ['webhook','Webhook từ hệ thống khác','Website/app khác gửi dữ liệu tới địa chỉ riêng của workflow.'],
  ['schedule','Theo lịch','Tự chạy mỗi X phút, mỗi giờ, hằng ngày hoặc hằng tuần.'],
  ['crud','Khi dữ liệu thay đổi','Chạy khi tạo/sửa/xoá sản phẩm, khách hàng, đơn hàng…'],
  ['pricing','Khi tính giá đơn hàng','Quy trình tính giá: giảm giá, coupon, vận chuyển, thuế, rủi ro.']
];
function openWizard() {
  wizardState = {step: 1, name: '', description: '', trigger: 'webhook', startFrom: 'blank'};
  $('wizardModal').hidden = false;
  renderWizardStep();
}
function closeWizard() { $('wizardModal').hidden = true; }
function renderWizardStep() {
  const w = wizardState;
  $('wizardStepLabel').textContent = [
    'Bước 1/3 — Đặt tên cho workflow',
    'Bước 2/3 — Workflow bắt đầu khi nào?',
    'Bước 3/3 — Bắt đầu trống hay từ mẫu?'][w.step - 1];
  $('wizardBack').style.visibility = w.step === 1 ? 'hidden' : 'visible';
  $('wizardNext').textContent = w.step === 3 ? 'Tạo và mở canvas' : 'Tiếp tục';
  if (w.step === 1) {
    $('wizardBody').innerHTML = `
      ${fieldHtml('Tên workflow', `<input id="wizName" value="${esc(w.name)}" placeholder="Ví dụ: Thông báo đơn lớn"/>`)}
      ${fieldHtml('Mục đích (không bắt buộc)', `<textarea id="wizDesc" rows="2" placeholder="Ví dụ: Đơn trên 1 triệu thì báo cho đội vận hành">${esc(w.description)}</textarea>`)}
      <p class="muted">Hoặc <button type="button" class="chip" id="wizAi">${icon('sparkles', 14)} Mô tả bằng lời để AI dựng giúp</button></p>`;
    $('wizName').addEventListener('input', e => { w.name = e.target.value; });
    $('wizDesc').addEventListener('input', e => { w.description = e.target.value; });
    $('wizAi').addEventListener('click', () => { closeWizard(); openAiModal(); });
    $('wizName').focus();
  } else if (w.step === 2) {
    $('wizardBody').innerHTML = `<div class="choice-grid">
      ${WIZARD_TRIGGERS.map(([key, title, desc]) => `
        <button type="button" class="choice-card ${w.trigger === key ? 'selected' : ''}" data-wiz-trigger="${key}">
          <strong>${title}</strong><span>${desc}</span></button>`).join('')}
    </div>`;
    $('wizardBody').querySelectorAll('[data-wiz-trigger]').forEach(b =>
      b.addEventListener('click', () => { w.trigger = b.dataset.wizTrigger; renderWizardStep(); }));
  } else {
    const templateOptions = [
      ['blank','Canvas trống','Chỉ có bước bắt đầu bạn đã chọn — tự kéo thả phần còn lại.'],
      ['automation','Mẫu automation webhook','Webhook → điều kiện → gọi API → thông báo.'],
      ['schedule','Mẫu theo lịch','Mỗi ngày 9 giờ sáng nhắc việc.'],
      ['crud','Mẫu quy tắc dữ liệu','Chặn giá âm, cộng phí đồ điện tử.'],
      ['campaign','Mẫu campaign','Tặng coupon cho khách VIP.']
    ];
    $('wizardBody').innerHTML = `<div class="choice-grid">
      ${templateOptions.map(([key, title, desc]) => `
        <button type="button" class="choice-card ${w.startFrom === key ? 'selected' : ''}" data-wiz-start="${key}">
          <strong>${title}</strong><span>${desc}</span></button>`).join('')}
    </div>
    <p class="muted">Workflow tạo ra là bản nháp trên canvas — bạn sửa thoải mái rồi mới Lưu/Xuất bản.</p>`;
    $('wizardBody').querySelectorAll('[data-wiz-start]').forEach(b =>
      b.addEventListener('click', () => { w.startFrom = b.dataset.wizStart; renderWizardStep(); }));
  }
}
async function finishWizard() {
  const w = wizardState;
  closeWizard();
  switchTab('workflow');
  if (w.startFrom !== 'blank' && w.trigger !== 'pricing') {
    await loadTemplate(w.startFrom, w.name.trim() || undefined);
  } else if (w.trigger === 'pricing') {
    await loadTemplate('pricing', w.name.trim() || undefined);
  } else {
    // Truly blank canvas with only the chosen trigger node.
    const triggerNode = {
      manual: {type:'trigger', label:'Bắt đầu', config:{triggerKind:'manual'}},
      webhook: {type:'webhook-trigger', label:'Nhận dữ liệu từ hệ thống khác', config:{secret:''}},
      schedule: {type:'schedule-trigger', label:'Chạy theo lịch',
        config:{scheduleKind:'daily', time:'09:00', everyMinutes:30, weekday:1, cron:'0 9 * * *', timezone:'Asia/Bangkok'}},
      crud: {type:'trigger', label:'Khi tạo Sản phẩm',
        config:{triggerKind:'crud', entity:'products', operation:'Create', timing:'Before'}}
    }[w.trigger];
    graph = {
      workflow: 'workflow-moi',
      metadata: {schema:'mui.engine.v2', templateType: w.trigger === 'crud' ? 'crud' : 'automation'},
      nodes: [{id:'start', type:triggerNode.type, label:triggerNode.label, order:10,
        x:60, y:180, config:triggerNode.config, metadata:{}}],
      edges: []
    };
    templateType = w.trigger === 'crud' ? 'crud' : 'automation';
    selectedNodeId = 'start'; selectedEdgeIdx = -1;
    simResult = null; genericResult = null; campaignResult = null; undoStack = [];
    $('wfName').value = w.name.trim() || 'Workflow mới của tôi';
    renderSimPanel();
    refreshWorkflow();
    fitToView();
  }
  currentDescription = w.description.trim();
  lastSavedWorkflow = null;
  $('publishInfo').hidden = true;
  toast('Canvas đã sẵn sàng. Kéo bước tiếp theo từ danh sách bên trái, rồi kéo nút ● để nối các bước.');
  document.querySelector('.studio-grid')?.scrollIntoView({behavior:'smooth', block:'start'});
}

/* ───────────────────────── AI dựng giúp + agent bên ngoài ───────────────────────── */
async function openAiModal() {
  $('aiModal').hidden = false;
  renderAgentPanel();
  try {
    const status = await api('/api/studio/ai/status');
    $('aiStatus').innerHTML = status.configured
      ? '<p class="muted">AI đã bật trong app. Mô tả xong bấm “AI dựng workflow”.</p>'
      : `<div class="issue warning" style="background:#fff3cd;border-radius:10px;padding:11px">
          <strong>Chưa bật AI trong app.</strong> Admin thêm biến <b>AI_API_KEY</b> vào
          Render → Environment (tuỳ chọn <b>AI_BASE_URL</b>, <b>AI_MODEL</b>) rồi tải lại trang.
          Trong lúc chờ, bạn vẫn có thể nhờ agent bên ngoài ở mục “Nhờ agent bên ngoài” bên dưới, hoặc tự kéo thả.</div>`;
    $('aiBuildBtn').disabled = !status.configured;
  } catch { $('aiStatus').innerHTML = ''; }
}
function renderAgentPanel() {
  const base = location.origin;
  const prompt = `Bạn là AI agent dựng workflow cho tôi trên Muonroi Studio.
Địa chỉ hệ thống: ${base}
Khoá Agent API: <dán AgentApiKey của tôi vào đây>
Việc cần làm:
1. GET ${base}/api/agent/manifest với header X-Api-Key để đọc danh mục node và luật validation.
2. Dựng workflow theo mô tả này: "<mô tả việc bạn muốn bằng tiếng Việt>"
3. POST ${base}/api/agent/workflows/validate để kiểm tra, sửa hết lỗi.
4. POST ${base}/api/agent/workflows với {name, description, graph, publish:false} để tạo bản nháp.
5. Gửi lại cho tôi studioUrl để tôi mở lên duyệt rồi xuất bản.`;
  $('agentPanelBody').innerHTML = `
    <p>Agent bên ngoài (Muse, ChatGPT, trợ lý nội bộ…) có thể dựng workflow giúp bạn qua
      <b>Agent API</b> — bạn không cần biết cú pháp kỹ thuật nào.</p>
    <ol style="line-height:1.65">
      <li>Admin đặt biến <b>AgentApiKey</b> (một chuỗi bí mật tự chọn) trong Render → Environment.</li>
      <li>Bạn sao chép đoạn hướng dẫn dưới đây, dán vào agent của bạn kèm khoá và mô tả việc muốn làm.</li>
      <li>Agent tạo <b>bản nháp</b>; bạn mở lên kiểm tra rồi bấm Xuất bản. Workflow do agent tạo
        có nhãn <span class="agent-badge">${icon('bot', 13)} Agent tạo</span> trong “Workflow của tôi”.</li>
    </ol>
    <p class="muted">Địa chỉ Agent API: <code>${esc(base)}/api/agent/manifest</code></p>
    <code class="agent-prompt" id="agentPrompt">${esc(prompt)}</code>
    <button class="btn secondary small" id="copyAgentPrompt">${icon('copy', 14)} Sao chép hướng dẫn cho agent</button>`;
  $('copyAgentPrompt').addEventListener('click', async () => {
    try { await navigator.clipboard.writeText(prompt); toast('Đã sao chép — dán vào agent của bạn nhé.'); }
    catch { toast('Không sao chép tự động được — hãy bôi đen đoạn hướng dẫn và copy tay.'); }
  });
}
async function buildWithAi() {
  const prompt = $('aiPrompt').value.trim();
  if (!prompt) { toast('Hãy mô tả workflow bạn muốn bằng một hai câu.'); return; }
  $('aiBuildBtn').disabled = true;
  $('aiBuildBtn').textContent = 'AI đang dựng…';
  try {
    const result = await api('/api/studio/ai/build-workflow',
      {method:'POST', body: JSON.stringify({prompt})});
    if (!result.configured) { openAiModal(); return; }
    if (!result.graph) throw new Error(result.error || 'AI không dựng được workflow.');
    $('aiModal').hidden = true;
    switchTab('workflow');
    graph = result.graph;
    templateType = graph.metadata?.templateType || 'automation';
    currentDescription = result.description || '';
    lastSavedWorkflow = null;
    selectedNodeId = null; selectedEdgeIdx = -1;
    simResult = null; genericResult = null; campaignResult = null; undoStack = [];
    $('wfName').value = result.name || 'Workflow AI dựng';
    $('publishInfo').hidden = true;
    const banner = $('aiBanner');
    banner.innerHTML = `<strong>${icon('sparkles', 15)} AI đã dựng bản nháp — kiểm tra rồi Lưu/Xuất bản.</strong>
      ${result.explanation ? `<br/>${esc(result.explanation)}` : ''}
      ${(result.errors || []).length
        ? `<br/>Còn ${result.errors.length} chỗ cần sửa: ${result.errors.map(e => esc(e.message)).join(' ')}` : ''}`;
    banner.hidden = false;
    renderSimPanel();
    refreshWorkflow();
    fitToView();
    toast('AI dựng xong bản nháp. Kiểm tra từng bước rồi bấm Lưu nháp hoặc Xuất bản.');
    document.querySelector('.studio-grid')?.scrollIntoView({behavior:'smooth', block:'start'});
  } catch (e) {
    toast('AI chưa dựng được: ' + e.message);
  } finally {
    $('aiBuildBtn').disabled = false;
    $('aiBuildBtn').textContent = 'AI dựng workflow';
  }
}

/* ───────────────────────── Navigation / demo / init ───────────────────────── */
function switchTab(name) {
  document.querySelectorAll('.tab').forEach(t => t.classList.toggle('active', t.dataset.tab === name));
  document.querySelectorAll('.tab-panel').forEach(p =>
    p.classList.toggle('active', p.id === 'tab-' + name));
  if (name === 'outbox') loadOutbox();
  if (name === 'runs') loadRuns();
  if (name === 'logs') loadLogs();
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
  else if (demo === 'automation') {
    switchTab('workflow');
    await loadTemplate('automation', 'Automation: webhook → gọi API');
    toast('Đây là mẫu automation. Bấm Xuất bản để nhận địa chỉ webhook, rồi Gửi thử dữ liệu mẫu.');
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
  $('zoomFit')?.addEventListener('click', fitToView);
  $('wfUndo').addEventListener('click', () => {
    const prev = undoStack.pop();
    if (!prev) { toast('Chưa có thay đổi nào để hoàn tác.'); return; }
    graph = JSON.parse(prev);
    refreshWorkflow(); toast('Đã hoàn tác.');
  });
  $('wfReset').addEventListener('click', () => loadTemplate(templateType));
  $('wfSaveDraft').addEventListener('click', () => saveWorkflow('draft'));
  $('wfPublish').addEventListener('click', () => saveWorkflow('published'));
  $('wfSaved').addEventListener('change', e => {
    if (e.target.value) openSavedWorkflow(Number(e.target.value));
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
    if (e.key === 'Escape' && connectState) { connectState = null; renderCanvas(); toast('Đã huỷ nối.'); }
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
  $('runsRefresh').addEventListener('click', () => loadRuns());
  $('logsRefresh').addEventListener('click', loadLogs);
  $('logLevel').addEventListener('change', loadLogs);
  $('logSearch').addEventListener('input', debounce(loadLogs, 350));
  $('logAuto').addEventListener('change', e => {
    clearInterval(logAutoTimer);
    if (e.target.checked) logAutoTimer = setInterval(loadLogs, 5000);
  });
  $('paletteSearch').addEventListener('input', e => {
    paletteFilter = e.target.value;
    renderPalette();
  });
  $('heroCreate').addEventListener('click', openWizard);
  $('wfCreateNew').addEventListener('click', openWizard);
  $('heroAi').addEventListener('click', openAiModal);
  $('wfAiBuild').addEventListener('click', openAiModal);
  $('wizardClose').addEventListener('click', closeWizard);
  $('wizardBack').addEventListener('click', () => {
    if (wizardState.step > 1) { wizardState.step--; renderWizardStep(); }
  });
  $('wizardNext').addEventListener('click', () => {
    if (wizardState.step < 3) { wizardState.step++; renderWizardStep(); }
    else finishWizard();
  });
  $('wizardSkip').addEventListener('click', () => {
    wizardState.startFrom = 'blank';
    finishWizard();
  });
  $('aiClose').addEventListener('click', () => { $('aiModal').hidden = true; });
  $('aiBuildBtn').addEventListener('click', buildWithAi);
  document.querySelectorAll('[data-ai-example]').forEach(b =>
    b.addEventListener('click', () => { $('aiPrompt').value = b.dataset.aiExample; }));

  // License badge (sanitized status only)
  try {
    const lic = await api('/api/license/status');
    $('licenseBadge').textContent = lic.tier === 'Free'
      ? 'License: Free (OSS)'
      : `License: ${lic.tier}${lic.valid ? '' : ' (không hợp lệ)'}`;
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
  loadSavedWorkflows(); loadSavedPdfTemplates(); loadData(); loadOutbox(); loadMyWorkflows();
  const deepLinkId = new URLSearchParams(location.search).get('workflow');
  if (deepLinkId) {
    try { await openSavedWorkflow(Number(deepLinkId)); }
    catch { toast('Không mở được workflow từ liên kết — có thể đã bị xoá.'); }
  }
}
document.addEventListener('DOMContentLoaded', () => init().catch(e => toast('Lỗi khởi tạo: ' + e.message)));
