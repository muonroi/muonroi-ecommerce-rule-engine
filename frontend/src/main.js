/* Muonroi Studio — Navigation, demos, init wiring. Entry point.
   Split from the former wwwroot/studio.js; user-facing strings stay Vietnamese. */
import { S } from './state.js';
import { api, initApiKeyField, loadUiActivation } from './api.js';
import { closeAuthModal, initAuth } from './auth.js';
import { TAB_KEYS, embedInitialTab, initEmbed, isEmbed, notifyDirtyConfirmPending, notifyFocusChanged, notifyPresence, onTabChanged } from './embed.js';
import { fitToView, initWorkflowEditor, refreshUiOptions, refreshWorkflow, renderWizard } from './workflow-editor.js';
import { loadData, loadSchemas, renderDataForm, saveDataRecord } from './data.js';
import { cart, loadUiContract, mergeMaskedSecrets, snapshot } from './workflow-utils.js';
import { BAND_LABELS, downloadOrderDocument, loadSavedPdfTemplates, renderBands, renderFieldList, renderPdfPreview, renderPdfProps, savePdfTemplate, schedulePdfPreview } from './pdf-designer.js';
import { exportLogs, loadLogs, loadOutbox, loadRuns } from './runs-logs.js';
import { initCredentials, loadCredentials } from './credentials.js';
import { renderSimPanel, runPricingSim } from './simulation.js';
import { initShell, loadAdmin, loadDashboard, setShellTitle } from './shell-dashboard.js';
import { $, confirmDialog, debounce, toast } from './util.js';
import { buildWithAi, closeWizard, finishWizard, openAiModal, openWizard, renderWizardStep } from './wizard-ai.js';
import { loadMyWorkflows, loadSavedWorkflows, loadTemplate, openSavedWorkflow, saveWorkflow } from './workflows.js';
import { loadBilling } from './billing.js';
import { loadPlanFeatures } from './plan-features.js';
import { initDataExchange, loadNotifyChannels } from './data-exchange.js';
import { loadRuleDepth } from './rule-depth.js';
import { initRealtime, setPresenceContext } from './realtime.js';
import { icon } from './icons.js';
import { closePromoWizard, initPromoWizard, openPromoWizard } from './promo-wizard.js';
import { mountGoldenPanel } from './golden-orders.js';

