/* Muonroi Studio — Create-workflow wizard + AI builder + agent panel.
   Split from the former wwwroot/studio.js; user-facing strings stay Vietnamese. */
import { S } from './state.js';
import { api } from './api.js';
import { fitToView, refreshWorkflow } from './workflow-editor.js';
import { fieldHtml } from './workflow-utils.js';
import { icon } from './icons.js';
import { switchTab } from './main.js';
import { renderSimPanel } from './simulation.js';
import { $, esc, toast } from './util.js';
import { confirmDiscardCanvasDraft, ensureQuotaForNewWorkflow, loadTemplate } from './workflows.js';

/* ───────────────────────── Create-workflow wizard ───────────────────────── */

export const WIZARD_TRIGGERS = [
  ['manual','Bấm chạy tay','Bạn bấm nút thì workflow chạy. Hợp để thử nghiệm và việc thủ công.'],
  ['webhook','Webhook từ hệ thống khác','Website/app khác gửi dữ liệu tới địa chỉ riêng của workflow.'],
  ['schedule','Theo lịch','Tự chạy mỗi X phút, mỗi giờ, hằng ngày hoặc hằng tuần.'],
  ['crud','Khi dữ liệu thay đổi','Chạy khi tạo/sửa/xoá sản phẩm, khách hàng, đơn hàng…'],
  ['pricing','Khi tính giá đơn hàng','Quy trình tính giá: giảm giá, coupon, vận chuyển, thuế, rủi ro.']
];
export async function openWizard() {
  // Đầy hạn mức thì chặn ngay từ đầu, không mở wizard rồi chặn lúc lưu.
  if (!await ensureQuotaForNewWorkflow('Tạo workflow mới')) return;
  S.wizardState = {step: 1, name: '', description: '', trigger: 'webhook', startFrom: 'blank'};
  $('wizardModal').hidden = false;
  renderWizardStep();
}
export function closeWizard() { $('wizardModal').hidden = true; }
export function renderWizardStep() {
  const w = S.wizardState;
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
      ['automation','Mẫu automation đơn mới','Đơn mới trong Dữ liệu hoặc webhook → điều kiện → thông báo.'],
      ['schedule','Mẫu theo lịch','Mỗi ngày 9 giờ sáng nhắc việc.'],
      ['crud','Mẫu quy tắc dữ liệu','Kiểm tra giá sản phẩm, cộng phí đóng gói hàng thời trang.'],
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
export async function finishWizard() {
  const w = S.wizardState;
  closeWizard();
  switchTab('workflow');
  if (w.startFrom !== 'blank' && w.trigger !== 'pricing') {
    if (!await loadTemplate(w.startFrom, w.name.trim() || undefined)) return;
  } else if (w.trigger === 'pricing') {
    if (!await loadTemplate('pricing', w.name.trim() || undefined)) return;
  } else {
    if (!await confirmDiscardCanvasDraft('Tạo canvas trống mới')) return;
    // Truly blank canvas with only the chosen trigger node.
    const triggerNode = {
      manual: {type:'trigger', label:'Bắt đầu', config:{triggerKind:'manual'}},
      webhook: {type:'webhook-trigger', label:'Đơn mới trong Dữ liệu hoặc webhook', config:{triggerSource:'both', dataEntity:'orders', secret:''}},
      schedule: {type:'schedule-trigger', label:'Chạy theo lịch',
        config:{scheduleKind:'daily', time:'09:00', everyMinutes:30, weekday:1, cron:'0 9 * * *', timezone:'Asia/Ho_Chi_Minh'}},
      crud: {type:'trigger', label:'Khi tạo Sản phẩm',
        config:{triggerKind:'crud', entity:'products', operation:'Create', timing:'Before'}}
    }[w.trigger];
    S.graph = {
      workflow: 'workflow-moi',
      metadata: {schema:'mui.engine.v2', templateType: w.trigger === 'crud' ? 'crud' : 'automation'},
      nodes: [{id:'start', type:triggerNode.type, label:triggerNode.label, order:10,
        x:60, y:180, config:triggerNode.config, metadata:{}}],
      edges: []
    };
    S.templateType = w.trigger === 'crud' ? 'crud' : 'automation';
    S.selectedNodeId = 'start'; S.selectedEdgeIdx = -1;
    S.simResult = null; S.genericResult = null; S.campaignResult = null; S.undoStack = [];
    S.canvasDirty = true; // canvas trống mới dựng, chưa lưu
    $('wfName').value = w.name.trim() || 'Workflow mới của tôi';
    renderSimPanel();
    refreshWorkflow();
    fitToView();
  }
  S.currentDescription = w.description.trim();
  S.lastSavedWorkflow = null;
  $('publishInfo').hidden = true;
  toast('Canvas đã sẵn sàng. Kéo bước tiếp theo từ danh sách bên trái, rồi kéo nút ● để nối các bước.');
  document.querySelector('.studio-grid')?.scrollIntoView({behavior:'smooth', block:'start'});
}

/* ───────────────────────── AI builder + external agent ───────────────────────── */
export async function openAiModal() {
  $('aiModal').hidden = false;
  renderAgentPanel();
  try {
    const status = await api('/api/studio/ai/status');
    $('aiStatus').innerHTML = status.configured
      ? '<p class="muted">AI đã bật trong app. Mô tả xong bấm “AI dựng workflow”.</p>'
      : `<div class="issue warning" style="background:#fff3cd;border-radius:10px;padding:11px">
          <strong>Chưa bật AI trong app.</strong> Admin thêm biến <b>AI_API_KEY</b> vào
          biến môi trường của máy chủ (tuỳ chọn <b>AI_BASE_URL</b>, <b>AI_MODEL</b>) rồi tải lại trang.
          Trong lúc chờ, bạn vẫn có thể nhờ agent bên ngoài ở mục “Nhờ agent bên ngoài” bên dưới, hoặc tự kéo thả.</div>`;
    $('aiBuildBtn').disabled = !status.configured;
  } catch { $('aiStatus').innerHTML = ''; }
}
export function renderAgentPanel() {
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
      <li>Quản trị đặt biến <b>AgentApiKey</b> (một chuỗi bí mật tự chọn) trong biến môi trường của máy chủ.</li>
      <li>Bạn sao chép đoạn hướng dẫn dưới đây, dán vào agent của bạn kèm khoá và mô tả việc muốn làm.</li>
      <li>Agent tạo <b>bản nháp</b>; bạn mở lên kiểm tra rồi bấm Xuất bản. Workflow do agent tạo
        có nhãn <span class="agent-badge">${icon('bot', 13)} Agent tạo</span> trong “Quy trình của tôi”.</li>
    </ol>
    <p class="muted">Địa chỉ Agent API: <code>${esc(base)}/api/agent/manifest</code></p>
    <code class="agent-prompt" id="agentPrompt">${esc(prompt)}</code>
    <button class="btn secondary small" id="copyAgentPrompt">${icon('copy', 14)} Sao chép hướng dẫn cho agent</button>`;
  $('copyAgentPrompt').addEventListener('click', async () => {
    try { await navigator.clipboard.writeText(prompt); toast('Đã sao chép — dán vào agent của bạn nhé.'); }
    catch { toast('Không sao chép tự động được — hãy bôi đen đoạn hướng dẫn và copy tay.'); }
  });
}
export async function buildWithAi() {
  const prompt = $('aiPrompt').value.trim();
  if (!prompt) { toast('Hãy mô tả workflow bạn muốn bằng một hai câu.'); return; }
  $('aiBuildBtn').disabled = true;
  $('aiBuildBtn').textContent = 'AI đang dựng…';
  try {
    const result = await api('/api/studio/ai/build-workflow',
      {method:'POST', body: JSON.stringify({prompt})});
    if (!result.configured) { openAiModal(); return; }
    if (!result.graph) throw new Error(result.error || 'AI không dựng được workflow.');
    if (!await confirmDiscardCanvasDraft('Mở bản nháp AI vừa dựng')) return;
    $('aiModal').hidden = true;
    switchTab('workflow');
    S.graph = result.graph;
    S.templateType = S.graph.metadata?.templateType || 'automation';
    S.currentDescription = result.description || '';
    S.lastSavedWorkflow = null;
    S.selectedNodeId = null; S.selectedEdgeIdx = -1;
    S.simResult = null; S.genericResult = null; S.campaignResult = null; S.undoStack = [];
    S.canvasDirty = true; // nháp AI dựng, chưa lưu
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
