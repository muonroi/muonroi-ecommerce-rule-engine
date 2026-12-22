/* Muonroi Studio — Workflow domain data + pure helpers (host side).
   The canvas/palette/properties UI itself is the OSS Web Components
   (@muonroi/ui-engine-components, wired in workflow-editor.js); this module
   keeps what only the host knows: built-in node definitions (pricing/generic
   palette flags, icons, friendly defaults), the merged UI contract handed to
   the components, Vietnamese sentence summaries, client validation, and the
   small form helpers other tabs (data/PDF/simulation/wizard) still use. */
import { loadContract } from '@muonroi/ui-engine-contract';
import { cycleAdjacency, findCycleNode } from './graph-cycle.js';
import { S } from './state.js';
import { esc, fmtDateTime, money, planLabel } from './util.js';

/* ───────────────────────── Node definitions ───────────────────────── */
export const NODE_DEFS = {
  trigger:      {icon:'play', label:'Bắt đầu / Kích hoạt', group:'Bắt đầu', desc:'Khi dữ liệu thay đổi hoặc chạy tay', generic:true},
  'webhook-trigger': {icon:'link', label:'Đơn/dữ liệu mới hoặc webhook', group:'Bắt đầu', desc:'Đơn mới trong Dữ liệu, webhook từ hệ thống khác, hoặc cả hai', generic:true},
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
  notification: {icon:'bell', label:'Gửi thông báo', group:'Hành động', desc:'Gửi thật qua Gmail (SMTP)/Slack/Telegram/Zalo OA khi có khoá ở Kết nối & khoá, chưa có thì ghi hộp thư đi', generic:true},
  generatePdf:  {icon:'file', label:'Tạo PDF', group:'Hành động', desc:'Xếp hàng tạo PDF vào hộp thư đi', generic:true},
  loop:         {icon:'repeat', label:'Lặp qua danh sách', group:'Luồng nâng cao', desc:'Lặp từng mục, gom kết quả', generic:true},
  merge:        {icon:'merge', label:'Gộp nhánh (chờ hội tụ)', group:'Luồng nâng cao', desc:'Chờ các nhánh xong rồi gộp dữ liệu', generic:true},
  subWorkflow:  {icon:'layers', label:'Gọi quy trình con', group:'Luồng nâng cao', desc:'Chạy quy trình đã xuất bản khác như một bước', generic:true},
  code:         {icon:'bot', label:'Mã JavaScript', group:'Luồng nâng cao', desc:'Biểu thức JavaScript chạy trong vùng cách ly an toàn (sandbox), rẽ nhánh Đúng/Sai', generic:true},
  feel:         {icon:'branch', label:'Điều kiện nâng cao', group:'Luồng nâng cao', desc:'Viết điều kiện dạng total >= 100 (chuẩn FEEL/DMN), rẽ nhánh Đúng/Sai', generic:true},
  liquid:       {icon:'note', label:'Mẫu văn bản', group:'Xử lý dữ liệu', desc:'Dựng văn bản từ mẫu chứa dữ liệu, vd Xin chào {{ name }} (cú pháp Liquid)', generic:true},
  cepCheck:     {icon:'shield', label:'Chống lạm dụng', group:'Kiểm tra & rẽ nhánh', desc:'Cảnh báo khi khách thử coupon/đặt đơn quá nhanh trong ít phút (theo dõi hành vi theo thời gian)', generic:true},
  end:          {icon:'flag', label:'Kết thúc', group:'Bắt đầu', desc:'Điểm kết thúc quy trình', generic:true}
};
export const LOCKED_TYPES = new Set(['cart','stock','generatedDiscount','final']);
/* Operator values are codes (eq/gte/…); labels are always friendly
   Vietnamese so a combobox never shows the raw code. The BE contract also
   carries vi/en option labels — this override mirrors them for the
   built-in fallback contract. */
export const OPERATORS = [['eq','Bằng'],['ne','Khác'],['gt','Lớn hơn'],['gte','Lớn hơn hoặc bằng'],
  ['lt','Nhỏ hơn'],['lte','Nhỏ hơn hoặc bằng'],['contains','Chứa'],['in','Nằm trong danh sách'],
  ['isEmpty','Trống'],['notEmpty','Không trống']];
export const TRIGGER_TYPES = new Set(['trigger', 'webhook-trigger', 'schedule-trigger', 'cart']);
export const BRANCH_TYPES = new Set(['condition', 'segment', 'code', 'feel', 'cepCheck']);
export const NO_OUTPUT_TYPES = new Set(['end', 'pdfOutput']);

