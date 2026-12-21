/* Muonroi Studio — Host adapter for the OSS Web Components workflow editor.
   <mu-node-palette> + <mu-workflow-canvas> + <mu-properties-panel> from
   @muonroi/ui-engine-components replace the former hand-written palette /
   canvas / config forms. This module owns everything host-specific around
   them: S.graph sync, undo snapshots, palette type filtering per template,
   dynamic panel wiring (entity/field/operator options, fact chips,
   conditional fields, info text), sentence summary, validation list +
   canvas nodeIssues, run states/highlight, edge-kind editor, and the
   step-by-step wizard list. User-facing strings stay Vietnamese. */
import { defineMuComponents } from '@muonroi/ui-engine-components';
import { S } from './state.js';
import { icon } from './icons.js';
import { scheduleSimulate } from './simulation.js';
import { $, esc, toast } from './util.js';
import {
  LOCKED_TYPES, NODE_DEFS, OPERATORS, WEEKDAYS_VI, availableFacts,
  cronFromChoices, defaultConfig, fieldOptionList, mergedContract,
  nextRunPreview, nodeById, sentenceFor, snapshot, topoOrder,
  validateClient, visibleTypes
} from './workflow-utils.js';

let paletteEl = null, canvasEl = null, panelEl = null;
const UNDO_REASONS = new Set(['add', 'delete', 'duplicate', 'connect', 'delete-edge']);

export function initWorkflowEditor() {
  defineMuComponents(); // idempotent; shell-dashboard also calls it
  paletteEl = $('wfPalette'); canvasEl = $('wfCanvas'); panelEl = $('wfPanel');
  if (!paletteEl || !canvasEl || !panelEl) return;
  const contract = mergedContract();
  paletteEl.contract = contract;
  canvasEl.contract = contract;
  panelEl.contract = contract;
  canvasEl.lockedTypes = [...LOCKED_TYPES];
  panelEl.lockedTypes = [...LOCKED_TYPES];
  canvasEl.nodeSummary = node => sentenceFor(node);

  paletteEl.addEventListener('add-node', e => addNode(e.detail.type));
  canvasEl.addEventListener('change', onCanvasChange);
  canvasEl.addEventListener('select', e => {
    S.selectedNodeId = e.detail.nodeId;
    if (e.detail.nodeId) S.selectedEdgeIdx = -1;
    syncPanel(); renderWizard();
  });
  canvasEl.addEventListener('select-edge', e => {
    S.selectedEdgeIdx = e.detail.index ?? -1;
    if (e.detail.index != null) S.selectedNodeId = null;
    syncPanel(); renderWizard();
  });
  canvasEl.addEventListener('connect-error', e => toast(connectErrorText(e.detail)));
  panelEl.addEventListener('change', onPanelChange);
  panelEl.addEventListener('label-change', e =>
    canvasEl.updateNode(e.detail.nodeId, {label: e.detail.label}));
  panelEl.addEventListener('delete-node', e => deleteNode(e.detail.nodeId));
  if (S.graph) refreshWorkflow();
}

function connectErrorText({reason, fromId, toId}) {
  const from = nodeById(fromId)?.label, to = nodeById(toId)?.label;
  switch (reason) {
    case 'self': return 'Không nối được: một bước không thể tự nối vào chính nó.';
    case 'duplicate': return 'Hai bước này đã nối rồi.';
    case 'no-input': return `Không nối được: “${to}” là bước bắt đầu nên không có đầu vào.`;
    case 'no-output': return `Không nối được: “${from}” là bước cuối nên không có đầu ra.`;
    case 'branch-port-required':
      return 'Bước này có hai cổng Đúng/Sai — hãy thả dây vào đúng cổng ở cạnh phải của nó.';
    default: return 'Chưa nối được hai bước này. Hãy kéo từ cổng tròn cạnh phải của bước trước tới bước tiếp theo.';
  }
}

/* Full host -> components sync (template load, open saved, undo, JSON apply,
   AI/wizard create, demo). Day-to-day edits flow the other way through the
   component events below and only re-render the host chrome. */
