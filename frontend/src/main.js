/* Muonroi Studio — Navigation, demos, init wiring. Entry point.
   Split from the former wwwroot/studio.js; user-facing strings stay Vietnamese. */
import { S } from './state.js';
import { api, initApiKeyField, loadUiActivation } from './api.js';
import { initAuth } from './auth.js';
import { fitToView, initWorkflowEditor, refreshUiOptions, refreshWorkflow, renderWizard } from './workflow-editor.js';
import { loadData, loadSchemas, renderDataForm, saveDataRecord } from './data.js';
import { cart, loadUiContract, snapshot } from './workflow-utils.js';
import { BAND_LABELS, loadSavedPdfTemplates, renderBands, renderFieldList, renderPdfPreview, renderPdfProps, savePdfTemplate, schedulePdfPreview } from './pdf-designer.js';
import { loadLogs, loadOutbox, loadRuns } from './runs-logs.js';
import { initCredentials, loadCredentials } from './credentials.js';
import { renderSimPanel, runPricingSim } from './simulation.js';
import { initShell, loadAdmin, loadDashboard, setShellTitle } from './shell-dashboard.js';
import { $, debounce, toast } from './util.js';
import { buildWithAi, closeWizard, finishWizard, openAiModal, openWizard, renderWizardStep } from './wizard-ai.js';
import { loadMyWorkflows, loadSavedWorkflows, loadTemplate, openSavedWorkflow, saveWorkflow } from './workflows.js';
import { loadBilling } from './billing.js';
import { loadRuleDepth } from './rule-depth.js';
import { initRealtime, setPresenceContext } from './realtime.js';
import { icon } from './icons.js';