/* ───────────────────────── Navigation / demo / init ───────────────────────── */
let tabSwitchConfirming = false;
export async function switchTab(name, opts = {}) {
  if (!TAB_KEYS.includes(name)) name = 'dashboard';
  /* Rời mục Quy trình khi canvas còn nháp chưa lưu: hỏi trước (P4-B).
     Canvas vẫn giữ nguyên khi chuyển mục, nhưng người dùng dễ tưởng đã
     lưu — hộp xác nhận nhắc lưu nháp trước khi đi. */
  if (!opts.skipDirtyConfirm && name !== 'workflow' &&
      document.body.dataset.activeTab === 'workflow' &&
      S.canvasDirty && !tabSwitchConfirming) {
    tabSwitchConfirming = true;
    // URL/sidebar shell quay về tab hiện tại trước khi hộp xác nhận mở,
    // không đổi sang trang đích rồi mới hỏi (P5-C).
    notifyDirtyConfirmPending();
    try {
      const ok = await confirmDialog({
        title: 'Canvas còn thay đổi chưa lưu',
        message: 'Quy trình trên canvas đang có thay đổi chưa lưu. Chuyển mục khác ' +
          'không xoá canvas, nhưng nếu tải lại trang hoặc mở quy trình khác, thay đổi ' +
          'chưa lưu sẽ mất. Hãy ở lại bấm Lưu nháp/Xuất bản nếu muốn giữ chắc chắn.',
        confirmLabel: 'Vẫn chuyển mục',
        cancelLabel: 'Ở lại lưu trước'});
      if (!ok) return;
    } finally { tabSwitchConfirming = false; }
  }
  document.body.dataset.activeTab = name;
  document.querySelectorAll('.tab').forEach(t => t.classList.toggle('active', t.dataset.tab === name));
  document.querySelectorAll('.tab-panel').forEach(p =>
    p.classList.toggle('active', p.id === 'tab-' + name));
  setShellTitle(name);
  setPresenceContext(name);
  onTabChanged(name); // island: báo shell tab/presence (no-op standalone)
  // Mở Quy trình là fit vừa khung ở zoom đọc được (>=70%); chạy thử/lưu
  // không gọi switchTab nên không nhảy zoom.
  if (name === 'workflow') { fitToView(); refreshUiOptions(true); }
  if (name === 'dashboard') loadDashboard();
  if (name === 'credentials') { loadCredentials(); loadPlanFeatures(); }
  if (name === 'admin') loadAdmin();
  // /app/nang-cao (tab advanced): trang Ruleset động & phân quyền riêng,
  // tải dữ liệu ngay khi mở — không rơi về Tổng quan.
  if (name === 'advanced') loadRuleDepth();
  if (name === 'billing') loadBilling();
  if (name === 'outbox') { loadOutbox(); initDataExchange(); loadNotifyChannels(); }
  if (name === 'runs') loadRuns();
  if (name === 'logs') loadLogs();
  if (name === 'data') { loadData(); initDataExchange(); }
  if (name === 'pdf') renderPdfPreview();
}
export async function startChoice(choice) {
  if (choice === 'pdf') { switchTab('pdf'); renderPdfPreview(); return; }
  switchTab('workflow');
  await loadTemplate(choice);
  document.querySelector('.studio-grid')?.scrollIntoView({behavior:'smooth', block:'start'});
}
export async function runDemo(demo) {
  if (demo === 'vip-campaign') {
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
    const node = S.graph.nodes.find(n => n.type === 'customDiscount');
    if (node) { node.config = {mode:'percent', value:10, minSubtotal:0, requiredTier:''}; S.selectedNodeId = node.id; S.canvasDirty = true; }
    Object.assign(cart, {tier:'vip', unitPrice:600000, quantity:1, stock:5, coupon:'WELCOME10'});
    renderSimPanel(); refreshWorkflow();
    setTimeout(() => runPricingSim(true), 500);
  }
  else if (demo === 'automation') {
    switchTab('workflow');
    await loadTemplate('automation', 'Automation: đơn mới → thông báo đội vận hành');
    toast('Đây là mẫu automation: đơn mới trong Dữ liệu (tạo tay hoặc nhập Excel/CSV) hoặc webhook đều kích hoạt. Bấm Xuất bản rồi tạo/nhập một đơn từ 500.000đ để xem chạy thật.');
  } else if (demo === 'advanced') {
    switchTab('workflow');
    await loadTemplate('advanced');
    toast('Đang chạy thử luồng nâng cao với items = [100, 200, 300]…');
    setTimeout(() => $('genericRun')?.click(), 350);
  }
  document.querySelector('main')?.scrollIntoView({behavior:'smooth'});
}

/* Focus mode: mu-app-shell hides sidebar/topbar, body.focus-mode hides
   Studio chrome; graph/selection/zoom live in the canvas element and are
   untouched. Esc exits (shell key handler + fullscreenchange sync). */
let focusTab = 'workflow';
let studioFocus = false;
function syncFocusUi(focus) {
  studioFocus = focus;
  notifyFocusChanged(focus); // island: shell ẩn/hiện chrome Angular
  document.body.classList.toggle('focus-mode', focus);
  for (const id of ['wfFocus', 'pdfFocus']) {
    const btn = $(id);
    if (btn) btn.innerHTML = focus
      ? `${icon('minimize', 15)} Thoát tập trung (Esc)`
      : `${icon('maximize', 15)} Toàn màn hình / Tập trung`;
  }
  if (focus && focusTab === 'workflow') fitToView();
  // Host ngoài (Angular shell) ẩn/hiện sidebar+topbar theo focus của island.
  if (isEmbed && window.parent !== window)
    window.parent.postMessage({type: 'muonroi:focus-changed', focus}, window.location.origin);
}
function setStudioFocus(focus) {
  const shell = $('appShell');
  // Embed: shell luôn ẩn sidebar/topbar; focus chỉ ẩn thêm chrome Studio.
  if (shell) shell.focusMode = isEmbed ? true : focus;
  syncFocusUi(focus);
  if (!focus && document.fullscreenElement)
    document.exitFullscreen().catch(() => {});
}
async function toggleFocusMode(tab) {
  focusTab = tab;
  if (studioFocus) setStudioFocus(false);
  else {
    setStudioFocus(true);
    // Real fullscreen when the browser allows it; focus layout works either way.
    document.documentElement.requestFullscreen?.().catch(() => {});
  }
}
function initFocusMode() {
  const shell = $('appShell');
  $('wfFocus').addEventListener('click', () => toggleFocusMode('workflow'));
  // Host gửi Esc từ shell ngoài: thoát focus, syncFocusUi báo ngược lại.
  window.addEventListener('message', e => {
    if (e.origin !== window.location.origin) return;
    if (e.data?.type === 'muonroi:set-focus' && !e.data.focus && studioFocus)
      setStudioFocus(false);
  });
  shell?.addEventListener('focus-change', e => {
    if (isEmbed) {
      // Esc trong shell tắt focus của shell: bật lại ngay để sidebar/
      // topbar không lộ ra trong khung host, đồng thời thoát focus Studio.
      if (!e.detail.focus) { shell.focusMode = true; if (studioFocus) setStudioFocus(false); }
      return;
    }
    if (e.detail.focus !== studioFocus) syncFocusUi(e.detail.focus);
    if (!e.detail.focus && document.fullscreenElement)
      document.exitFullscreen().catch(() => {});
  });
  document.addEventListener('fullscreenchange', () => {
    // Esc in browser fullscreen exits fullscreen without a keydown we can
    // rely on; keep the focus state in sync.
    if (!document.fullscreenElement && studioFocus) setStudioFocus(false);
  });
  // Capture phase: Esc đóng hộp thoại trước, không để shell thoát focus
  // phía sau hộp thoại; không có hộp thoại thì Esc thoát focus mode.
  document.addEventListener('keydown', e => {
    if (e.key !== 'Escape') return;
    if (document.querySelector('.confirm-backdrop')) { e.stopPropagation(); return; }
    if (!$('authModal').hidden) { e.stopPropagation(); closeAuthModal(); }
    else if (!$('promoModal').hidden) { e.stopPropagation(); closePromoWizard(); }
    else if (!$('wizardModal').hidden) { e.stopPropagation(); closeWizard(); }
    else if (!$('aiModal').hidden) { e.stopPropagation(); $('aiModal').hidden = true; }
    else if (studioFocus && !document.fullscreenElement) setStudioFocus(false);
  }, true);
}