export function refreshWorkflow() {
  if (!canvasEl) initWorkflowEditor();
  if (!canvasEl || !S.graph) return;
  paletteEl.visibleTypes = visibleTypes();
  canvasEl.graph = S.graph;
  canvasEl.selectedNodeId = S.selectedNodeId;
  S.selectedNodeId = canvasEl.selectedNodeId;
  canvasEl.selectedEdgeIndex = S.selectedEdgeIdx >= 0 ? S.selectedEdgeIdx : null;
  if (canvasEl.selectedEdgeIndex == null) S.selectedEdgeIdx = -1;
  syncPanel();
  renderSentence(); renderWizard(); renderValidation(); syncNodeStates();
  scheduleSimulate();
}

export function fitToView() {
  requestAnimationFrame(() => canvasEl?.fitToView());
}
export function selectNode(id) {
  if (!canvasEl) return;
  canvasEl.selectedNodeId = id; // silent set; host syncs panel/wizard itself
  S.selectedNodeId = id; S.selectedEdgeIdx = -1;
  syncPanel(); renderWizard();
}
export function addNode(type, x, y, afterId) {
  const node = canvasEl?.addNodeByType(type, x, y, afterId ? {afterId} : undefined);
  if (!node) toast('Không thêm được bước này. Hãy thử kéo bước từ danh sách bên trái.');
  return node;
}
export function deleteNode(id) { canvasEl?.deleteNodeById(id); }
export function highlightNode(id) { canvasEl?.highlightNode(id); }

export function effectFor(nodeId) {
  return (S.simResult?.nodeEffects || []).find(e => e.nodeId === nodeId);
}
export function syncNodeStates() {
  if (!canvasEl) return;
  const states = {};
  for (const eff of S.simResult?.nodeEffects || [])
    states[eff.nodeId] = {status: 'ok', effectText: eff.effectText};
  canvasEl.nodeStates = states;
}

/* Canvas -> host. Undo: snapshot the previous graph for structural changes
   (add/delete/duplicate/connect/delete-edge). Config/label edits arrive as
   reason "graph" via updateNode and, as before, are not undoable; node
   moves are not snapshotted either. */
function onCanvasChange(e) {
  const {graph, reason} = e.detail;
  const prev = S.graph;
  if (UNDO_REASONS.has(reason)) snapshot();
  S.graph = graph;
  if (reason === 'add') postProcessNewNode(prev, graph);
  if (reason === 'delete') toast('Đã xoá bước.');
  if (reason === 'duplicate') toast('Đã nhân bản bước — kéo dây để nối bản sao vào quy trình.');
  if (reason === 'connect') toast('Đã nối hai bước.');
  if (reason === 'delete-edge') { S.selectedEdgeIdx = -1; syncPanel(); toast('Đã xoá đường nối.'); }
  renderSentence(); renderWizard(); renderValidation();
  scheduleSimulate();
}

/* The canvas creates nodes from contract defaults; merge the host's
   built-in defaults underneath (trigger.schedule, campaign triggerKind…)
   exactly like the old addNode did. */
function postProcessNewNode(prev, graph) {
  const prevIds = new Set((prev?.nodes || []).map(n => n.id));
  const node = graph.nodes.find(n => !prevIds.has(n.id));
  if (!node) return;
  const merged = {...defaultConfig(node.type), ...node.config};
  if (JSON.stringify(merged) !== JSON.stringify(node.config))
    canvasEl.updateNode(node.id, {config: merged}); // nested "graph" change syncs S.graph
  toast(`Đã thêm bước “${NODE_DEFS[node.type]?.label || node.label}”. Bấm vào bước để cấu hình.`);
}

/* Panel -> host. The panel never mutates the node; apply its config to the
   canvas (which echoes a "graph" change), deriving cron/timezone for
   schedule triggers, then refresh the dynamic panel props that depend on
   the new config (conditional fields, next-run preview…) without resetting
   panel.node, so typing keeps focus. */
function onPanelChange(e) {
  const {nodeId, config} = e.detail;
  const node = nodeById(nodeId);
  if (!node) return;
  const cfg = {...config};
  if (node.type === 'schedule-trigger') {
    cfg.cron = cronFromChoices(cfg);
    cfg.timezone = 'Asia/Bangkok';
  }
  canvasEl.updateNode(nodeId, {config: cfg});
  syncPanelProps(nodeById(nodeId));
}