/* Built-in config-field metadata. Mirrors the BE NodeCatalog contract so the
   components still render palette/ports/forms when /api/ui/contract cannot
   be loaded, and supplies host-only fields the contract does not declare
   (trigger.schedule). When the contract loads it wins field-by-field; these
   only fill gaps. */
const F = (key, label, type = 'string', def = '', options = [], required = false, extra = {}) =>
  ({key, label:{vi:label}, type, default:def, options, required, ...extra});
export const CONFIG_FIELDS = {
  trigger: [F('triggerKind','Khi nào chạy?','string','crud',['crud','manual','schedule','webhook'],true),
    F('entity','Loại dữ liệu','string','products',['products','customers','orders','promotions']),
    F('operation','Thao tác','string','Create',['Create','Update','Delete']),
    F('timing','Thời điểm','string','Before',['Before','After']),
    F('schedule','Lịch chạy (campaign)','string','Chạy thủ công')],
  'webhook-trigger': [F('triggerSource','Nguồn kích hoạt','string','webhook',['data','webhook','both'],true),
    F('dataEntity','Loại dữ liệu kích hoạt','string','orders',['orders','products','customers']),
    F('secret','Khoá bí mật webhook (tuỳ chọn)','string','',[],false,{secret:true})],
  'schedule-trigger': [F('scheduleKind','Chạy khi nào?','string','daily',
      ['everyMinutes','hourly','daily','weekly'],true),
    F('everyMinutes','Mỗi bao nhiêu phút?','number',30), F('time','Lúc mấy giờ? (giờ Việt Nam)','string','09:00'),
    F('weekday','Vào thứ mấy?','number',1), F('cron','Cron','string','0 9 * * *',[],true),
    F('timezone','Múi giờ','string','Asia/Ho_Chi_Minh')],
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
      ['discount-pricing','shipping-pricing','tax-pricing','promotion-stacking','risk-flags','shipping-priority','coupon-unique']),
    F('inputMapping','Ghép cột với dữ liệu (mỗi dòng: cotBang=truongDuLieu)'),
    F('hitPolicy','Khi nhiều dòng khớp','string','',
      ['','First','Unique','Collect','Priority','OutputOrder','CollectSum','CollectMin','CollectMax','CollectCount'])],
  code: [F('expression','Biểu thức JavaScript','string','total > 100',[],true),
    F('outputFields','Trường ghi thêm khi Đúng (mỗi dòng: tenTruong=bieuThuc)')],
  feel: [F('expression','Biểu thức điều kiện','string','total >= 100',[],true),
    F('outputFields','Trường ghi thêm khi Đúng (mỗi dòng: tenTruong=giaTri)')],
  liquid: [F('template','Mẫu văn bản','string','Xin chào {{ name }}',[],true),
    F('outputField','Trường chứa kết quả','string','liquidOutput')],
  cepCheck: [F('cepKind','Hành vi theo dõi','string','coupon',['coupon','order'],true),
    F('customerField','Trường mã khách','string','customerId')],
  discount: [F('percent','Giảm (%)','number',15), F('assumedBasket','Giỏ hàng giả định để ước tính (₫)','number',500000)],
  'http-request': [F('credentialId','Khoá kết nối (header API)'),
    F('method','Cách gọi','string','GET',['GET','POST','PUT','DELETE'],true),
    F('url','Địa chỉ API (URL)','string','https://example.com/',[],true),
    F('headers','Header (mỗi dòng một cái)'), F('body','Nội dung gửi đi (JSON)'),
    F('timeoutSeconds','Chờ tối đa (giây)','number',15), F('retry','Thử lại khi lỗi (lần)','number',1),
    F('continueOnError','Tiếp tục chạy các bước sau nếu gọi API lỗi','boolean',true)],
  approval: [F('message','Nội dung yêu cầu duyệt','string','Đơn cần duyệt')],
  createCoupon: [F('code','Mã coupon','string','STUDIO10'), F('percent','Giảm (%)','number',10),
    F('maxDiscount','Giảm tối đa (₫)','number',100000)],
  notification: [F('channel','Kênh gửi','string','email',['email','slack','telegram','zalo','sms']),
    F('smtpCredentialId','Khoá Gmail (SMTP)'), F('slackCredentialId','Khoá Slack webhook'),
    F('to','Email người nhận'), F('subject','Tiêu đề email','string','Thông báo từ Muonroi Studio'),
    F('message','Nội dung','string','Xin chào {name}!')],
  generatePdf: [F('templateId','Mẫu PDF đã lưu'),
    F('documentType','Loại PDF','string','invoice',['invoice','quotation','decision-report'])],
  pdfOutput: [F('templateId','Mẫu PDF đã lưu'),
    F('documentType','Loại PDF','string','invoice',['invoice','quotation','decision-report'])],
  tier: [F('tierOverride','Coi khách như hạng')],
  coupon: [F('code','Mã coupon','string','WELCOME10')],
  customDiscount: [F('mode','Kiểu giảm','string','percent',['percent','fixed']),
    F('value','Mức giảm','number',10), F('minSubtotal','Đơn tối thiểu','number',0),
    F('requiredTier','Chỉ hạng khách')],
  shipping: [F('mode','Cách tính','string','threshold',['threshold','flat']),
    F('freeShippingThreshold','Miễn phí khi đơn từ (₫)','number',300000), F('flatFee','Phí cố định (₫)','number',0)],
  tax: [F('taxRatePercent','Thuế suất % (để trống = theo quốc gia)','number',null)],
  risk: [F('reviewThreshold','Ngưỡng điểm cần duyệt (để trống = của shop)','number',null)],
  loop: [F('sourceFact','Danh sách sẽ lặp','string','items',[],true),
    F('itemFact','Dữ liệu mục hiện tại','string','item'), F('indexFact','Số thứ tự vòng','string','index'),
    F('collectFact','Trường gom kết quả'), F('resultFact','Danh sách kết quả','string','loopResults'),
    F('maxIterations','Số vòng tối đa','number',50),
    F('onItemError','Khi một mục lỗi','string','stop',['stop','continue'])],
  merge: [F('mergePolicy','Cách gộp dữ liệu','string','lastWins',['lastWins','firstWins']),
    F('onBranchError','Khi một nhánh lỗi','string','continue',['continue','fail'])],
  subWorkflow: [F('workflowId','Quy trình con','string','',[],true),
    F('inputMapping','Ghép dữ liệu đưa vào (mỗi dòng: tenCon=tenHienTai)'),
    F('outputMapping','Ghép kết quả lấy về (mỗi dòng: tenHienTai=tenCon)'),
    F('onChildError','Khi quy trình con lỗi','string','stop',['stop','continue'])]
};

