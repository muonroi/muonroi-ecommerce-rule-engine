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
import { loadUiOptions } from './api.js';
import { S } from './state.js';
import { icon } from './icons.js';
import { factsFromRows, genericResultHtml, renderSimPanel, scheduleSimulate } from './simulation.js';
import { $, esc, toast } from './util.js';
import {
  LOCKED_TYPES, NODE_DEFS, OPERATORS, SECRET_MASK, WEEKDAYS_VI, availableFactsForNode,
  credentialOptions, cronFromChoices, decisionTables, defaultConfig, fieldOptionList,
  maskGraphSecrets, mergedContract, pdfTemplateOptions, publishedWorkflowOptions,
  nextRunPreview, nodeById, sentenceFor, snapshot, topoOrder,
  validateClient, visibleTypes, webhookAuthHeaders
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
  panelEl.addEventListener('panel-action', onPanelAction);
  panelEl.addEventListener('label-change', e =>
    canvasEl.updateNode(e.detail.nodeId, {label: e.detail.label}));
  panelEl.addEventListener('delete-node', e => deleteNode(e.detail.nodeId));
  if (S.graph) refreshWorkflow();
  // Dynamic options (decision tables / PDF templates) once at init, and
  // again after login/logout changes the tenant scope.
  refreshUiOptions();
  window.addEventListener('muonroi-auth', () => refreshUiOptions(true));
}

/* Reload uiOptions (force when opening the workflow tab / auth change) and
   re-sync the panel so table/template selects pick up fresh options. */
export async function refreshUiOptions(force = false) {
  await loadUiOptions(undefined, {force});
  if (panelEl) syncPanelProps(nodeById(S.selectedNodeId) || null);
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

/* Đọc được quan trọng hơn thấy hết: fit vừa khung nhưng sàn zoom 70%.
   Graph lớn hơn khung ở 70% thì neo góc trên-trái và cho kéo (pan) xem
   phần còn lại, thay vì thu chữ li ti 35-53%. Component chưa có API
   zoom/pan công khai nên host đặt qua thuộc tính runtime của nó, có
   kiểm tra tồn tại và đường lui fitToView + nút phóng to của component. */
export const MIN_READABLE_ZOOM = 0.7;
const NODE_W = 190, NODE_H_EST = 124, FIT_PAD = 36;
function canvasViewport() {
  return canvasEl?.shadowRoot?.querySelector('.viewport') || null;
}
function applyView(zoom, panX, panY) {
  if (typeof canvasEl.applyTransform === 'function'
      && 'zoom' in canvasEl && 'panX' in canvasEl && 'panY' in canvasEl) {
    canvasEl.zoom = zoom; canvasEl.panX = panX; canvasEl.panY = panY;
    canvasEl.applyTransform();
    return true;
  }
  return false;
}
export function fitToView(attempt = 0) {
  requestAnimationFrame(() => {
    if (!canvasEl || !S.graph?.nodes?.length) { canvasEl?.fitToView(); return; }
    const viewport = canvasViewport();
    const w = viewport?.clientWidth || 0, h = viewport?.clientHeight || 0;
    if ((w < 50 || h < 50) && attempt < 12) { fitToView(attempt + 1); return; }
    if (w < 50 || h < 50) { canvasEl.fitToView(); return; }
    const minX = Math.min(...S.graph.nodes.map(n => n.x || 0));
    const minY = Math.min(...S.graph.nodes.map(n => n.y || 0));
    const maxX = Math.max(...S.graph.nodes.map(n => (n.x || 0) + NODE_W));
    const maxY = Math.max(...S.graph.nodes.map(n => (n.y || 0) + NODE_H_EST));
    const bw = Math.max(1, maxX - minX), bh = Math.max(1, maxY - minY);
    const fitZoom = Math.min((w - FIT_PAD * 2) / bw, (h - FIT_PAD * 2) / bh);
    const zoom = Math.min(1, Math.max(MIN_READABLE_ZOOM, fitZoom));
    // Vừa khung thì căn giữa; tràn khung ở sàn zoom thì neo đầu graph
    // vào khung để người dùng kéo xem tiếp, không mất node đầu tiên.
    const panX = bw * zoom <= w - FIT_PAD * 2
      ? (w - bw * zoom) / 2 - minX * zoom : FIT_PAD - minX * zoom;
    const panY = bh * zoom <= h - FIT_PAD * 2
      ? (h - bh * zoom) / 2 - minY * zoom : FIT_PAD - minY * zoom;
    if (applyView(zoom, panX, panY)) return;
    canvasEl.fitToView();
    const zoomIn = canvasEl.shadowRoot?.querySelector('[data-act="zoom-in"]');
    const label = canvasEl.shadowRoot?.querySelector('.zoom-label');
    for (let i = 0; i < 8 && zoomIn && label
        && parseInt(label.textContent, 10) < MIN_READABLE_ZOOM * 100; i++)
      zoomIn.click();
  });
}
/* Sau chạy thử/lưu: giữ nguyên zoom/pan của người dùng, trừ khi không
   còn node nào trong khung (canvas trống) thì fit lại cho đọc được. */
export function ensureNodesVisible() {
  if (!canvasEl || !S.graph?.nodes?.length) return;
  const viewport = canvasViewport();
  const w = viewport?.clientWidth || 0, h = viewport?.clientHeight || 0;
  if (w < 50 || h < 50 || !('zoom' in canvasEl)) return;
  const {zoom, panX, panY} = canvasEl;
  const anyVisible = S.graph.nodes.some(n => {
    const x = (n.x || 0) * zoom + panX, y = (n.y || 0) * zoom + panY;
    return x + NODE_W * zoom > 0 && x < w && y + NODE_H_EST * zoom > 0 && y < h;
  });
  if (!anyVisible) fitToView();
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
  S.canvasDirty = true; // mọi sửa trên canvas/panel đều là nháp chưa lưu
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
    cfg.timezone = 'Asia/Ho_Chi_Minh';
  }
  canvasEl.updateNode(nodeId, {config: cfg});
  syncPanelProps(nodeById(nodeId));
}