/* ───────────────────────── Panel host wiring ───────────────────────── */
const opt = pairs => pairs.map(([value, label]) => ({value, label}));
function panelProps(node) {
  const c = node?.config || {};
  const props = {
    facts: availableFacts(), factFields: [], factFormats: null, extraChips: [],
    fieldOptions: null, fieldVisibility: null, infoText: null,
    lockedMessage: node && LOCKED_TYPES.has(node.type)
      ? `Đây là rule hệ thống chạy thật trong engine (${node.metadata?.ruleCode || node.type}). ` +
        'Bạn có thể di chuyển/nối lại, nhưng không sửa logic trực tiếp để tránh phá vỡ tính giá.'
      : null
  };
  if (!node) return props;
  switch (node.type) {
    case 'trigger':
      props.fieldOptions = {
        triggerKind: opt([['crud','Khi dữ liệu thay đổi (CRUD)'],['schedule','Theo lịch / campaign'],
          ['manual','Chạy thủ công'],['webhook','Webhook (mô phỏng)']]),
        entity: S.schemas.length
          ? S.schemas.map(s => ({value: s.entity, label: s.label}))
          : opt([['products','Sản phẩm'],['customers','Khách hàng'],['orders','Đơn hàng'],['promotions','Khuyến mãi']]),
        operation: opt([['Create','Tạo mới'],['Update','Cập nhật'],['Delete','Xoá']]),
        timing: opt([['Before','Trước khi lưu (chặn/sửa được)'],['After','Sau khi lưu (thông báo/duyệt)']])
      };
      props.infoText = 'Lịch chạy (campaign): ví dụ “9h sáng thứ 2 hằng tuần”. Bản demo chạy khi bạn bấm nút.';
      break;
    case 'condition': case 'segment': case 'validation':
      props.fieldOptions = {field: fieldOptionList(c.field), operator: opt(OPERATORS)};
      props.infoText = node.type === 'validation'
        ? 'Người dùng sẽ thấy thông báo này khi dữ liệu bị chặn. Giá trị ví dụ: vip, 0, 1000; danh sách cách nhau bằng dấu phẩy khi chọn “thuộc danh sách”.'
        : 'Giá trị ví dụ: vip, 0, 1000. Danh sách cách nhau bằng dấu phẩy khi chọn “thuộc danh sách”.';
      break;
    case 'setField':
      props.fieldOptions = {field: fieldOptionList(c.field)};
      props.factFields = ['formula'];
      props.factFormats = {formula: 'fact'}; // bare fact name in expressions
      props.infoText = 'Bấm tên dữ liệu để chèn vào công thức. Ví dụ: price * 1.05, totalSpent + 100, hoặc chữ trong dấu nháy đơn.';
      break;
    case 'decisionTable':
      props.fieldOptions = {tableId: opt([
        ['discount-pricing','Giảm giá theo hạng & giá trị đơn'],
        ['shipping-pricing','Phí vận chuyển theo khu vực'],
        ['tax-pricing','Thuế theo quốc gia']])};
      break;
    case 'coupon':
      props.infoText = 'Ví dụ WELCOME10, SALE20, FREESHIP, VIPONLY.';
      break;
    case 'customDiscount':
      props.fieldOptions = {
        mode: opt([['percent','Theo phần trăm (%)'],['fixed','Số tiền cố định']]),
        requiredTier: opt([['','Mọi hạng'],['silver','Silver'],['gold','Gold'],['vip','VIP']])};
      break;
    case 'shipping':
      props.fieldOptions = {mode: opt([
        ['threshold','Miễn phí từ ngưỡng đơn'],['flat','Phí cố định']])};
      break;
    case 'tier':
      props.fieldOptions = {tierOverride: opt([['','Giữ nguyên hạng thật'],
        ['standard','Standard'],['silver','Silver'],['gold','Gold'],['vip','VIP']])};
      break;
    case 'notification':
      props.fieldOptions = {channel: opt([['email','Email'],['sms','SMS'],['zalo','Zalo']])};
      props.factFields = ['message'];
      props.factFormats = {message: '{fact}'};
      props.infoText = 'Bấm chip để chèn dữ liệu vào nội dung. Demo ghi vào hộp thư đi, không gửi thật.';
      break;
    case 'generatePdf': case 'pdfOutput':
      props.fieldOptions = {documentType: opt([['invoice','Hoá đơn'],['quotation','Báo giá'],
        ['decision-report','Báo cáo quyết định giá']])};
      break;
    case 'webhook-trigger':
      props.infoText = 'Hệ thống khác gửi dữ liệu (JSON) tới địa chỉ riêng của workflow này. ' +
        'Các trường trong JSON thành dữ liệu để các bước sau dùng (ví dụ total, name). ' +
        'Nếu đặt khoá bí mật, bên gửi phải kèm header X-Webhook-Secret đúng khoá này. ' +
        'Bấm Xuất bản để nhận địa chỉ webhook kèm nút sao chép và gửi thử.' +
        (S.lastSavedWorkflow?.webhookPath
          ? ` Địa chỉ hiện tại: ${location.origin + S.lastSavedWorkflow.webhookPath}` : '');
      break;
    case 'schedule-trigger':
      props.fieldOptions = {
        scheduleKind: opt([['everyMinutes','Mỗi X phút'],['hourly','Mỗi giờ'],
          ['daily','Hằng ngày'],['weekly','Hằng tuần']]),
        weekday: WEEKDAYS_VI.map((label, i) => ({value: i, label}))};
      props.fieldVisibility = {
        cron: false, timezone: false, // derived from the choices above
        everyMinutes: c.scheduleKind === 'everyMinutes',
        weekday: c.scheduleKind === 'weekly',
        time: c.scheduleKind !== 'everyMinutes'};
      props.infoText = `Lần chạy tới dự kiến: ${nextRunPreview(c)} (giờ Việt Nam). ` +
        'Bấm Xuất bản để kích hoạt lịch. Lưu ý: bản demo miễn phí chỉ chạy lịch khi máy chủ đang thức — ' +
        'muốn chạy đều 24/7 cần gói máy chủ trả phí hoặc dịch vụ ping bên ngoài.';
      break;
    case 'http-request':
      props.fieldOptions = {method: opt([['GET','GET — lấy dữ liệu'],['POST','POST — gửi dữ liệu'],
        ['PUT','PUT — cập nhật'],['DELETE','DELETE — xoá']])};
      props.fieldVisibility = {body: c.method === 'POST' || c.method === 'PUT'};
      props.factFields = ['url', 'headers', 'body'];
      props.factFormats = {url: '{{fact}}', headers: '{{fact}}', body: '{{fact}}'};
      props.extraChips = [{label: 'Chèn khoá từ biến môi trường', insert: '{{env:API_KEY}}'}];
      props.infoText = 'Địa chỉ công khai http/https; địa chỉ nội bộ (localhost, mạng riêng) bị chặn để bảo vệ hệ thống. ' +
        'Bấm chip để chèn dữ liệu, không cần gõ cú pháp. Khoá bí mật nên để trong biến môi trường máy chủ ' +
        'rồi chèn bằng chip env — không lưu khoá thật vào workflow. Thử lại tối đa 3 lần, chỉ khi lỗi mạng ' +
        'hoặc máy chủ bên kia trả lỗi 5xx. Kết quả gọi API nằm ở dữ liệu httpStatus (mã trả về) và httpBody ' +
        '(nội dung) cho bước sau dùng.';
      break;
  }
  return props;
}