function portsFor(type) {
  const inputs = TRIGGER_TYPES.has(type) ? [] : [{kind:'in', label:{vi:'Đầu vào', en:'Input'}}];
  const outputs = NO_OUTPUT_TYPES.has(type) ? []
    : type === 'loop'
      ? [{kind:'each', label:{vi:'Mỗi mục', en:'Each item'}}, {kind:'done', label:{vi:'Xong vòng lặp', en:'After loop'}}]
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
const FRIENDLY_NODE_TEXT = {
  feel: {label: NODE_DEFS.feel.label, desc: NODE_DEFS.feel.desc},
  liquid: {label: NODE_DEFS.liquid.label, desc: NODE_DEFS.liquid.desc},
  cepCheck: {label: NODE_DEFS.cepCheck.label, desc: NODE_DEFS.cepCheck.desc},
  code: {label: NODE_DEFS.code.label, desc: NODE_DEFS.code.desc}
};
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
      // Nhãn thân thiện cho bước nâng cao thắng nhãn kỹ thuật từ máy chủ
      // (FEEL/Liquid/CEP chỉ còn trong mô tả giải thích một dòng).
      const friendly = FRIENDLY_NODE_TEXT[node.type];
      if (friendly) Object.assign(local, friendly);
      const keys = new Set((node.config || []).map(f => f.key));
      const extra = (CONFIG_FIELDS[node.type] || []).filter(f => !keys.has(f.key));
      return {...node, icon:node.icon || local.icon,
        label:{...(node.label || {}), vi:local.label},
        description:{...(node.description || {}), vi:local.desc},
        config:[...(node.config || []), ...extra]};
    });
    const seen = new Set(nodes.map(n => n.type));
    for (const type of Object.keys(NODE_DEFS)) if (!seen.has(type)) nodes.push(builtInDef(type));
    contract = {...be, nodes};
    window.__muonroiContractVersion = be.contractVersion;
  } catch (e) {
    // Offline/old server: built-in contract stays authoritative — but never
    // silently: a contract validation failure here once hid secret masking.
    console.warn('Không tải được contract từ máy chủ, dùng contract tích hợp sẵn.', e);
  }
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
/* Mặc định khách Thường, không coupon/thân thiết (P4-B): mở chạy thử là
   thấy đúng khoản giảm của quy trình đang sửa, không bị giảm chồng VIP
   + coupon + thân thiết làm khó hiểu. Muốn xem giảm chồng thì bấm chip
   preset VIP ở panel chạy thử. */