export async function init() {
  document.body.dataset.activeTab = embedInitialTab || 'dashboard';
  // ?embed=1: island trong shell Angular (nav/theme/focus/Esc/toast).
  // Esc từ shell đi qua đúng handler capture của island (dialog trước,
  // rồi mới thoát focus) bằng sự kiện phím tổng hợp.
  initEmbed(switchTab, {
    setFocus: focus => setStudioFocus(focus),
    escape: () => document.dispatchEvent(
      new KeyboardEvent('keydown', {key: 'Escape', bubbles: true}))
  });
  await loadUiContract(); // merged contract for the Web Components; silent fallback
  initWorkflowEditor(); // palette/canvas/panel from @muonroi/ui-engine-components
  // Guide: show on first visit, dismissible, reopenable via ? button.
  const dismissed = localStorage.getItem('muonroi-studio-guide-dismissed');
  $('guidePanel').hidden = !!dismissed;
  $('guideClose').addEventListener('click', () => {
    $('guidePanel').hidden = true;
    localStorage.setItem('muonroi-studio-guide-dismissed', '1');
  });
  $('helpBtn').addEventListener('click', () => {
    switchTab('dashboard');
    $('guidePanel').hidden = false;
    $('guidePanel').scrollIntoView({behavior:'smooth'});
  });
  // Trang Ruleset động & phân quyền (tab advanced) tải khi switchTab mở.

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
  $('wfUndo').addEventListener('click', () => {
    const prev = S.undoStack.pop();
    if (!prev) { toast('Chưa có thay đổi nào để hoàn tác.'); return; }
    S.graph = JSON.parse(prev);
    S.canvasDirty = true;
    refreshWorkflow(); toast('Đã hoàn tác.');
  });
  $('wfReset').addEventListener('click', () => loadTemplate(S.templateType));
  $('wfName').addEventListener('input', () => { S.canvasDirty = true; notifyPresence(); });
  // Tải lại/đóng trang khi canvas còn nháp chưa lưu: trình duyệt hỏi lại.
  window.addEventListener('beforeunload', e => {
    if (!S.canvasDirty) return;
    e.preventDefault();
    e.returnValue = 'Canvas còn thay đổi chưa lưu.';
  });
  $('wfSaveDraft').addEventListener('click', () => saveWorkflow('draft'));
  $('wfPublish').addEventListener('click', () => saveWorkflow('published'));
  initFocusMode();
  $('wfSaved').addEventListener('change', e => {
    if (e.target.value) openSavedWorkflow(Number(e.target.value));
  });
  $('wfJsonApply').addEventListener('click', () => {
    try {
      snapshot();
      // The JSON view masks secrets; applying it must not overwrite a
      // secret held in memory (or the stored one) with the mask.
      S.graph = mergeMaskedSecrets(JSON.parse($('wfJson').value), S.graph);
      S.canvasDirty = true;
      S.templateType = S.graph.metadata?.templateType || S.templateType;
      renderSimPanel(); refreshWorkflow();
      toast('Đã áp dụng JSON.');
    } catch (e) { toast('JSON không hợp lệ: ' + e.message); }
  });

  // Data tab
  $('dataSave').addEventListener('click', saveDataRecord);
  $('dataClear').addEventListener('click', () => {
    S.editingRecordId = null; $('dataFormTitle').textContent = 'Thêm mới'; renderDataForm({});
  });
  $('dataDemoNegative').addEventListener('click', async () => {
    S.currentEntity = 'products'; await loadSchemas(); await loadData();
    renderDataForm({name:'Sản phẩm lỗi giá', sku:'BAD-PRICE', price:-5, stock:1, category:'general'});
    toast('Đã điền sản phẩm giá âm — bấm Lưu để xem quy tắc chặn (cần xuất bản quy tắc trước).');
  });

  // PDF tab
  $('pdfPreviewBtn').addEventListener('click', renderPdfPreview);
  $('pdfInvoiceDownload').addEventListener('click', () => downloadOrderDocument('invoice'));
  $('pdfFormDownload').addEventListener('click', () => downloadOrderDocument('form'));
  $('pdfExcelDownload').addEventListener('click', () => downloadOrderDocument('excel'));
  $('pdfWordDownload').addEventListener('click', () => downloadOrderDocument('word'));
  $('pdfSaveDraft').addEventListener('click', () => savePdfTemplate('draft'));
  $('pdfPublish').addEventListener('click', () => savePdfTemplate('published'));
  $('pdfFocus').addEventListener('click', () => toggleFocusMode('pdf'));
  $('pdfDownload').addEventListener('click', async () => {
    await renderPdfPreview();
    if (!S.pdfBlobUrl) return;
    const a = document.createElement('a');
    a.href = S.pdfBlobUrl; a.download = (S.pdfTemplate.documentType || 'invoice') + '.pdf'; a.click();
    toast('Đã tải PDF.');
  });
  ['pdfPageSize','pdfOrientation','pdfMargin','pdfSampleTier'].forEach(id =>
    $(id).addEventListener('change', schedulePdfPreview));
  $('pdfName').addEventListener('input', () => { if (S.pdfTemplate) S.pdfTemplate.name = $('pdfName').value; });
  $('pdfSaved').addEventListener('change', async e => {
    if (!e.target.value) return;
    const saved = await api('/api/studio/pdf-templates/' + e.target.value);
    S.pdfTemplate = saved.template;
    if (!S.pdfTemplate.bands?.length) {
      // normalize flat blocks client-side into reportFooter band
      S.pdfTemplate.bands = Object.keys(BAND_LABELS).map(t => ({id:t, type:t, label:BAND_LABELS[t], controls:[]}));
      S.pdfTemplate.bands.find(b => b.type === 'reportFooter').controls = S.pdfTemplate.blocks || [];
    }
    $('pdfName').value = saved.name;
    S.selectedControlId = null;
    renderBands(); renderPdfProps(); renderPdfPreview();
    toast(`Đã mở mẫu “${saved.name}” phiên bản ${saved.version}.`);
  });
  $('pdfJsonApply').addEventListener('click', () => {
    try {
      S.pdfTemplate = JSON.parse($('pdfJson').value);
      renderBands(); renderPdfProps(); schedulePdfPreview();
      toast('Đã áp dụng JSON mẫu PDF.');
    } catch (e) { toast('JSON không hợp lệ: ' + e.message); }
  });
  $('outboxRefresh').addEventListener('click', loadOutbox);
  $('billingRefresh').addEventListener('click', loadBilling);
  $('runsRefresh').addEventListener('click', () => loadRuns());
  $('logsRefresh').addEventListener('click', () => loadLogs(1));
  $('logLevel').addEventListener('change', () => loadLogs(1));
  $('logType').addEventListener('change', () => loadLogs(1));
  $('logFrom').addEventListener('change', () => loadLogs(1));
  $('logTo').addEventListener('change', () => loadLogs(1));
  $('logsPrev').addEventListener('click', () => loadLogs('prev'));
  $('logsNext').addEventListener('click', () => loadLogs('next'));
  $('logsExportCsv').addEventListener('click', () => exportLogs('csv'));
  $('logsExportJson').addEventListener('click', () => exportLogs('json'));
  $('logSearch').addEventListener('input', debounce(() => loadLogs(1), 350));
  $('logAuto').addEventListener('change', e => {
    clearInterval(S.logAutoTimer);
    if (e.target.checked) S.logAutoTimer = setInterval(loadLogs, 5000);
  });
  initPromoWizard();
  // Bộ đơn mẫu trong editor: so graph trên canvas với bản đang chạy thật.
  mountGoldenPanel($('editorGolden'), {
    getGraph: () => S.graph,
    draftLabel: 'quy trình tính giá đang sửa trên canvas'
  });
  $('heroPromo').addEventListener('click', openPromoWizard);
  $('demoPromo').addEventListener('click', openPromoWizard);
  $('wfPromoWizard').addEventListener('click', openPromoWizard);
  $('heroCreate').addEventListener('click', openWizard);
  $('wfCreateNew').addEventListener('click', openWizard);
  $('heroAi').addEventListener('click', openAiModal);
  $('wfAiBuild').addEventListener('click', openAiModal);
  $('wizardClose').addEventListener('click', closeWizard);
  $('wizardBack').addEventListener('click', () => {
    if (S.wizardState.step > 1) { S.wizardState.step--; renderWizardStep(); }
  });
  $('wizardNext').addEventListener('click', () => {
    if (S.wizardState.step < 3) { S.wizardState.step++; renderWizardStep(); }
    else finishWizard();
  });
  $('wizardSkip').addEventListener('click', () => {
    S.wizardState.startFrom = 'blank';
    finishWizard();
  });
  $('aiClose').addEventListener('click', () => { $('aiModal').hidden = true; });
  $('aiBuildBtn').addEventListener('click', buildWithAi);
  document.querySelectorAll('[data-ai-example]').forEach(b =>
    b.addEventListener('click', () => { $('aiPrompt').value = b.dataset.aiExample; }));

  // SaaS shell (sidebar/topbar/user menu from @muonroi/ui-engine-components)
  // wraps the Studio; dashboard/admin load real /api/admin/* data.
  initShell(switchTab);
  // Đăng nhập/đăng xuất đổi shop: dropdown "Đã lưu" + "Quy trình của tôi"
  // phải tải lại theo shop mới, không giữ danh sách shop cũ (P5-C).
  window.addEventListener('muonroi-auth', () => {
    loadSavedWorkflows(); loadMyWorkflows();
  });
  initCredentials();
  // Đăng nhập (không tự mở hộp) + huy hiệu bản quyền. Lỗi ở từng phần
  // không được làm kẹt trạng thái "Đang kiểm tra…" của phần còn lại.
  try { await initAuth(); }
  catch { toast('Chưa kiểm tra được đăng nhập — bạn vẫn xem và chạy thử được.', 7000); }
  initRealtime(); // presence + run progress (no-op when logged out)
  loadDashboard();
  try { await loadUiActivation(); } catch { /* huy hiệu đã có trạng thái dự phòng */ }

  try {
    const templateList = await api('/api/studio/workflow-templates');
    S.templates = Object.fromEntries(templateList.map(t => [t.key, t]));
  } catch { toast('Chưa tải được mẫu quy trình từ máy chủ. Hãy tải lại trang sau ít phút.', 7000); }
  try { await loadSchemas(); }
  catch { $('dataTable').innerHTML = '<p class="muted">Chưa tải được dữ liệu. Hãy tải lại trang sau ít phút.</p>'; }
  try {
    const pdfDefault = await api('/api/studio/pdf-templates/default');
    S.pdfTemplate = pdfDefault.template;
    renderFieldList(); renderBands(); renderPdfProps();
  } catch { toast('Chưa tải được mẫu PDF mặc định từ máy chủ.', 7000); }
  await loadTemplate('pricing');
  loadSavedWorkflows(); loadSavedPdfTemplates(); loadData(); loadOutbox(); loadMyWorkflows();
  const deepLinkId = new URLSearchParams(location.search).get('workflow');
  if (deepLinkId) {
    switchTab('workflow');
    try { await openSavedWorkflow(Number(deepLinkId)); }
    catch { toast('Không mở được quy trình từ liên kết — có thể đã bị xoá.'); }
  } else if (embedInitialTab) {
    switchTab(embedInitialTab);
  }
}
initApiKeyField();
document.addEventListener('DOMContentLoaded', () => init().catch(e => {
  toast('Lỗi khởi tạo: ' + e.message + ' — hãy tải lại trang.', 9000);
  for (const id of ['dashboardBody', 'billingBody', 'adminBody', 'credentialsBody'])
    if ($(id)?.textContent.includes('Đang kiểm tra'))
      $(id).innerHTML = '<p class="muted">Chưa tải được nội dung. Hãy tải lại trang sau ít phút.</p>';
  if ($('authArea')?.textContent.includes('Đang kiểm tra'))
    $('authArea').innerHTML = '<button class="btn small secondary" type="button" onclick="location.reload()">Tải lại trang</button>';
}));