/* Setting a panel property re-renders the panel; only set what changed so
   per-keystroke syncs stay cheap and focus/caret are untouched. */
const lastPanelProps = {};
function syncPanelProps(node) {
  if (!panelEl) return;
  for (const [key, value] of Object.entries(panelProps(node))) {
    const json = JSON.stringify(value);
    if (lastPanelProps[key] === json) continue;
    lastPanelProps[key] = json;
    panelEl[key] = value;
  }
}
function syncPanel() {
  if (!panelEl) return;
  const node = nodeById(S.selectedNodeId) || null;
  const edge = !node && S.selectedEdgeIdx >= 0 ? S.graph?.edges[S.selectedEdgeIdx] : null;
  panelEl.hidden = !!edge;
  $('edgeConfig').hidden = !edge;
  syncPanelProps(node);
  panelEl.node = node;
  if (edge) renderEdgeConfig(edge);
}

/* Edge-kind editor (host UI next to the panel, as before). */
function renderEdgeConfig(edge) {
  const box = $('edgeConfig');
  box.innerHTML =
    `<p><strong>${esc(nodeById(edge.from)?.label)}</strong> → <strong>${esc(nodeById(edge.to)?.label)}</strong></p>
     <div class="field"><label>Loại đường nối</label>
       <select id="edgeKind">
         <option value="dependsOn" ${edge.kind === 'dependsOn' ? 'selected' : ''}>Thường (chạy tiếp)</option>
         <option value="true" ${edge.kind === 'true' ? 'selected' : ''}>Nhánh Đúng</option>
         <option value="false" ${edge.kind === 'false' ? 'selected' : ''}>Nhánh Sai</option>
       </select>
       <div class="hint">Nhánh Đúng/Sai dùng sau bước Điều kiện. Bấm phím Delete trên canvas cũng xoá được đường nối đang chọn.</div></div>
     <button class="btn secondary" id="edgeDelete">${icon('trash', 15)} Xoá đường nối</button>`;
  $('edgeKind').addEventListener('change', e => {
    snapshot();
    S.graph.edges[S.selectedEdgeIdx].kind = e.target.value;
    canvasEl.graph = S.graph;
    canvasEl.selectedEdgeIndex = S.selectedEdgeIdx;
    renderSentence(); renderWizard(); renderValidation(); scheduleSimulate();
  });
  $('edgeDelete').addEventListener('click', () => canvasEl.deleteSelectedEdge());
}

