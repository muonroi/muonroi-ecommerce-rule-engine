/* Muonroi Studio — Templates, save/publish, My Workflows.
   Split from the former wwwroot/studio.js; user-facing strings stay Vietnamese. */
import { S } from './state.js';
import { api, client, handleApiKeyError, currentTenantId } from './api.js';
import { ensureNodesVisible, fitToView, refreshUiOptions, refreshWorkflow } from './workflow-editor.js';
import { icon } from './icons.js';
import { switchTab } from './main.js';
import { notifyPresence } from './embed.js';
import { loadRuns } from './runs-logs.js';
import { factsFromRows, renderSimPanel } from './simulation.js';
import { $, confirmDialog, esc, fmtDateTime, promptDialog, toast } from './util.js';
import { SECRET_MASK, webhookAuthHeaders } from './workflow-utils.js';

/* ───────────────────────── Templates / save / load ───────────────────────── */
export async function loadTemplate(key, name) {
  const tpl = S.templates[key];
  if (!tpl) return;
  S.graph = JSON.parse(JSON.stringify(tpl.graph));
  S.templateType = key;
  S.selectedNodeId = null; S.selectedEdgeIdx = -1; S.simResult = null;
  S.genericResult = null; S.campaignResult = null; S.undoStack = [];
  if (key === 'advanced') {
    // The advanced template loops over items and branches on total; make
    // sure its sample facts are present even if the user edited/deleted
    // the default rows earlier.
    for (const [factKey, factValue] of [['items', '[100000,200000,300000]'], ['total', '600000']]) {
      const row = S.sampleFacts.find(r => r.key.trim() === factKey);
      if (row) row.value = factValue;
      else S.sampleFacts.push({key: factKey, value: factValue});
    }
  }
  $('wfName').value = name || tpl.title;
  S.currentDescription = '';
  S.lastSavedWorkflow = null;
  // Mở mẫu chỉ dựng trên canvas: chưa tạo/lưu quy trình, chưa tính
  // hạn mức. Chỉ khi bấm Lưu nháp/Xuất bản mới tính một quy trình.
  const note = $('wfTemplateNote');
  if (note) {
    note.textContent = `Đang mở mẫu “${name || tpl.title}” trên canvas — chưa lưu nên chưa tính vào hạn mức quy trình. ` +
      'Chỉ khi bạn bấm Lưu nháp hoặc Xuất bản, quy trình mới được tạo và tính hạn mức.';
    note.hidden = false;
  }
  S.loadedWorkflowVersion = null;
  $('publishInfo').hidden = true;
  $('aiBanner').hidden = true;
  renderSimPanel();
  refreshWorkflow();
  fitToView();
}
export async function loadSavedWorkflows(selectId) {
  try {
    const list = await client().workflows.list();
    const keep = selectId ?? $('wfSaved').value;
    $('wfSaved').innerHTML = '<option value="">— chọn để mở —</option>' +
      list.map(w => `<option value="${w.id}">${esc(w.name)} · v${w.version} · ${w.status === 'published' ? 'đã xuất bản' : 'nháp'}</option>`).join('');
    if (keep && list.some(w => String(w.id) === String(keep)))
      $('wfSaved').value = String(keep);
  } catch { /* optional */ }
}
async function warnQuotaBeforeCreate(actionLabel) {
  // Cảnh báo TRƯỚC khi tạo quy trình mới khi hạn mức sắp hết/đã hết;
  // lỗi đọc gói (host/chưa đăng nhập) thì không chặn thao tác.
  try {
    const me = await api('/api/billing/me');
    const max = me.plan?.maxWorkflows;
    const used = me.usage?.workflows ?? 0;
    if (max == null || used < max - 1) return true;
    return await confirmDialog({
      title: used >= max ? 'Đã hết hạn mức quy trình' : 'Sắp hết hạn mức quy trình',
      message: used >= max
        ? `Shop đã dùng ${used}/${max} quy trình của gói ${me.plan?.nameVi || ''}. ` +
          `${actionLabel} sẽ bị máy chủ chặn. Hãy nâng gói ở mục Gói & thanh toán, ` +
          'hoặc xoá/đổi tên quy trình cũ. Lưu phiên bản mới của quy trình đã có thì không tính thêm.'
        : `Shop đã dùng ${used}/${max} quy trình của gói ${me.plan?.nameVi || ''}. ` +
          `${actionLabel} sẽ dùng suất cuối cùng.`,
      confirmLabel: used >= max ? 'Vẫn thử' : 'Tiếp tục',
      cancelLabel: 'Huỷ'});
  } catch { return true; }
}