/* ─────────────────── Webhook panel actions ───────────────────
   The properties panel renders infoActions buttons and emits
   panel-action {nodeId, actionId}; the host owns clipboard, secret
   generation and the test POST. The secret is never logged. */
function webhookState() {
  const saved = S.lastSavedWorkflow;
  const path = saved?.webhookPath;
  const published = !!path && (!saved.status || saved.status === 'published');
  return {published, path: path || null, url: published ? location.origin + path : null};
}
async function onPanelAction(e) {
  const {nodeId, actionId} = e.detail || {};
  const node = nodeById(nodeId) || S.graph?.nodes.find(n => n.type === 'webhook-trigger');
  const hook = webhookState();
  if (actionId === 'copy-webhook-url') {
    if (!hook.url) { toast('Chưa có URL webhook — hãy bấm Xuất bản trước.'); return; }
    try {
      await navigator.clipboard.writeText(hook.url);
      toast('Đã sao chép URL webhook. Đưa địa chỉ này cho hệ thống sẽ gửi dữ liệu vào.');
    } catch { toast('Không sao chép tự động được — hãy bôi đen URL trong phần hướng dẫn và copy tay.', 7000); }
  } else if (actionId === 'generate-webhook-secret') {
    if (!node) return;
    const bytes = crypto.getRandomValues(new Uint8Array(24));
    const secret = btoa(String.fromCharCode(...bytes))
      .replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, ''); // 32 ký tự base64url
    canvasEl.updateNode(node.id, {config: {...node.config, secret}});
    syncPanelProps(nodeById(node.id));
    panelEl.node = nodeById(node.id); // refresh the secret field itself
    toast(hook.published
      ? 'Đã tạo khoá bí mật mới. Bấm Xuất bản lại để khoá mới có hiệu lực, rồi cập nhật khoá ở hệ thống gửi dữ liệu.'
      : 'Đã tạo khoá bí mật ngẫu nhiên. Bấm Xuất bản để nhận URL webhook và kích hoạt khoá này.', 8000);
  } else if (actionId === 'send-webhook-test') {
    if (!hook.published) { toast('Chưa xuất bản nên chưa gửi thử được — hãy bấm Xuất bản trước.'); return; }
    const secret = String(node?.config?.secret || '');
    if (secret === SECRET_MASK) {
      // The stored secret is never sent back to the browser, so this
      // browser cannot sign a test call. Say so instead of failing 401.
      toast('Khoá bí mật đã lưu không hiện lại trong trình duyệt nên không gửi thử từ đây được. ' +
        'Hãy gửi thử từ hệ thống của bạn (ký HMAC hoặc header X-Webhook-Secret), ' +
        'hoặc bấm “Tạo khoá ngẫu nhiên” rồi Xuất bản lại để có khoá mới tại đây.', 10000);
      return;
    }
    toast('Đang gửi thử dữ liệu mẫu tới webhook…');
    try {
      const bodyText = JSON.stringify(factsFromRows());
      const res = await fetch(hook.path, {method: 'POST',
        headers: {'Content-Type': 'application/json',
          ...(await webhookAuthHeaders(secret, bodyText))},
        body: bodyText});
      const data = await res.json().catch(() => ({}));
      if (!res.ok)
        throw new Error(res.status === 401 || res.status === 403
          ? 'máy chủ từ chối vì khoá bí mật chưa khớp bản đã xuất bản — hãy xuất bản lại rồi gửi thử tiếp'
          : (data.error || data.message || `máy chủ trả lỗi ${res.status}`));
      S.genericResult = {rejected: !!data.rejected, rejectMessage: data.rejectMessage || '',
        record: data.record || factsFromRows(), trace: data.trace || []};
      const resultEl = $('genericResult');
      if (resultEl) resultEl.innerHTML = genericResultHtml();
      else renderSimPanel();
      toast(`Gửi thử xong: ${data.status === 'success' ? 'chạy thành công'
        : data.status === 'partial' ? 'chạy xong nhưng có bước lỗi'
        : data.status || 'đã nhận dữ liệu'}${data.runId ? ` (lượt chạy #${data.runId})` : ''}. ` +
        'Xem từng bước ở tab Lịch sử chạy.', 8000);
    } catch (err) {
      toast('Gửi thử không được: ' + err.message + '. Kiểm tra lại URL/khoá rồi thử tiếp; ' +
        'lượt chạy (nếu có) nằm ở tab Lịch sử chạy.', 8000);
    }
  }
}