/* ─────────────────── Sentence + validation chrome ─────────────────── */
export function renderSentence() {
  if (!S.graph) return;
  const ordered = topoOrder(S.graph);
  $('wfSentence').innerHTML = '<strong>Quy trình đọc như sau:</strong> ' +
    ordered.map((n, i) => `${i + 1}. ${esc(sentenceFor(n))}`).join(' → ') + '.';
  $('wfJson').value = JSON.stringify(S.graph, null, 2);
}
export function renderValidation() {
  const issues = validateClient();
  $('wfValidation').innerHTML = issues.map(i =>
    `<div class="issue ${i.level}" ${i.nodeId ? `data-issue-node="${esc(i.nodeId)}" title="Bấm để tới bước này"` : ''}>${icon(i.level === 'error' ? 'ban' : 'alert', 16)} ${esc(i.message)}</div>`).join('');
  document.querySelectorAll('[data-issue-node]').forEach(el =>
    el.addEventListener('click', () => selectNode(el.dataset.issueNode)));
  if (canvasEl) {
    const byNode = {};
    for (const i of issues) if (i.nodeId) (byNode[i.nodeId] ||= []).push(i.message);
    canvasEl.nodeIssues = byNode;
  }
  return issues;
}

/* ─────────────────── Step-by-step wizard list (host UI) ─────────────────── */
export function renderWizard() {
  if (!S.graph || !$('wizard')) return;
  const ordered = topoOrder(S.graph);
  const types = visibleTypes();
  $('wizard').innerHTML =
    `<div class="toolbar-group" style="justify-content:center;margin-bottom:12px">
       <label class="inline">Thêm bước
         <select id="wizardAddType">${types.map(t =>
           `<option value="${t}">${esc(NODE_DEFS[t].label)}</option>`).join('')}</select></label>
       <span class="muted">Kéo để đổi thứ tự · bấm ＋ để chèn bước</span>
     </div>` +
    ordered.map((n, i) => `
      ${i > 0 ? `<div class="wizard-arrow">↓</div>
        <button class="wizard-add" data-insert-after="${ordered[i - 1].id}" aria-label="Chèn bước tại đây">＋</button>` : ''}
      <div class="wizard-step ${n.id === S.selectedNodeId ? 'selected' : ''}" draggable="true"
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
      const list = topoOrder(S.graph);
      const from = list.findIndex(n => n.id === draggedId);
      const to = list.findIndex(n => n.id === el.dataset.wizardNode);
      const [moved] = list.splice(from, 1); list.splice(to, 0, moved);
      list.forEach((n, i) => { n.order = (i + 1) * 10; n.y = 60 + i * 130; });
      refreshWorkflow();
      toast('Đã đổi thứ tự bước.');
    });
  });
  $('wizard').querySelectorAll('[data-insert-after]').forEach(b =>
    b.addEventListener('click', () =>
      addNode($('wizardAddType').value, undefined, undefined, b.dataset.insertAfter || undefined)));
  $('wizard').querySelectorAll('[data-del-node]').forEach(b =>
    b.addEventListener('click', e => { e.stopPropagation(); deleteNode(b.dataset.delNode); }));
}