export const cart = {tenantId:'default', tier:'standard', unitPrice:600000, quantity:1, stock:5,
  coupon:'', region:'VN-HCM', loyaltyYears:0, customerName:'Khách mẫu'};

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
    decisionTable:{tableId:'discount-pricing', inputMapping:'', hitPolicy:''},
    code:{expression:'total > 100', outputFields:''},
    feel:{expression:'total >= 100', outputFields:''},
    liquid:{template:'Xin chào {{ name }}, tổng đơn {{ total }}.', outputField:'liquidOutput'},
    cepCheck:{cepKind:'coupon', customerField:'customerId'},
    coupon:{code:'WELCOME10'}, customDiscount:{mode:'percent', value:10, minSubtotal:0, requiredTier:''},
    shipping:{mode:'threshold', freeShippingThreshold:300000, flatFee:0},
    tax:{taxRatePercent:null}, risk:{reviewThreshold:null}, tier:{tierOverride:''},
    discount:{percent:15, assumedBasket:500000}, createCoupon:{code:'STUDIO10', percent:10, maxDiscount:100000},
    approval:{message:'Đơn cần duyệt'},
    notification:{channel:'email', smtpCredentialId:'', slackCredentialId:'', to:'',
      subject:'Thông báo từ Muonroi Studio', message:'Xin chào {name}!'},
    generatePdf:{templateId:'', documentType:'invoice'}, pdfOutput:{templateId:'', documentType:'invoice'},
    'webhook-trigger':{triggerSource:'webhook', dataEntity:'orders', secret:''},
    'schedule-trigger':{scheduleKind:'daily', time:'09:00', everyMinutes:30, weekday:1,
      cron:'0 9 * * *', timezone:'Asia/Ho_Chi_Minh'},
    loop:{sourceFact:'items', itemFact:'item', indexFact:'index', collectFact:'', resultFact:'loopResults',
      maxIterations:50, onItemError:'stop'},
    merge:{mergePolicy:'lastWins', onBranchError:'continue'},
    subWorkflow:{workflowId:'', inputMapping:'', outputMapping:'', onChildError:'stop'},
    'http-request':{credentialId:'', method:'GET', url:'https://example.com/', headers:'', body:'',
      timeoutSeconds:15, retry:1, continueOnError:true}
  }[type] || {};
  const config = {...builtIn};
  for (const field of contractDef(type)?.config || [])
    if ('default' in field && field.default !== undefined) config[field.key] = field.default;
  return config;
}