export async function saveWorkflow(status) {
  const name = $('wfName').value.trim() || 'Quy trình của tôi';
  const isNewWorkflow = !S.lastSavedWorkflow || S.lastSavedWorkflow.name !== name;
  if (isNewWorkflow && !await warnQuotaBeforeCreate(
      status === 'published' ? 'Xuất bản quy trình mới này' : 'Lưu quy trình mới này')) return;
  try {
    const saved = await client().workflows.save({
      tenantId: currentTenantId(), name: $('wfName').value.trim() || 'Quy trình của tôi',
      description: S.currentDescription || null, status, graph: S.graph,
      expectedVersion: S.loadedWorkflowVersion ?? undefined});
    S.lastSavedWorkflow = saved;
  notifyPresence();
    notifyPresence(); // island: shell hiện đúng workflow đang sửa
    S.loadedWorkflowVersion = saved.version;
    const note = $('wfTemplateNote');
    if (note) note.hidden = true;
    toast(status === 'published'
      ? `Đã xuất bản “${saved.name}” (phiên bản ${saved.version}). Quy tắc bắt đầu áp dụng thật.`
      : `Đã lưu nháp “${saved.name}” (phiên bản ${saved.version}).`);
    $('aiBanner').hidden = true;
    ensureNodesVisible(); // lưu không nhảy zoom, chỉ fit lại nếu canvas trống
    renderPublishInfo(saved, status);
    // Dropdown “đã lưu” + dropdown quy trình con (uiOptions) cập nhật ngay
    // sau lưu/xuất bản, không chờ mở lại tab hay reload trang.
    await Promise.all([loadSavedWorkflows(saved.id), loadMyWorkflows(),
      refreshUiOptions(true)]);
  } catch (e) {
    if (e?.status === 409) {
      toast('Không lưu được: ' + e.message, 10000);
      const banner = $('rtBanner');
      if (banner) {
        banner.innerHTML = '<strong>Đã có phiên bản mới hơn trên máy chủ.</strong> ' +
          'Hãy mở lại workflow từ danh sách “Đã lưu” để lấy bản mới nhất, rồi áp dụng lại thay đổi của bạn.';
        banner.hidden = false;
      }
    } else handleApiKeyError(e, 'Không lưu được');
  }
}
export function renderPublishInfo(saved, status) {
  const box = $('publishInfo');
  const parts = [];
  if (saved.webhookPath) {
    const url = location.origin + saved.webhookPath;
    parts.push(status === 'published'
      ? `<strong>${icon('link', 15)} Địa chỉ webhook của bạn</strong> — đưa cho hệ thống khác để họ gửi dữ liệu vào:
         <code id="webhookUrl">${esc(url)}</code>
         <button class="btn secondary small" id="copyWebhook">${icon('copy', 14)} Sao chép địa chỉ</button>
         <button class="btn secondary small" id="testWebhook">${icon('send', 14)} Gửi thử dữ liệu mẫu</button>
         <span class="muted">Gửi thử sẽ chạy quy trình thật với dữ liệu mẫu ở cột phải và ghi vào Lịch sử chạy.</span>`
      : `<strong>${icon('link', 15)} Webhook</strong> sẽ hoạt động tại <code>${esc(url)}</code> sau khi bạn bấm <b>Xuất bản</b>.`);
  }
  if (saved.nextRunAtUtc)
    parts.push(`<strong>${icon('clock', 15)} Lịch đã kích hoạt.</strong> Lượt chạy tới:
      <b>${esc(fmtDateTime(saved.nextRunAtUtc))}</b> (giờ Việt Nam).`);
  if (!parts.length) { box.hidden = true; box.innerHTML = ''; return; }
  box.innerHTML = parts.join('<hr style="border:0;border-top:1px solid #cfe3d4;margin:10px 0"/>');
  box.hidden = false;
  $('copyWebhook')?.addEventListener('click', async () => {
    try { await navigator.clipboard.writeText(location.origin + saved.webhookPath); toast('Đã sao chép địa chỉ webhook.'); }
    catch { toast('Không sao chép tự động được — hãy bôi đen địa chỉ và copy tay.'); }
  });
  $('testWebhook')?.addEventListener('click', async () => {
    const secret = S.graph.nodes.find(n => n.type === 'webhook-trigger')?.config?.secret;
    if (secret === SECRET_MASK) {
      toast('Khoá bí mật đã lưu không hiện lại trong trình duyệt nên không gửi thử từ đây được. ' +
        'Hãy gửi thử từ hệ thống của bạn, hoặc tạo khoá ngẫu nhiên mới trong bước Nhận webhook rồi xuất bản lại.', 10000);
      return;
    }
    try {
      const bodyText = JSON.stringify(factsFromRows());
      const res = await fetch(saved.webhookPath, {method:'POST',
        headers: {'Content-Type':'application/json',
          ...(await webhookAuthHeaders(secret, bodyText))},
        body: bodyText});
      const data = await res.json().catch(() => ({}));
      if (!res.ok) throw new Error(data.error || ('Lỗi ' + res.status));
      toast(`Đã chạy: ${data.status === 'success' ? 'thành công' : data.status}. Xem từng bước ở Lịch sử chạy.`);
      switchTab('runs');
      loadRuns(data.runId);
    } catch (e) { toast('Gửi thử không được: ' + e.message); }
  });
}