/* ───────────────────────── Navigation / demo / init ───────────────────────── */
let workflowFitted = false;
export function switchTab(name) {
  document.querySelectorAll('.tab').forEach(t => t.classList.toggle('active', t.dataset.tab === name));
  document.querySelectorAll('.tab-panel').forEach(p =>
    p.classList.toggle('active', p.id === 'tab-' + name));
  setShellTitle(name);
  setPresenceContext(name);
  // The initial template load fits while the workflow tab is hidden; refit
  // once with the real canvas size when the user first opens the tab.
  if (name === 'workflow' && !workflowFitted) { workflowFitted = true; fitToView(); }
  if (name === 'workflow') refreshUiOptions(true); // fresh table/template options
  if (name === 'dashboard') loadDashboard();
  if (name === 'credentials') loadCredentials();
  if (name === 'admin') { loadAdmin(); loadRuleDepth(); }
  if (name === 'billing') loadBilling();
  if (name === 'outbox') loadOutbox();
  if (name === 'runs') loadRuns();
  if (name === 'logs') loadLogs();
  if (name === 'data') loadData();
  if (name === 'pdf') renderPdfPreview();
}
export async function startChoice(choice) {
  if (choice === 'pdf') { switchTab('pdf'); renderPdfPreview(); return; }
  switchTab('workflow');
  await loadTemplate(choice);
  document.querySelector('.studio-grid')?.scrollIntoView({behavior:'smooth', block:'start'});
}
export async function runDemo(demo) {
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
    const node = S.graph.nodes.find(n => n.type === 'customDiscount');
    if (node) { node.config = {mode:'percent', value:10, minSubtotal:0, requiredTier:''}; S.selectedNodeId = node.id; }
    Object.assign(cart, {tier:'vip', unitPrice:600, quantity:1, stock:5, coupon:'WELCOME10'});
    renderSimPanel(); refreshWorkflow();
    setTimeout(() => runPricingSim(true), 500);
  }
  else if (demo === 'automation') {
    switchTab('workflow');
    await loadTemplate('automation', 'Automation: webhook → gọi API');
    toast('Đây là mẫu automation. Bấm Xuất bản để nhận địa chỉ webhook, rồi Gửi thử dữ liệu mẫu.');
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
function syncFocusUi(focus) {
  document.body.classList.toggle('focus-mode', focus);
  for (const id of ['wfFocus', 'pdfFocus']) {
    const btn = $(id);
    if (btn) btn.innerHTML = focus
      ? `${icon('minimize', 15)} Thoát tập trung (Esc)`
      : `${icon('maximize', 15)} Toàn màn hình / Tập trung`;
  }
  if (focus && focusTab === 'workflow') fitToView();
}
async function toggleFocusMode(tab) {
  focusTab = tab;
  const shell = $('appShell');
  if (!shell) return;
  if (shell.focusMode) {
    shell.focusMode = false;
    if (document.fullscreenElement) document.exitFullscreen().catch(() => {});
  } else {
    shell.focusMode = true;
    // Real fullscreen when the browser allows it; focus layout works either way.
    document.documentElement.requestFullscreen?.().catch(() => {});
  }
}
function initFocusMode() {
  const shell = $('appShell');
  $('wfFocus').addEventListener('click', () => toggleFocusMode('workflow'));
  shell?.addEventListener('focus-change', e => {
    syncFocusUi(e.detail.focus);
    if (!e.detail.focus && document.fullscreenElement)
      document.exitFullscreen().catch(() => {});
  });
  document.addEventListener('fullscreenchange', () => {
    // Esc in browser fullscreen exits fullscreen without a keydown we can
    // rely on; keep the shell focus state in sync.
    if (!document.fullscreenElement && shell?.focusMode) shell.focusMode = false;
  });
}

export async function init() {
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
  $('wfUndo').addEventListener('click', () => {
    const prev = S.undoStack.pop();
    if (!prev) { toast('Chưa có thay đổi nào để hoàn tác.'); return; }
    S.graph = JSON.parse(prev);
    refreshWorkflow(); toast('Đã hoàn tác.');
  });
  $('wfReset').addEventListener('click', () => loadTemplate(S.templateType));
  $('wfSaveDraft').addEventListener('click', () => saveWorkflow('draft'));
  $('wfPublish').addEventListener('click', () => saveWorkflow('published'));
  initFocusMode();
  $('wfSaved').addEventListener('change', e => {
    if (e.target.value) openSavedWorkflow(Number(e.target.value));
  });
  $('wfJsonApply').addEventListener('click', () => {
    try {
      snapshot();
      S.graph = JSON.parse($('wfJson').value);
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
  $('logsRefresh').addEventListener('click', loadLogs);
  $('logLevel').addEventListener('change', loadLogs);
  $('logSearch').addEventListener('input', debounce(loadLogs, 350));
  $('logAuto').addEventListener('change', e => {
    clearInterval(S.logAutoTimer);
    if (e.target.checked) S.logAutoTimer = setInterval(loadLogs, 5000);
  });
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
  initCredentials();
  // User login (demo account one-click) + license badge/activation token.
  await initAuth();
  initRealtime(); // presence + run progress (no-op when logged out)
  loadDashboard();
  await loadUiActivation();

  const templateList = await api('/api/studio/workflow-templates');
  S.templates = Object.fromEntries(templateList.map(t => [t.key, t]));
  await loadSchemas();
  const pdfDefault = await api('/api/studio/pdf-templates/default');
  S.pdfTemplate = pdfDefault.template;
  renderFieldList(); renderBands(); renderPdfProps();
  await loadTemplate('pricing');
  loadSavedWorkflows(); loadSavedPdfTemplates(); loadData(); loadOutbox(); loadMyWorkflows();
  const deepLinkId = new URLSearchParams(location.search).get('workflow');
  if (deepLinkId) {
    switchTab('workflow');
    try { await openSavedWorkflow(Number(deepLinkId)); }
    catch { toast('Không mở được workflow từ liên kết — có thể đã bị xoá.'); }
  }
}
initApiKeyField();
document.addEventListener('DOMContentLoaded', () => init().catch(e => toast('Lỗi khởi tạo: ' + e.message)));