export function sentenceFor(node) {
  const c = node.config || {};
  const op = ((OPERATORS.find(o => o[0] === c.operator) || [,'Bằng'])[1]).toLowerCase();
  switch (node.type) {
    case 'trigger': return c.triggerKind === 'schedule' ? `Khi campaign bắt đầu (${c.schedule || 'thủ công'})`
      : c.triggerKind === 'manual' ? 'Khi bấm chạy thủ công'
      : c.triggerKind === 'webhook' ? 'Khi nhận webhook (mô phỏng)'
      : `Khi ${c.operation || 'Create'} dữ liệu ${c.entity || ''} (${c.timing === 'After' ? 'sau khi lưu' : 'trước khi lưu'})`;
    case 'cart': return 'Đọc giỏ hàng và tính tạm tính';
    case 'stock': return 'Kiểm tra tồn kho, hết hàng thì từ chối';
    case 'tier': return c.tierOverride ? `Coi khách như hạng ${c.tierOverride} để tính giảm` : 'Giảm giá theo hạng khách';
    case 'generatedDiscount': return 'Áp giảm thân thiết/mùa vụ/đơn đầu (rule tự sinh)';
    case 'decisionTable': return `Tra bảng quyết định “${decisionTables().find(t => t.value === c.tableId)?.label || c.tableId || 'discount-pricing'}”${c.inputMapping ? ` (ánh xạ ${c.inputMapping})` : ''}`;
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
    case 'discount': return `Giảm ${c.percent || 0}% (giỏ giả định ${money(c.assumedBasket || 500000)})`;
    case 'createCoupon': return `Tạo coupon ${c.code || 'STUDIO10'} giảm ${c.percent || 10}%`;
    case 'approval': return `Tạo yêu cầu duyệt: ${c.message || 'Cần duyệt'}`;
    case 'notification': {
      const channelLabel = {email:'Gmail (SMTP)', slack:'Slack', sms:'SMS',
        zalo:'Zalo OA', telegram:'Telegram'}[c.channel || 'email'] || c.channel;
      const credId = c.channel === 'slack' ? c.slackCredentialId
        : c.channel === 'email' ? c.smtpCredentialId : '';
      const cred = credId ? credentialOptions(c.channel === 'slack' ? 'slackCredentials' : 'smtpCredentials')
        .find(o => String(o.value) === String(credId)) : null;
      return `Gửi ${channelLabel}: “${c.message || ''}”${cred ? ` qua khoá “${cred.label}”` : ''}`;
    }
    case 'loop': return `Lặp qua từng mục của ${c.sourceFact || 'danh sách'} (tối đa ${c.maxIterations || 50} vòng)${c.collectFact ? `, gom ${c.collectFact} vào ${c.resultFact || 'loopResults'}` : ''}`;
    case 'merge': return 'Chờ các nhánh hội tụ, gộp dữ liệu rồi đi tiếp';
    case 'code': return `Mã JavaScript: ${c.expression || '(chưa có biểu thức)'} → nhánh Đúng/Sai`;
    case 'feel': return `Điều kiện nâng cao: ${c.expression || '(chưa có biểu thức)'} → nhánh Đúng/Sai`;
    case 'liquid': return `Dựng văn bản từ mẫu vào ${c.outputField || 'liquidOutput'}`;
    case 'cepCheck': return c.cepKind === 'order'
      ? 'Cảnh báo khi khách đặt ≥8 đơn trong 5 phút'
      : 'Cảnh báo khi khách thử coupon ≥5 lần trong 10 phút';
    case 'subWorkflow': return `Gọi quy trình con ${publishedWorkflowOptions().find(o => String(o.value) === String(c.workflowId))?.label || c.workflowId || '(chưa chọn)'}`;
    case 'webhook-trigger': return c.triggerSource === 'data'
      ? `Khi có ${{orders:'đơn hàng',products:'sản phẩm',customers:'khách hàng'}[c.dataEntity || 'orders'] || 'dữ liệu'} mới trong Dữ liệu (tạo tay hoặc nhập Excel/CSV)`
      : c.triggerSource === 'both'
        ? 'Khi có đơn/dữ liệu mới trong Dữ liệu hoặc hệ thống khác gửi webhook'
        : 'Khi hệ thống khác gửi dữ liệu tới địa chỉ webhook';
    case 'schedule-trigger': return `Tự chạy ${scheduleDescribe(c)} (giờ Việt Nam)`;
    case 'http-request': {
      const cred = c.credentialId ? credentialOptions('httpCredentials')
        .find(o => String(o.value) === String(c.credentialId)) : null;
      return `Gọi API ${c.method || 'GET'} ${c.url || '(chưa nhập địa chỉ)'}${cred ? ` kèm khoá “${cred.label}”` : ''}`;
    }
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
  return fmtDateTime(next);
}

export function topoOrder(g) {
  const indeg = new Map(g.nodes.map(n => [n.id, 0]));
  // Loop-back edges (body -> loop) close the loop body; excluding them
  // (as the backend validator does) keeps loop/body in step order.
  const out = cycleAdjacency(g);
  for (const tos of out.values()) for (const to of tos) indeg.set(to, indeg.get(to) + 1);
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
  // Loop-back edges (body -> loop) are valid; findCycleNode excludes
  // them exactly like the backend WorkflowValidator.
  const cycleNode = findCycleNode(S.graph);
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
  const names = new Map(COMMON_FACTS.map(f => [f.name, {name:f.name, label:f.label, source:'Thường dùng'}]));
  for (const f of S.sampleFacts) if (f.key.trim())
    names.set(f.key.trim(), {name:f.key.trim(), label:f.key.trim(), source:'Dữ liệu mẫu'});
  return [...names.values()];
}

/* ── Dynamic options from S.uiOptions (client().uiOptions cache) ────────
   Entries may be plain strings or {value|key|id, label|labelVi|name};
   inputs/outputs may be strings or {name|key, label}. Normalise here so
   the panel/admin never render a raw code when a label exists. */
const optValue = o => typeof o === 'string' ? o : (o?.value ?? o?.key ?? o?.id ?? o?.name ?? '');
const optLabel = o => typeof o === 'string' ? o
  : (o?.labelVi || o?.label?.vi || o?.label || o?.name || optValue(o));
export const FALLBACK_DECISION_TABLES = [
  {value:'discount-pricing', label:'Giảm giá theo hạng & giá trị đơn', inputs:[], outputs:[]},
  {value:'shipping-pricing', label:'Phí vận chuyển theo khu vực', inputs:[], outputs:[]},
  {value:'tax-pricing', label:'Thuế theo quốc gia', inputs:[], outputs:[]}];
export function decisionTables() {
  const list = S.uiOptions?.decisionTables;
  if (!Array.isArray(list) || !list.length) return FALLBACK_DECISION_TABLES;
  return list.map(t => ({value:optValue(t), label:optLabel(t),
    inputs:(t.inputs || []).map(optValue).filter(Boolean),
    outputs:(t.outputs || []).map(optValue).filter(Boolean)}));
}
export function pdfTemplateOptions() {
  const list = S.uiOptions?.pdfTemplates;
  if (!Array.isArray(list)) return [];
  return list.map(t => ({value:optValue(t), label:optLabel(t),
    documentType:t?.documentType || ''})).filter(t => t.value !== '');
}
/* Vault credential dropdowns (httpCredentials / smtpCredentials /
   slackCredentials / telegramCredentials / zaloCredentials from /api/ui/options; signed-in users only, own tenant,
   label carries name + last4 — never the secret). */
export function credentialOptions(source) {
  const list = S.uiOptions?.[source];
  if (!Array.isArray(list)) return [];
  return list.map(t => ({value:optValue(t), label:optLabel(t)}))
    .filter(t => t.value !== '');
}
/* Published sub-workflow dropdown (publishedWorkflows from /api/ui/options;
   signed-in users only, own tenant, latest version per name). */
export function publishedWorkflowOptions() {
  const list = S.uiOptions?.publishedWorkflows;
  if (!Array.isArray(list)) return [];
  return list.map(t => ({value:optValue(t), label:optLabel(t), name:t?.name || optLabel(t)}))
    .filter(t => t.value !== '');
}
export function editionOptions() {
  const list = S.uiOptions?.editions;
  if (!Array.isArray(list) || !list.length) return [];
  return list.map(e => ({value:optValue(e), label:planLabel(optValue(e))})).filter(e => e.value !== '');
}
export function permissionOptions() {
  const list = S.uiOptions?.permissions;
  if (!Array.isArray(list)) return [];
  return list.map(p => ({key:optValue(p), label:optLabel(p)})).filter(p => p.key !== '');
}

/* ── Data picker (host side) ────────────────────────────────────────────
   Facts a node can use, grouped by source for the properties panel:
   outputs of earlier steps in the graph (nearest first) > trigger entity
   fields > sample data > common facts. Dedupe by name keeps the nearest
   source. */
function nodeOutputFacts(node) {
  const c = node.config || {};
  switch (node.type) {
    case 'setField':
      return c.field ? [{name:c.field, label:`Trường ${c.field} sau khi đặt`}] : [];
    case 'discount':
      return [{name:'discountPercent', label:'Phần trăm giảm của campaign'}];
    case 'http-request':
      return [{name:'httpStatus', label:'Mã HTTP trả về'},
        {name:'httpBody', label:'Nội dung API trả về (trường JSON thành http_<tên>, vd http_id)'}];
    case 'decisionTable': {
      const table = decisionTables().find(t => t.value === c.tableId);
      return [...(table?.outputs || []).map(name => ({name, label:`Kết quả bảng: ${name}`})),
        {name:'decisionTableMatched', label:'Bảng có dòng khớp hay không'}];
    }
    case 'generatePdf': case 'pdfOutput':
      return [{name:'pdfDownloadUrl', label:'Địa chỉ tải PDF đã tạo'},
        {name:'pdfBytes', label:'Dung lượng PDF (byte)'}];
    case 'createCoupon':
      return [{name:'code', label:'Mã coupon đã tạo'}];
    case 'loop':
      return [{name:c.resultFact || 'loopResults', label:'Danh sách kết quả đã gom sau vòng lặp'},
        {name:'loopCount', label:'Số vòng lặp đã chạy'},
        ...(c.itemFact ? [{name:c.itemFact, label:'Mục hiện tại trong vòng lặp'}] : []),
        ...(c.indexFact ? [{name:c.indexFact, label:'Số thứ tự vòng lặp'}] : [])];
    case 'subWorkflow': {
      const mapped = String(c.outputMapping || '').split(/[\n;]/)
        .map(line => line.split('=')[0]?.trim()).filter(Boolean)
        .map(name => ({name, label:`Kết quả quy trình con: ${name}`}));
      return mapped.length ? mapped
        : [{name:'subWorkflowName', label:'Tên quy trình con đã chạy'}];
    }
    case 'cepCheck':
      return [{name:'cepCount', label:'Số lần trong khoảng theo dõi'},
        {name:'cepFlagged', label:'Có cảnh báo lạm dụng hay không'},
        {name:'cepThreshold', label:'Ngưỡng cảnh báo lạm dụng'}];
    case 'liquid':
      return [{name:c.outputField || 'liquidOutput', label:'Văn bản đã dựng từ mẫu'}];
    case 'code': case 'feel': {
      return String(c.outputFields || '').split(/\n/)
        .map(line => line.split('=')[0]?.trim()).filter(Boolean)
        .map(name => ({name, label:`Trường ghi thêm: ${name}`}));
    }
    default: // condition/validation/segment/triggers/actions: no new facts
      return [];
  }
}
function ancestorNodes(node) {
  // Walk edges backwards; distance = steps away (1 = direct predecessor).
  const byId = new Map((S.graph?.nodes || []).map(n => [n.id, n]));
  const distance = new Map([[node.id, 0]]);
  const queue = [node.id];
  while (queue.length) {
    const id = queue.shift();
    for (const e of S.graph?.edges || []) {
      if (e.to !== id || distance.has(e.from) || !byId.has(e.from)) continue;
      distance.set(e.from, distance.get(id) + 1);
      queue.push(e.from);
    }
  }
  return [...distance.entries()].filter(([id]) => id !== node.id)
    .sort((a, b) => a[1] - b[1]).map(([id]) => byId.get(id));
}
export function availableFactsForNode(node) {
  if (!node) return availableFacts();
  const byName = new Map();
  const add = (fact, source) => { if (fact.name && !byName.has(fact.name)) byName.set(fact.name, {...fact, source}); };
  // Nearest source wins: earlier-step outputs first, then the rest.
  for (const prev of ancestorNodes(node))
    for (const fact of nodeOutputFacts(prev)) add(fact, `Từ bước trước: ${prev.label || prev.type}`);
  const trigger = S.graph?.nodes.find(n => n.type === 'trigger');
  const entity = S.templateType === 'campaign' || trigger?.config?.triggerKind === 'schedule'
    ? 'customers' : (trigger?.config?.entity || null);
  if (entity) for (const f of entityFields(entity))
    add({name:f.name, label:f.label || f.name}, 'Dữ liệu đầu vào');
  for (const f of S.sampleFacts) if (f.key.trim())
    add({name:f.key.trim(), label:f.key.trim()}, 'Dữ liệu mẫu');
  for (const f of COMMON_FACTS) add(f, 'Thường dùng');
  return [...byName.values()];
}

/* Friendly Vietnamese label for a raw data value in a <select> (tier,
   category, status…); unknown values keep their own text. */
const VALUE_LABELS = {standard:'Thường', silver:'Bạc', gold:'Vàng', vip:'VIP',
  new:'Mới', paid:'Đã thanh toán', 'pending-approval':'Chờ duyệt', shipped:'Đã giao',
  cancelled:'Đã huỷ', active:'Đang hoạt động', inactive:'Tạm khoá',
  electronics:'Điện tử', fashion:'Thời trang', general:'Chung',
  true:'Đang bật', false:'Đang tắt', draft:'Nháp', published:'Đã xuất bản',
  success:'Thành công', failed:'Thất bại', partial:'Xong nhưng có lỗi',
  skipped:'Bỏ qua', error:'Lỗi', running:'Đang chạy', suspended:'Tạm ngưng',
  approve:'Duyệt tự động', review:'Cần duyệt tay', reject:'Từ chối',
  applied:'Đã áp dụng', rejected:'Không áp dụng', none:'Không có',
  'VN-HCM':'TP.HCM', 'VN-HN':'Hà Nội', 'VN-OTHER':'Tỉnh khác', INTL:'Quốc tế',
  VN:'Việt Nam', US:'Hoa Kỳ', DE:'Đức'};
export const optionLabel = value => VALUE_LABELS[String(value)] || String(value);

/* Options for a condition/setField "field" picker, as panel fieldOptions.
   With a node, earlier-step outputs join the list (data picker). */
export function fieldOptionList(selected, node) {
  const trigger = S.graph?.nodes.find(n => n.type === 'trigger');
  const entity = trigger?.config?.entity || 'products';
  const fields = S.templateType === 'campaign' ? entityFields('customers')
    : S.templateType === 'crud' ? entityFields(entity)
    : S.templateType === 'pricing'
      ? [{name:'tier',label:'Hạng khách'},{name:'subtotal',label:'Tạm tính'},{name:'region',label:'Khu vực'}]
      : [...availableFacts()];
  const names = new Set(fields.map(f => f.name));
  if (node) for (const f of availableFactsForNode(node))
    if (!names.has(f.name)) { names.add(f.name); fields.push({name:f.name, label:f.label}); }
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

/* ─────────────────── Secret masking + webhook signing ───────────────────
   The server never returns stored secrets: a saved webhook secret (or a
   literal auth header) comes back as SECRET_MASK. Saving the mask back
   means "keep the stored value"; typing a new value rotates it; clearing
   the field removes it. The JSON view masks the same way, so copying or
   screenshotting it never leaks a secret typed in this session either. */
export const SECRET_MASK = '••••••••';
const SECRET_KEY_RE = /secret|password|passwd|token|apikey|api_key|authorization|credential/i;
const SENSITIVE_HEADERS = new Set(['authorization', 'proxy-authorization',
  'x-api-key', 'api-key', 'x-auth-token', 'x-webhook-secret', 'cookie']);
const isSecretConfigKey = key =>
  !/id$/i.test(key) && SECRET_KEY_RE.test(key);
function mapHeaderLines(headers, map) {
  return String(headers).replace(/\r\n/g, '\n').split('\n').map(line => {
    const colon = line.indexOf(':');
    if (colon <= 0) return line;
    const name = line.slice(0, colon).trim();
    const value = line.slice(colon + 1).trim();
    const mapped = map(name, value);
    return mapped === value ? line : (mapped ? `${name}: ${mapped}` : `${name}:`);
  }).join('\n');
}
const isSensitiveHeader = (name, value) =>
  !!value && !value.includes('{{') && SENSITIVE_HEADERS.has(name.toLowerCase());

/** Deep copy of the graph with secret values masked (JSON view/export). */
export function maskGraphSecrets(graph) {
  const copy = JSON.parse(JSON.stringify(graph || {}));
  for (const node of copy.nodes || []) {
    const config = node.config || {};
    for (const [key, value] of Object.entries(config)) {
      if (typeof value !== 'string' || !value) continue;
      if (isSecretConfigKey(key)) config[key] = SECRET_MASK;
      else if (key.toLowerCase() === 'headers')
        config[key] = mapHeaderLines(value,
          (name, v) => isSensitiveHeader(name, v) ? SECRET_MASK : v);
    }
  }
  return copy;
}

/** Applying edited JSON: a mask placeholder keeps the secret currently in
    memory for that node (or stays a mask, which the server resolves to
    the stored value on save) instead of overwriting it with bullets. */
export function mergeMaskedSecrets(next, current) {
  for (const node of next?.nodes || []) {
    const before = (current?.nodes || []).find(n => n.id === node.id);
    const config = node.config || {};
    for (const [key, value] of Object.entries(config)) {
      if (typeof value !== 'string') continue;
      if (isSecretConfigKey(key) && value === SECRET_MASK &&
          before?.config?.[key] && before.config[key] !== SECRET_MASK)
        config[key] = before.config[key];
      else if (key.toLowerCase() === 'headers' && value.includes(SECRET_MASK)) {
        const beforeHeaders = before?.config?.[key] || '';
        config[key] = mapHeaderLines(value, (name, v) => {
          if (v !== SECRET_MASK) return v;
          const line = beforeHeaders.split('\n')
            .find(l => l.slice(0, l.indexOf(':')).trim().toLowerCase() === name.toLowerCase());
          return line ? line.slice(line.indexOf(':') + 1).trim() : SECRET_MASK;
        });
      }
    }
  }
  return next;
}

/** Headers for a signed webhook call: HMAC-SHA256 over
    "<unixSeconds>.<rawBody>", hex, prefixed sha256=. Matches the server
    (WebhookSignature) and docs/WEBHOOK-SECURITY.md. */
export async function webhookAuthHeaders(secret, bodyText) {
  if (!secret || secret === SECRET_MASK) return {};
  const timestamp = Math.floor(Date.now() / 1000);
  const key = await crypto.subtle.importKey('raw',
    new TextEncoder().encode(secret),
    {name: 'HMAC', hash: 'SHA-256'}, false, ['sign']);
  const mac = await crypto.subtle.sign('HMAC', key,
    new TextEncoder().encode(`${timestamp}.${bodyText}`));
  const hex = [...new Uint8Array(mac)]
    .map(b => b.toString(16).padStart(2, '0')).join('');
  return {'X-Muonroi-Timestamp': String(timestamp),
          'X-Muonroi-Signature': `sha256=${hex}`};
}