/* ───────────────────────── Panel host wiring ───────────────────────── */
const opt = pairs => pairs.map(([value, label]) => ({value, label}));
function panelProps(node) {
  const c = node?.config || {};
  const props = {
    facts: availableFactsForNode(node), factFields: [], factFormats: null, extraChips: [],
    fieldOptions: null, fieldVisibility: null, infoText: null, infoActions: [],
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
      // Operator labels are friendly Vietnamese (never the raw gte code);
      // the BE contract carries the same vi labels, this override mirrors
      // them for the built-in fallback contract.
      props.fieldOptions = {field: fieldOptionList(c.field, node), operator: opt(OPERATORS)};
      props.factFields = ['value'];
      props.factFormats = {value: '{{fact}}'}; // compare against another fact
      props.infoText = (node.type === 'validation'
        ? 'Người dùng sẽ thấy thông báo này khi dữ liệu bị chặn. '
        : '') +
        'Giá trị ví dụ: vip, 0, 1000; danh sách cách nhau bằng dấu phẩy khi chọn “Nằm trong danh sách”. ' +
        'Bấm chip dữ liệu để so sánh với dữ liệu khác (kể cả kết quả của bước trước) thay vì gõ tay.';
      break;
    case 'setField':
      props.fieldOptions = {field: fieldOptionList(c.field, node)};
      props.factFields = ['formula'];
      props.factFormats = {formula: 'fact'}; // bare fact name in expressions
      props.infoText = 'Bấm tên dữ liệu để chèn vào công thức. Ví dụ: price * 1.05, totalSpent + 100, hoặc chữ trong dấu nháy đơn.';
      break;
    case 'decisionTable': {
      const tables = decisionTables(); // uiOptions, fallback 3 built-in tables
      const options = tables.map(t => ({value:t.value, label:t.label}));
      if (c.tableId && !options.some(o => o.value === c.tableId))
        options.push({value:c.tableId, label:c.tableId});
      props.fieldOptions = {tableId: options};
      props.factFields = ['inputMapping'];
      props.factFormats = {inputMapping: 'fact'}; // chip inserts the fact name after "="
      const table = tables.find(t => t.value === c.tableId);
      props.infoText = table && (table.inputs.length || table.outputs.length)
        ? `Bảng “${table.label}” cần đầu vào: ${table.inputs.join(', ') || '(không khai báo)'}; ` +
          `trả kết quả: ${table.outputs.join(', ') || '(không khai báo)'} (kèm decisionTableMatched). ` +
          'Nếu dữ liệu của bạn tên khác, ánh xạ mỗi dòng một cặp đầu-vào=dữ-liệu, ví dụ subtotal=total — ' +
          'bấm chip dữ liệu để chèn tên sau dấu =. Để trống nếu tên đã trùng.'
        : 'Chọn bảng quyết định. Nếu dữ liệu của bạn tên khác đầu vào của bảng, ánh xạ mỗi dòng một cặp ' +
          'đầu-vào=dữ-liệu, ví dụ subtotal=total — bấm chip dữ liệu để chèn tên sau dấu =. ' +
          'Kết quả của bảng thành dữ liệu cho các bước sau.';
      break;
    }
    case 'coupon':
      props.infoText = 'Ví dụ WELCOME10, SALE20, FREESHIP, VIPONLY.';
      break;
    case 'loop':
      props.fieldOptions = {
        sourceFact: fieldOptionList(c.sourceFact, node),
        onItemError: opt([['stop','Dừng vòng lặp khi có lỗi'],
          ['continue','Bỏ qua mục lỗi, chạy tiếp']])};
      props.factFields = ['collectFact'];
      props.factFormats = {collectFact: 'fact'};
      props.infoText = 'Nối cổng “Mỗi mục” tới các bước xử lý từng mục (dùng dữ liệu item và index, ' +
        'kéo đường nối từ bước cuối trong vòng quay lại bước lặp để kết thúc vòng), ' +
        'cổng “Xong vòng lặp” tới bước tiếp theo. Danh sách mẫu: items = [100000,200000,300000]. ' +
        'Kết quả gom vào loopResults, số vòng đã chạy là loopCount.';
      break;
    case 'merge':
      props.fieldOptions = {
        mergePolicy: opt([['lastWins','Nhánh chạy sau ghi đè'],['firstWins','Giữ giá trị nhánh đầu tiên']]),
        onBranchError: opt([['continue','Vẫn đi tiếp với nhánh còn lại'],
          ['fail','Dừng quy trình khi có nhánh lỗi']])};
      props.infoText = 'Nối ít nhất hai nhánh vào bước này: một bước nối ra nhiều đường (song song) ' +
        'hoặc hai nhánh Đúng/Sai cùng hội tụ. Quy trình chờ các nhánh chạy xong, gộp dữ liệu rồi đi tiếp.';
      break;
    case 'subWorkflow': {
      const options = publishedWorkflowOptions()
        .map(o => ({value:o.value, label:o.label}));
      if (c.workflowId && !options.some(o => String(o.value) === String(c.workflowId)))
        options.push({value:c.workflowId, label:`Quy trình: ${c.workflowId}`});
      props.fieldOptions = {
        workflowId: options,
        onChildError: opt([['stop','Dừng quy trình chính'],['continue','Vẫn chạy tiếp bước sau']])};
      props.factFields = ['inputMapping', 'outputMapping'];
      props.factFormats = {inputMapping: 'fact', outputMapping: 'fact'};
      props.infoText = options.length
        ? 'Chọn quy trình đã xuất bản của shop để gọi như một bước. Ghép dữ liệu mỗi dòng một cặp: ' +
          'đưa vào dạng tenTrongQuyTrinhCon=tenHienTai, lấy về dạng tenHienTai=tenTrongQuyTrinhCon. ' +
          'Để trống là dùng chung toàn bộ dữ liệu. Quy trình con không được gọi vòng lại chính nó.'
        : 'Chưa có quy trình đã xuất bản nào để gọi (hoặc bạn chưa đăng nhập). ' +
          'Hãy tạo và xuất bản quy trình con trước, rồi quay lại chọn tại đây.';
      break;
    }
    case 'customDiscount':
      props.fieldOptions = {
        mode: opt([['percent','Theo phần trăm (%)'],['fixed','Số tiền cố định']]),
        requiredTier: opt([['','Mọi hạng'],['standard','Thường'],['silver','Bạc'],['gold','Vàng'],['vip','VIP']])};
      break;
    case 'shipping':
      props.fieldOptions = {mode: opt([
        ['threshold','Miễn phí từ ngưỡng đơn'],['flat','Phí cố định']])};
      break;
    case 'tier':
      props.fieldOptions = {tierOverride: opt([['','Giữ nguyên hạng thật'],
        ['standard','Thường'],['silver','Bạc'],['gold','Vàng'],['vip','VIP']])};
      break;
    case 'notification': {
      const channel = c.channel || 'email';
      const smtpOptions = [{value:'', label:'Tự dùng khoá SMTP đầu tiên của shop'},
        ...credentialOptions('smtpCredentials')];
      const slackOptions = [{value:'', label:'Tự dùng khoá Slack đầu tiên của shop'},
        ...credentialOptions('slackCredentials')];
      if (c.smtpCredentialId && !smtpOptions.some(o => String(o.value) === String(c.smtpCredentialId)))
        smtpOptions.push({value:c.smtpCredentialId, label:'Khoá đã chọn (kiểm tra lại ở Kết nối & khoá)'});
      if (c.slackCredentialId && !slackOptions.some(o => String(o.value) === String(c.slackCredentialId)))
        slackOptions.push({value:c.slackCredentialId, label:'Khoá đã chọn (kiểm tra lại ở Kết nối & khoá)'});
      props.fieldOptions = {
        channel: opt([['email','Gmail (SMTP) (gửi thật)'],['slack','Slack (gửi thật)'],
          ['telegram','Telegram (gửi thật)'],['zalo','Zalo OA (gửi thật)'],
          ['sms','SMS (hộp thư đi)']]),
        smtpCredentialId: smtpOptions,
        slackCredentialId: slackOptions};
      props.fieldVisibility = {
        smtpCredentialId: channel === 'email',
        slackCredentialId: channel === 'slack',
        to: channel === 'email',
        subject: channel === 'email'};
      props.factFields = ['message', 'to', 'subject'];
      props.factFormats = {message: '{fact}', to: '{fact}', subject: '{fact}'};
      // Trạng thái khoá từng kênh đọc từ uiOptions (chỉ tên + 4 ký tự cuối,
      // không secret). Chưa có khoá thì nói rõ ghi hộp thư đi, và chỉ về
      // một nơi duy nhất lưu khoá: Kết nối & khoá.
      const channelState = {
        email: {label: 'Gmail (SMTP)', has: credentialOptions('smtpCredentials').length > 0,
          missing: 'Shop chưa có khoá Gmail (SMTP) nên thông báo chỉ ghi vào hộp thư đi, chưa gửi thật. ' +
            'Thêm khoá ở mục “Kết nối & khoá” để gửi email thật.'},
        slack: {label: 'Slack', has: credentialOptions('slackCredentials').length > 0,
          missing: 'Shop chưa có khoá Slack webhook nên thông báo chỉ ghi vào hộp thư đi, chưa gửi thật. ' +
            'Thêm khoá ở mục “Kết nối & khoá” để gửi Slack thật.'},
        telegram: {label: 'Telegram', has: credentialOptions('telegramCredentials').length > 0,
          missing: 'Shop chưa có khoá Telegram bot nên thông báo chỉ ghi vào hộp thư đi, chưa gửi thật. ' +
            'Thêm bot token + Chat ID ở mục “Kết nối & khoá” để gửi Telegram thật.'},
        zalo: {label: 'Zalo OA', has: credentialOptions('zaloCredentials').length > 0,
          missing: 'Shop chưa có khoá Zalo OA nên thông báo chỉ ghi vào hộp thư đi, chưa gửi thật. ' +
            'Thêm access token + User ID (kèm refresh token để tự gia hạn) ở mục “Kết nối & khoá” ' +
            'để gửi Zalo thật.'}
      }[channel];
      props.infoText = channelState
        ? (channelState.has
          ? `Tin nhắn sẽ gửi THẬT qua ${channelState.label} bằng khoá kết nối của shop khi quy trình ` +
            'chạy thật (chạy thử chỉ xem trước). Khoá quản lý ở mục “Kết nối & khoá”. ' +
            'Bấm chip để chèn dữ liệu vào nội dung.'
          : channelState.missing + ' Bấm chip để chèn dữ liệu vào nội dung.')
        : 'SMS chưa gửi thật — nội dung ghi vào hộp thư đi để kiểm chứng. ' +
          'Muốn gửi thật hãy chọn Gmail (SMTP), Slack, Telegram hoặc Zalo OA. ' +
          'Bấm chip để chèn dữ liệu.';
      break;
    }
    case 'approval':
      props.factFields = ['message'];
      props.factFormats = {message: '{fact}'};
      props.infoText = 'Bấm chip để chèn dữ liệu (kể cả kết quả bước trước) vào nội dung yêu cầu duyệt.';
      break;
    case 'generatePdf': case 'pdfOutput': {
      const templates = pdfTemplateOptions(); // uiOptions; empty = default only
      const options = [{value:'', label:'Mẫu mặc định theo loại PDF'},
        ...templates.map(t => ({value:t.value,
          label: t.documentType ? `${t.label} (${{invoice:'hoá đơn',quotation:'báo giá','decision-report':'báo cáo quyết định'}[t.documentType] || t.documentType})` : t.label}))];
      if (c.templateId && !options.some(o => String(o.value) === String(c.templateId)))
        options.push({value:c.templateId, label:`Mẫu đã lưu #${c.templateId}`});
      props.fieldOptions = {
        templateId: options,
        documentType: opt([['invoice','Hoá đơn'],['quotation','Báo giá'],
          ['decision-report','Báo cáo quyết định giá']])};
      props.infoText = templates.length
        ? 'Chọn mẫu PDF đã lưu ở tab Thiết kế PDF, hoặc để “Mẫu mặc định theo loại PDF”. ' +
          'Khi chạy thật, file PDF tạo ra có nút tải ở kết quả chạy và Lịch sử chạy.'
        : 'Chưa có mẫu PDF đã lưu cho shop này — hệ thống dùng mẫu mặc định theo loại PDF. ' +
          'Tạo mẫu riêng ở tab Thiết kế PDF rồi quay lại chọn tại đây. ' +
          'Khi chạy thật, file PDF tạo ra có nút tải ở kết quả chạy và Lịch sử chạy.';
      break;
    }
    case 'webhook-trigger': {
      const source = c.triggerSource || 'webhook';
      props.fieldOptions = {
        triggerSource: opt([['data','Khi có đơn mới trong Dữ liệu'],
          ['webhook','Khi hệ thống khác gửi webhook'],
          ['both','Cả hai: đơn mới trong Dữ liệu và webhook']]),
        dataEntity: opt([['orders','Đơn hàng'],['products','Sản phẩm'],
          ['customers','Khách hàng']])};
      props.fieldVisibility = {
        dataEntity: source !== 'webhook',
        secret: source !== 'data'};
      const hook = webhookState();
      const secret = String(c.secret || '');
      const sample = factsFromRows();
      const factNames = Object.keys(sample);
      const secretWarning = !secret
        ? 'Cảnh báo: khoá bí mật đang trống — ai có URL cũng gửi dữ liệu vào được. ' +
          'Hãy bấm “Tạo khoá ngẫu nhiên” bên dưới rồi xuất bản lại.'
        : secret !== SECRET_MASK && (secret.length < 16 || ['secret', 'password', 'changeme', '123456', 'test', 'webhook-secret'].includes(secret.toLowerCase()))
          ? 'Cảnh báo: khoá bí mật đang yếu/ngắn (dưới 16 ký tự hoặc là giá trị mẫu dễ đoán). ' +
            'Hãy bấm “Tạo khoá ngẫu nhiên” bên dưới rồi xuất bản lại.'
          : secret === SECRET_MASK
            ? 'Khoá bí mật đã đặt và được máy chủ giữ kín: sau khi lưu, khoá không hiện lại nữa ' +
              '(ô phía trên chỉ hiện dấu ••••). Lưu/Xuất bản mà không sửa ô này thì khoá cũ vẫn giữ nguyên. ' +
              'Muốn đổi khoá: bấm “Tạo khoá ngẫu nhiên” (khoá mới hiện một lần để bạn sao chép) rồi xuất bản lại. ' +
              'Xoá trắng ô khoá rồi xuất bản lại sẽ bỏ bảo vệ bằng khoá.'
            : 'Khoá bí mật đã đặt. Chỉ chia sẻ khoá cho hệ thống gửi dữ liệu, không đăng công khai. ' +
              'Sau khi lưu/xuất bản, khoá sẽ không hiện lại nữa — hãy sao chép khoá ngay bây giờ nếu chưa lưu ở nơi an toàn.';
      const sourceNote = source === 'data'
        ? 'Nguồn kích hoạt: chỉ khi có dữ liệu mới trong mục Dữ liệu (tạo tay hoặc nhập Excel/CSV) ' +
          'quy trình mới tự chạy — nhập lại/cập nhật bản ghi cũ không chạy lại, và webhook sẽ bị từ chối. ' +
          'Xuất bản để kích hoạt; mỗi lượt chạy ghi ở Lịch sử chạy với nguồn “Đơn/dữ liệu mới trong Dữ liệu”.'
        : source === 'both'
          ? 'Nguồn kích hoạt: cả hai — có dữ liệu mới trong mục Dữ liệu (tạo tay hoặc nhập Excel/CSV; ' +
            'nhập lại/cập nhật bản ghi cũ không chạy lại) và webhook từ hệ thống khác đều tự chạy quy trình. ' +
            'Lịch sử chạy ghi rõ từng lượt đến từ nguồn nào.'
          : 'Nguồn kích hoạt: chỉ webhook từ hệ thống khác. Muốn quy trình tự chạy khi có đơn mới ' +
            'trong Dữ liệu (tạo tay hoặc nhập Excel/CSV), đổi “Nguồn kích hoạt” ở trên thành ' +
            '“Khi có đơn mới trong Dữ liệu” hoặc “Cả hai” rồi xuất bản lại.';
      props.infoText = [
        sourceNote,
        hook.published
          ? `Đã xuất bản. Địa chỉ webhook riêng của workflow này:\n${hook.url}\n` +
            'Đưa địa chỉ này cho hệ thống khác để họ gửi dữ liệu (JSON) vào; mỗi lần gửi, quy trình chạy thật một lần.'
          : 'Chưa xuất bản nên chưa có địa chỉ webhook. Bấm “Xuất bản” ở thanh công cụ phía trên ' +
            'để nhận URL riêng của workflow này, rồi quay lại đây để sao chép URL và gửi thử.',
        secretWarning,
        'Cách gửi an toàn (khuyên dùng) — ký HMAC để chống giả mạo và gửi lại (replay):\n' +
          'X-Muonroi-Timestamp: <thời gian gửi, unix giây>\n' +
          'X-Muonroi-Signature: sha256=<HMAC-SHA256(khoá bí mật, "<timestamp>.<nội dung JSON gốc>") dạng hex>\n' +
          'Máy chủ chỉ nhận timestamp lệch tối đa 5 phút và mỗi chữ ký chỉ dùng được một lần, ' +
          'nên mỗi lần gửi (kể cả gửi lại khi lỗi) hãy ký lại với timestamp mới.\n' +
          'Cách cũ vẫn dùng được nếu hệ thống gửi chưa ký được: header X-Webhook-Secret: <khoá bí mật>. ' +
          'Cách này không chứng thực nội dung và không chống gửi lại.',
        `Ví dụ gửi bằng curl:\ncurl -X POST ${hook.published ? hook.url : '<URL webhook sau khi xuất bản>'} \\\n` +
          '  -H "Content-Type: application/json" \\\n  -H "X-Webhook-Secret: <khoá bí mật>" \\\n' +
          `  -d '${JSON.stringify(sample)}'`,
        `Ví dụ dữ liệu JSON gửi vào (dựng từ dữ liệu mẫu ở cột chạy thử):\n${JSON.stringify(sample, null, 2)}`,
        factNames.length
          ? `Các bước sau sẽ nhận dữ liệu: ${factNames.join(', ')}. ` +
            'Ở bước sau, bấm chip dữ liệu (data picker) để chèn các tên này thay vì gõ tay. ' +
            'Hệ thống gửi thêm trường nào thì trường đó cũng thành dữ liệu dùng được.'
          : 'Các trường trong JSON gửi vào thành dữ liệu cho các bước sau; ' +
            'ở bước sau hãy bấm chip dữ liệu (data picker) để chèn thay vì gõ tay.'
      ].join('\n\n');
      props.infoActions = hook.published
        ? [{id: 'copy-webhook-url', label: 'Sao chép URL webhook', kind: 'primary'},
           {id: 'generate-webhook-secret', label: 'Tạo khoá ngẫu nhiên'},
           {id: 'send-webhook-test', label: 'Gửi thử ngay'}]
        : [{id: 'generate-webhook-secret', label: 'Tạo khoá ngẫu nhiên'}];
      break;
    }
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
      props.infoText = `Lượt chạy tới dự kiến: ${nextRunPreview(c)} (giờ Việt Nam). ` +
        'Bấm Xuất bản để kích hoạt lịch; lịch chạy theo giờ Việt Nam khi máy chủ đang hoạt động.';
      break;
    case 'http-request': {
      const httpOptions = [{value:'', label:'Không dùng khoá (API công khai)'},
        ...credentialOptions('httpCredentials')];
      if (c.credentialId && !httpOptions.some(o => String(o.value) === String(c.credentialId)))
        httpOptions.push({value:c.credentialId, label:'Khoá đã chọn (kiểm tra lại ở Kết nối & khoá)'});
      props.fieldOptions = {
        credentialId: httpOptions,
        method: opt([['GET','GET — lấy dữ liệu'],['POST','POST — gửi dữ liệu'],
          ['PUT','PUT — cập nhật'],['DELETE','DELETE — xoá']])};
      props.fieldVisibility = {body: c.method === 'POST' || c.method === 'PUT'};
      props.factFields = ['url', 'headers', 'body'];
      props.factFormats = {url: '{{fact}}', headers: '{{fact}}', body: '{{fact}}'};
      props.extraChips = [{label: 'Chèn khoá từ biến môi trường', insert: '{{env:API_KEY}}'}];
      props.infoText = 'Địa chỉ công khai http/https; địa chỉ nội bộ (localhost, mạng riêng) bị chặn để bảo vệ hệ thống. ' +
        'Khoá API: chọn khoá đã lưu ở tab “Kết nối & khoá” — máy chủ tự gắn header khi gọi, ' +
        'khoá không hiện trong quy trình hay lịch sử chạy. Chưa có khoá nào thì tạo ở tab đó trước. ' +
        'Cách cũ vẫn dùng được: chèn {{env:TEN_BIEN}} từ biến môi trường máy chủ bằng chip env. ' +
        'Bấm chip để chèn dữ liệu, không cần gõ cú pháp. Thử lại tối đa 3 lần, chỉ khi lỗi mạng ' +
        'hoặc máy chủ bên kia trả lỗi 5xx. Kết quả gọi API nằm ở dữ liệu httpStatus (mã trả về) và httpBody ' +
        '(nội dung) cho bước sau dùng.';
      break;
    }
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
    S.canvasDirty = true;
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
  // JSON view/export never shows a secret value, even one just typed in
  // this session: it is masked, and applying the JSON back keeps it.
  $('wfJson').value = JSON.stringify(maskGraphSecrets(S.graph), null, 2);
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
      S.canvasDirty = true;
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