/* ───────────────────────── My Workflows ───────────────────────── */
export const TRIGGER_LABELS = {webhook:'Webhook', schedule:'Theo lịch', crud:'Dữ liệu thay đổi',
  manual:'Chạy tay', pricing:'Tính giá', campaign:'Campaign'};
export async function loadMyWorkflows() {
  try {
    const list = await client().workflows.list();
    $('myWorkflows').innerHTML = list.length
      ? `<div class="table-wrap"><table><tr><th>Tên</th><th>Bắt đầu bằng</th><th>Trạng thái</th><th>Phiên bản</th><th>Cập nhật</th><th></th></tr>
        ${list.map(w => `<tr>
          <td><strong>${esc(w.name)}</strong>
            ${w.createdBy === 'agent' ? `<span class="agent-badge" title="Do agent ${esc(w.agentName || '')} tạo — bạn duyệt rồi xuất bản">${icon('bot', 13)} Agent tạo</span>` : ''}
            ${w.description ? `<br/><span class="muted">${esc(w.description)}</span>` : ''}</td>
          <td>${esc(TRIGGER_LABELS[w.triggerType] || w.triggerType || '—')}
            ${w.nextRunAtUtc ? `<br/><span class="muted">chạy tới ${esc(fmtDateTime(w.nextRunAtUtc))} (giờ Việt Nam)</span>` : ''}</td>
          <td>${w.status === 'published' ? '<span class="run-badge ok">Đã xuất bản</span>' : '<span class="run-badge skipped">Nháp</span>'}</td>
          <td>v${w.version}</td>
          <td>${esc(fmtDateTime(w.updatedAt || w.createdAt))}</td>
          <td style="white-space:nowrap">
            <button class="btn secondary small" data-wf-open="${w.id}">Mở</button>
            <button class="btn secondary small" data-wf-dup="${w.id}">Nhân bản</button>
            <button class="btn secondary small" data-wf-rename="${w.id}" data-wf-name="${esc(w.name)}">Đổi tên</button>
            <button class="btn secondary small" data-wf-del="${w.id}" data-wf-name="${esc(w.name)}">Xoá</button>
          </td></tr>`).join('')}</table></div>`
      : '<p class="muted">Chưa có quy trình nào. Bấm “Tạo workflow mới” để dựng cái đầu tiên.</p>';
    $('myWorkflows').querySelectorAll('[data-wf-open]').forEach(b =>
      b.addEventListener('click', () => openSavedWorkflow(Number(b.dataset.wfOpen))));
    $('myWorkflows').querySelectorAll('[data-wf-dup]').forEach(b =>
      b.addEventListener('click', async () => {
        if (!await warnQuotaBeforeCreate('Nhân bản quy trình này')) return;
        try {
          const copy = await client().workflows.duplicate(b.dataset.wfDup);
          toast(`Đã nhân bản thành “${copy.name}” (bản nháp).` + (copy.secretCleared
            ? ' Bản sao không kế thừa khoá bí mật webhook — hãy mở bản sao, tạo khoá ngẫu nhiên mới rồi mới xuất bản.'
            : ''), copy.secretCleared ? 10000 : undefined);
          await Promise.all([loadMyWorkflows(), loadSavedWorkflows(), refreshUiOptions(true)]);
        } catch (e) { toast('Không nhân bản được: ' + e.message); }
      }));
    $('myWorkflows').querySelectorAll('[data-wf-rename]').forEach(b =>
      b.addEventListener('click', async () => {
        const name = await promptDialog({title: 'Đổi tên quy trình',
          message: 'Tên mới cho quy trình:', initial: b.dataset.wfName, confirmLabel: 'Đổi tên'});
        if (!name || name.trim() === b.dataset.wfName) return;
        try {
          await client().workflows.rename(b.dataset.wfRename, name.trim());
          toast('Đã đổi tên quy trình.');
          await Promise.all([loadMyWorkflows(), loadSavedWorkflows(), refreshUiOptions(true)]);
        } catch (e) { toast('Không đổi tên được: ' + e.message); }
      }));
    $('myWorkflows').querySelectorAll('[data-wf-del]').forEach(b =>
      b.addEventListener('click', async () => {
        if (!await confirmDialog({title: `Xoá quy trình “${b.dataset.wfName}”?`,
          message: 'Mọi phiên bản của quy trình sẽ bị xoá. Lịch sử chạy vẫn được giữ.',
          confirmLabel: 'Xoá', danger: true})) return;
        try {
          await client().workflows.delete(b.dataset.wfDel);
          toast('Đã xoá workflow.');
          await Promise.all([loadMyWorkflows(), loadSavedWorkflows(), refreshUiOptions(true)]);
        } catch (e) { toast('Không xoá được: ' + e.message); }
      }));
  } catch (e) { $('myWorkflows').textContent = e.message; }
}
export async function openSavedWorkflow(id) {
  const saved = await client().workflows.get(id);
  S.graph = saved.graph;
  S.templateType = S.graph.metadata?.templateType || 'blank';
  S.currentDescription = saved.description || '';
  S.lastSavedWorkflow = saved;
  S.loadedWorkflowVersion = saved.version;
  S.selectedNodeId = null; S.selectedEdgeIdx = -1;
  S.simResult = null; S.genericResult = null; S.campaignResult = null; S.undoStack = [];
  $('wfName').value = saved.name;
  const note = $('wfTemplateNote');
  if (note) note.hidden = true;
  $('aiBanner').hidden = true;
  renderSimPanel();
  refreshWorkflow();
  renderPublishInfo(saved, saved.status);
  switchTab('workflow');
  fitToView();
  toast(`Đã mở “${saved.name}” phiên bản ${saved.version} (${saved.status === 'published' ? 'đã xuất bản' : 'nháp'}).`);
}
