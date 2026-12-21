/* Muonroi Studio — Workflow domain data + pure helpers (host side).
   The canvas/palette/properties UI itself is the OSS Web Components
   (@muonroi/ui-engine-components, wired in workflow-editor.js); this module
   keeps what only the host knows: built-in node definitions (pricing/generic
   palette flags, icons, friendly defaults), the merged UI contract handed to
   the components, Vietnamese sentence summaries, client validation, and the
   small form helpers other tabs (data/PDF/simulation/wizard) still use. */
import { loadContract } from '@muonroi/ui-engine-contract';
import { S } from './state.js';
import { esc, money } from './util.js';

/* ───────────────────────── Node definitions ───────────────────────── */
export const NODE_DEFS = {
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
export const LOCKED_TYPES = new Set(['cart','stock','generatedDiscount','final']);
export const OPERATORS = [['eq','bằng'],['ne','khác'],['gt','lớn hơn'],['gte','lớn hơn hoặc bằng'],
  ['lt','nhỏ hơn'],['lte','nhỏ hơn hoặc bằng'],['contains','chứa chữ'],['in','thuộc danh sách'],
  ['isEmpty','đang trống'],['notEmpty','không trống']];
export const TRIGGER_TYPES = new Set(['trigger', 'webhook-trigger', 'schedule-trigger', 'cart']);
export const BRANCH_TYPES = new Set(['condition', 'segment']);
export const NO_OUTPUT_TYPES = new Set(['end', 'pdfOutput']);

/* Built-in config-field metadata. Mirrors the BE NodeCatalog contract so the
   components still render palette/ports/forms when /api/ui/contract cannot
   be loaded, and supplies host-only fields the contract does not declare
   (trigger.schedule). When the contract loads it wins field-by-field; these
   only fill gaps. */
const F = (key, label, type = 'string', def = '', options = [], required = false) =>
  ({key, label:{vi:label}, type, default:def, options, required});
export const CONFIG_FIELDS = {
  trigger: [F('triggerKind','Khi nào chạy?','string','crud',['crud','manual','schedule','webhook'],true),
    F('entity','Loại dữ liệu','string','products',['products','customers','orders','promotions']),
    F('operation','Thao tác','string','Create',['Create','Update','Delete']),
    F('timing','Thời điểm','string','Before',['Before','After']),
    F('schedule','Lịch chạy (campaign)','string','Chạy thủ công')],
  'webhook-trigger': [F('secret','Khoá bí mật (tuỳ chọn)')],
  'schedule-trigger': [F('scheduleKind','Chạy khi nào?','string','daily',
      ['everyMinutes','hourly','daily','weekly'],true),
    F('everyMinutes','Mỗi bao nhiêu phút?','number',30), F('time','Lúc mấy giờ? (giờ Việt Nam)','string','09:00'),
    F('weekday','Vào thứ mấy?','number',1), F('cron','Cron','string','0 9 * * *',[],true),
    F('timezone','Múi giờ','string','Asia/Bangkok')],
  condition: [F('field','Trường dữ liệu','string','tier',[],true),
    F('operator','So sánh','string','eq',OPERATORS.map(o => o[0]),true), F('value','Giá trị','string','vip')],
  segment: [F('field','Trường dữ liệu','string','tier',[],true),
    F('operator','So sánh','string','eq',OPERATORS.map(o => o[0]),true), F('value','Giá trị','string','vip')],
  validation: [F('field','Trường dữ liệu','string','price',[],true),
    F('operator','So sánh','string','lte',OPERATORS.map(o => o[0]),true),
    F('value','Giá trị','string','0'), F('message','Thông báo khi chặn','string','Giá phải lớn hơn 0.')],
  setField: [F('field','Trường cần đặt','string','price',[],true),
    F('formula','Công thức','string','price * 1.05',[],true)],
  decisionTable: [F('tableId','Bảng quyết định','string','discount-pricing',
    ['discount-pricing','shipping-pricing','tax-pricing'])],
  discount: [F('percent','Giảm (%)','number',15), F('assumedBasket','Giỏ hàng giả định để ước tính','number',200)],
  'http-request': [F('method','Cách gọi','string','GET',['GET','POST','PUT','DELETE'],true),
    F('url','Địa chỉ API (URL)','string','https://example.com/',[],true),
    F('headers','Header (mỗi dòng một cái)'), F('body','Nội dung gửi đi (JSON)'),
    F('timeoutSeconds','Chờ tối đa (giây)','number',15), F('retry','Thử lại khi lỗi (lần)','number',1),
    F('continueOnError','Tiếp tục chạy các bước sau nếu gọi API lỗi','boolean',true)],
  approval: [F('message','Nội dung yêu cầu duyệt','string','Đơn cần duyệt')],
  createCoupon: [F('code','Mã coupon','string','STUDIO10'), F('percent','Giảm (%)','number',10),
    F('maxDiscount','Giảm tối đa','number',100)],
  notification: [F('channel','Kênh','string','email',['email','sms','zalo']),
    F('message','Nội dung','string','Xin chào {name}!')],
  generatePdf: [F('documentType','Loại PDF','string','invoice',['invoice','quotation','decision-report'])],
  pdfOutput: [F('documentType','Loại PDF','string','invoice',['invoice','quotation','decision-report'])],
  tier: [F('tierOverride','Coi khách như hạng')],
  coupon: [F('code','Mã coupon','string','WELCOME10')],
  customDiscount: [F('mode','Kiểu giảm','string','percent',['percent','fixed']),
    F('value','Mức giảm','number',10), F('minSubtotal','Đơn tối thiểu','number',0),
    F('requiredTier','Chỉ hạng khách')],
  shipping: [F('mode','Cách tính','string','threshold',['threshold','flat']),
    F('freeShippingThreshold','Miễn phí khi đơn từ','number',300), F('flatFee','Phí cố định','number',0)],
  tax: [F('taxRatePercent','Thuế suất % (để trống = theo quốc gia)','number',null)],
  risk: [F('reviewThreshold','Ngưỡng điểm cần duyệt (để trống = của shop)','number',null)]
};

function portsFor(type) {
  const inputs = TRIGGER_TYPES.has(type) ? [] : [{kind:'in', label:{vi:'Đầu vào', en:'Input'}}];
  const outputs = NO_OUTPUT_TYPES.has(type) ? []
    : BRANCH_TYPES.has(type)
      ? [{kind:'true', label:{vi:'Đúng', en:'True'}}, {kind:'false', label:{vi:'Sai', en:'False'}}]
      : [{kind:'dependsOn', label:{vi:'Tiếp theo', en:'Next'}}];
  return {inputs, outputs};
}
function builtInDef(type) {
  const def = NODE_DEFS[type];
  return {type, icon:def.icon, label:{vi:def.label}, group:{vi:def.group},
    description:{vi:def.desc}, ports:portsFor(type), config:CONFIG_FIELDS[type] || []};
}

/* ── Merged contract handed to the Web Components ────────────────────────
   BE contract (GET /api/ui/contract via @muonroi/ui-engine-contract) is the
   source of truth for labels/groups/descriptions/ports/config; the host
   overlays icons (the BE payload has none), host-only config fields, and
   any built-in type the payload is missing, so palette/canvas/panel always
   see all 26 types. A BE-only new type is registered in NODE_DEFS too, so
   sentences/wizard/palette filtering pick it up with no FE release. */
let contract = {contractVersion:'built-in', nodes:Object.keys(NODE_DEFS).map(builtInDef)};
export function mergedContract() { return contract; }
export function contractDef(type) { return contract.nodes.find(n => n.type === type); }

export async function loadUiContract() {
  try {
    const {contract: be} = await loadContract(location.origin + '/api/ui/contract');
    const nodes = (be.nodes || []).map(node => {
      const local = NODE_DEFS[node.type] ||=
        {icon:'file', label:node.label?.vi || node.type, group:node.group?.vi || 'Hành động',
         desc:node.description?.vi || '', generic:true, pricing:true};
      if (node.label?.vi) local.label = node.label.vi;
      if (node.group?.vi) local.group = node.group.vi;
      if (node.description?.vi) local.desc = node.description.vi;
      const keys = new Set((node.config || []).map(f => f.key));
      const extra = (CONFIG_FIELDS[node.type] || []).filter(f => !keys.has(f.key));
      return {...node, icon:node.icon || local.icon, config:[...(node.config || []), ...extra]};
    });
    const seen = new Set(nodes.map(n => n.type));
    for (const type of Object.keys(NODE_DEFS)) if (!seen.has(type)) nodes.push(builtInDef(type));
    contract = {...be, nodes};
    window.__muonroiContractVersion = be.contractVersion;
  } catch { /* offline/old server: built-in contract above stays authoritative */ }
  return contract;
}

/* Palette/wizard type filtering: pricing template shows pricing steps,
   every other template shows generic steps (contract-only types: both). */
export function visibleTypes() {
  const pricing = S.templateType === 'pricing';
  return Object.entries(NODE_DEFS)
    .filter(([, d]) => pricing ? d.pricing : d.generic).map(([type]) => type);
}

/* ───────────────────────── Graph helpers ───────────────────────── */
export const cart = {tenantId:'default', tier:'vip', unitPrice:600, quantity:1, stock:5,
  coupon:'WELCOME10', region:'VN-HCM', loyaltyYears:6, customerName:'An Nguyen'};

export function snapshot() {
  if (!S.graph) return;
  S.undoStack.push(JSON.stringify(S.graph));
  if (S.undoStack.length > 40) S.undoStack.shift();
}
export function nodeById(id) { return S.graph?.nodes.find(n => n.id === id); }
export function uid(prefix) { return prefix + '-' + Math.random().toString(36).slice(2, 8); }

/* Default config for a newly added node: friendly built-ins, overridden by
   contract defaults (BE NodeCatalog); built-in-only keys (trigger.schedule)
   survive as fallbacks. The canvas creates nodes from contract defaults, so
   the editor post-processes new nodes with this. */
export function defaultConfig(type) {
  const builtIn = {
    trigger:{triggerKind: S.templateType === 'campaign' ? 'schedule' : 'crud', entity:'products', operation:'Create', timing:'Before', schedule:'Chạy thủ công'},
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
  const config = {...builtIn};
  for (const field of contractDef(type)?.config || [])
    if ('default' in field && field.default !== undefined) config[field.key] = field.default;
  return config;
}

export function sentenceFor(node) {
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

export const WEEKDAYS_VI = ['Chủ nhật','thứ 2','thứ 3','thứ 4','thứ 5','thứ 6','thứ 7'];
export function scheduleDescribe(c) {
  if (c.scheduleKind === 'everyMinutes') return `mỗi ${c.everyMinutes || 30} phút`;
  if (c.scheduleKind === 'hourly') return `mỗi giờ vào phút thứ ${String(c.time || '09:00').split(':')[1] || '00'}`;
  if (c.scheduleKind === 'weekly') return `hằng tuần ${WEEKDAYS_VI[Number(c.weekday ?? 1)]} lúc ${c.time || '09:00'}`;
  return `hằng ngày lúc ${c.time || '09:00'}`;
}
export function cronFromChoices(c) {
  const [h, m] = String(c.time || '09:00').split(':').map(Number);
  if (c.scheduleKind === 'everyMinutes') return `*/${Math.min(59, Math.max(1, Number(c.everyMinutes) || 30))} * * * *`;
  if (c.scheduleKind === 'hourly') return `${m || 0} * * * *`;
  if (c.scheduleKind === 'weekly') return `${m || 0} ${h || 0} * * ${Number(c.weekday ?? 1)}`;
  return `${m || 0} ${h || 0} * * *`;
}
export function nextRunPreview(c) {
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

export function topoOrder(g) {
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

/* Client-side validation (pure: returns issues; the editor renders the list
   and paints canvas nodeIssues). Messages guide non-technical users. */
export function validateClient() {
  const issues = [];
  if (!S.graph) return issues;
  const ids = new Set(S.graph.nodes.map(n => n.id));
  const out = new Map(S.graph.nodes.map(n => [n.id, []]));
  for (const e of S.graph.edges) if (out.has(e.from) && ids.has(e.to)) out.get(e.from).push(e.to);
  const state = new Map(); let cycleNode = null;
  const dfs = id => {
    state.set(id, 1);
    for (const to of out.get(id) || []) {
      if (state.get(to) === 1) { cycleNode = to; return true; }
      if (!state.get(to) && dfs(to)) return true;
    }
    state.set(id, 2); return false;
  };
  for (const n of S.graph.nodes) if (!state.get(n.id) && dfs(n.id)) break;
  if (cycleNode) issues.push({level:'error', nodeId:cycleNode,
    message:`Quy trình có vòng lặp quanh bước “${nodeById(cycleNode)?.label}”. Hãy bấm vào một đường nối trong vòng và xoá nó.`});
  if (S.templateType === 'pricing' && !S.graph.nodes.some(n => n.type === 'final'))
    issues.push({level:'error', message:'Thiếu bước Tổng kết. Hãy kéo bước “Tổng kết” từ cột trái vào và nối vào cuối quy trình.'});
  const start = S.graph.nodes.find(n =>
    ['cart','trigger','webhook-trigger','schedule-trigger'].includes(n.type));
  if (!start && S.templateType !== 'pricing')
    issues.push({level:'warning',
      message:'Quy trình chưa có bước bắt đầu. Hãy kéo một bước trong nhóm “Bắt đầu” (webhook, theo lịch, dữ liệu thay đổi) vào đầu quy trình.'});
  for (const n of S.graph.nodes) {
    const c = n.config || {};
    if (n.type === 'http-request' && !String(c.url || '').trim())
      issues.push({level:'error', nodeId:n.id,
        message:`Bước “${n.label}” chưa có địa chỉ URL. Bấm vào bước này và nhập URL của API cần gọi.`});
    if (BRANCH_TYPES.has(n.type)) {
      const kinds = new Set(S.graph.edges.filter(e => e.from === n.id).map(e => e.kind));
      const missing = [!kinds.has('true') && 'Đúng', !kinds.has('false') && 'Sai'].filter(Boolean);
      if (missing.length)
        issues.push({level:'warning', nodeId:n.id,
          message:`Bước “${n.label}” chưa nối nhánh ${missing.join(' và ')}. ` +
            `Kéo từ cổng ${missing.join('/')} ở cạnh phải của bước tới bước tiếp theo.`});
    }
  }
  if (start && S.graph.nodes.length > 1) {
    const seen = new Set([start.id]); const queue = [start.id];
    while (queue.length) for (const to of out.get(queue.shift()) || [])
      if (!seen.has(to)) { seen.add(to); queue.push(to); }
    for (const n of S.graph.nodes) if (!seen.has(n.id))
      issues.push({level:'warning', nodeId:n.id,
        message:`Bước “${n.label}” chưa được nối vào quy trình nên chưa có tác dụng. Kéo từ cổng tròn cạnh phải của bước trước tới bước này để nối.`});
  }
  return issues;
}

/* ── Facts / entity fields / small form helpers (shared with other tabs) ── */
export function entityFields(entity) {
  const schema = S.schemas.find(s => s.entity === entity);
  return schema ? schema.fields : [];
}
export const COMMON_FACTS = [
  {name:'name',label:'Tên'},{name:'email',label:'Email'},{name:'total',label:'Tổng tiền'},
  {name:'amount',label:'Số tiền'},{name:'status',label:'Trạng thái'},{name:'tier',label:'Hạng khách'},
  {name:'price',label:'Giá'},{name:'httpStatus',label:'Mã HTTP trả về'},
  {name:'scheduledAt',label:'Thời điểm chạy lịch'}];
export function availableFacts() {
  const names = new Map(COMMON_FACTS.map(f => [f.name, f.label]));
  for (const f of S.sampleFacts) if (f.key.trim()) names.set(f.key.trim(), f.key.trim());
  return [...names.entries()].map(([name, label]) => ({name, label}));
}
/* Options for a condition/setField "field" picker, as panel fieldOptions. */
export function fieldOptionList(selected) {
  const trigger = S.graph?.nodes.find(n => n.type === 'trigger');
  const entity = trigger?.config?.entity || 'products';
  const fields = S.templateType === 'campaign' ? entityFields('customers')
    : S.templateType === 'crud' ? entityFields(entity)
    : S.templateType === 'pricing'
      ? [{name:'tier',label:'Hạng khách'},{name:'subtotal',label:'Tạm tính'},{name:'region',label:'Khu vực'}]
      : [...availableFacts()];
  const names = new Set(fields.map(f => f.name));
  if (selected && !names.has(selected)) fields.push({name:selected, label:selected});
  return fields.map(f => ({value:f.name, label:`${f.label} (${f.name})`}));
}
export function fieldHtml(label, inner, hint) {
  return `<div class="field"><label>${esc(label)}</label>${inner}${hint ? `<div class="hint">${esc(hint)}</div>` : ''}</div>`;
}
export function selectInput(key, value, options) {
  return `<select data-config="${key}">${options.map(([v, l]) =>
    `<option value="${esc(v)}" ${String(value ?? '') === String(v) ? 'selected' : ''}>${esc(l)}</option>`).join('')}</select>`;
}
