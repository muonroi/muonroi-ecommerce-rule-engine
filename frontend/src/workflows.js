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
import { confirmWorkflowPublish } from './rule-analysis.js';

/* ───────────────────────── Templates / save / load ───────────────────────── */
/* Thay graph trên canvas (mở mẫu/mở quy trình đã lưu) khi đang có nháp
   chưa lưu: hỏi trước, không âm thầm xoá công đang sửa (P4-B). */
export async function confirmDiscardCanvasDraft(actionLabel) {
  if (!S.canvasDirty) return true;
  const ok = await confirmDialog({
    title: 'Canvas còn thay đổi chưa lưu',
    message: `Quy trình trên canvas đang có thay đổi chưa lưu. ${actionLabel} sẽ thay ` +
      'toàn bộ canvas và mất các thay đổi đó. Hãy bấm Lưu nháp/Xuất bản trước nếu muốn giữ.',
    confirmLabel: 'Bỏ thay đổi, tiếp tục',
    cancelLabel: 'Ở lại sửa tiếp',
    danger: true});
  if (ok) S.canvasDirty = false;
  return ok;
}

export async function loadTemplate(key, name) {
  const tpl = S.templates[key];
  if (!tpl) return false;
  if (!await confirmDiscardCanvasDraft('Mở mẫu khác')) return false;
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
  S.canvasDirty = false; // mẫu vừa mở, chưa sửa gì
  $('publishInfo').hidden = true;
  $('aiBanner').hidden = true;
  renderSimPanel();
  refreshWorkflow();
  fitToView();
  // Tiêu đề shell ("Đang sửa …") phải đổi theo mẫu vừa mở ngay, không
  // giữ tên quy trình cũ (blind vòng 6: mở mẫu Campaign, tiêu đề cũ).
  notifyPresence();
  return true;
}
/* Nhãn trạng thái nhất quán với dữ liệu thật (P5-C): bản mới nhất là
   nháp nhưng bản cũ đã xuất bản vẫn đang chạy thì nói rõ cả hai, không
   chỉ ghi "Nháp" (Tổng quan/danh sách từng lệch nhau vì chỗ này). */
export function workflowStatusLabel(w) {
  if (!w) return '';
  if (w.status === 'published') return 'đã xuất bản';
  if (w.publishedVersion)
    return `nháp (bản v${w.publishedVersion} đã xuất bản đang chạy)`;
  return 'nháp';
}
/* Chống race nhãn cũ (P6-B, blind vòng 8: xuất bản v2 xong dropdown
   vẫn "v1 · nháp" tới khi reload): nhiều lượt tải danh sách chạy song
   song (lưu/xuất bản, đổi tab, đăng nhập) — lượt bắt đầu trước khi xuất
   bản có thể trả về sau và ghi đè nhãn mới. Chỉ lượt tải MỚI NHẤT được
   vẽ dropdown/bảng; bản vừa lưu được upsert ngay lập tức (đồng bộ)
   trước mọi lượt tải, và thắng mọi dòng cùng tên cũ hơn trong danh
   sách máy chủ trả về. */
let savedListSeq = 0;
let myListSeq = 0;

export async function loadSavedWorkflows(selectId, justSaved = null) {
  const seq = ++savedListSeq;
  // Cập nhật nhãn ngay, không chờ mạng: xoá option cùng tên của phiên
  // bản cũ (khác id) để dropdown không còn "v1 · nháp" bên cạnh v2.
  if (justSaved) {
    upsertSavedOption(justSaved);
    $('wfSaved').value = String(justSaved.id);
  }
  const keep = selectId ?? $('wfSaved').value;
  let list = null;
  try { list = await client().workflows.list(); } catch { /* giữ danh sách cũ */ }
  if (seq !== savedListSeq) return; // có lượt tải mới hơn, bỏ kết quả cũ
  if (!Array.isArray(list)) {
    if (keep) $('wfSaved').value = String(keep);
    return;
  }
  // Bản vừa lưu thắng dòng cùng tên nếu danh sách máy chủ chưa kịp gồm
  // nó hoặc còn giữ phiên bản/trạng thái cũ (cache/tenant lệch).
  if (justSaved) {
    const sameName = list.find(w => w.name === justSaved.name);
    if (!sameName || String(sameName.id) !== String(justSaved.id) ||
        sameName.version !== justSaved.version ||
        sameName.status !== justSaved.status)
      list = [justSaved, ...list.filter(w => w.name !== justSaved.name)];
  }
  $('wfSaved').innerHTML = '<option value="">— chọn để mở —</option>' +
    list.map(w => `<option value="${w.id}" data-wf-name="${esc(w.name)}">${esc(w.name)} · v${w.version} · ${esc(workflowStatusLabel(w))}</option>`).join('');
  if (keep && list.some(w => String(w.id) === String(keep)))
    $('wfSaved').value = String(keep);
}
function upsertSavedOption(saved) {
  const select = $('wfSaved');
  const label = `${saved.name} · v${saved.version} · ${workflowStatusLabel(saved)}`;
  // Bỏ option phiên bản cũ cùng tên (id khác) — mỗi quy trình chỉ một
  // dòng trong dropdown, là bản mới nhất.
  [...select.options]
    .filter(o => o.dataset.wfName === saved.name &&
      String(o.value) !== String(saved.id))
    .forEach(o => o.remove());
  let option = [...select.options].find(o => String(o.value) === String(saved.id));
  if (!option) {
    option = document.createElement('option');
    option.value = String(saved.id);
    select.appendChild(option);
  }
  option.dataset.wfName = saved.name;
  option.textContent = label;
}
/* Hạn mức quy trình (P4-B): đầy quota (vd 5/5 gói Miễn phí) thì chặn
   NGAY TỪ ĐẦU — không mở wizard tạo khuyến mãi/tạo workflow rồi mới chặn
   lúc lưu, và không có nút "Vẫn thử" cho việc chắc chắn bị máy chủ chặn.
   Sắp đầy (còn 1 suất) thì cảnh báo rồi cho tiếp tục. Lỗi đọc gói
   (host/chưa đăng nhập) thì không chặn: khách chưa đăng nhập vẫn chạy
   thử được, lúc lưu máy chủ vẫn là chốt chặn cuối. */
export async function ensureQuotaForNewWorkflow(actionLabel, workflowName) {
  try {
    const me = await api('/api/billing/me');
    const max = me.plan?.maxWorkflows;
    const used = me.usage?.workflows ?? 0;
    if (max == null || used < max - 1) return true;
    if (used >= max) {
      // P6-B: chặn ngay ở giao diện thì máy chủ không thấy thao tác lưu
      // nào — báo lần chặn để máy chủ kiểm tra lại hạn mức và ghi Nhật
      // ký (quota.blocked kèm lý do/hạn mức). Best-effort: lỗi báo cáo
      // không được làm mất hộp thoại chặn.
      try {
        await api('/api/studio/workflows/quota-blocked', {
          method: 'POST',
          body: JSON.stringify({tenantId: currentTenantId(), actionLabel,
            workflowName: workflowName || null})});
      } catch { /* vẫn hiện hộp thoại chặn bên dưới */ }
      const goBilling = await confirmDialog({
        title: `Đã đầy hạn mức quy trình (${used}/${max})`,
        message: `Shop đã dùng ${used}/${max} quy trình của gói ${me.plan?.nameVi || 'hiện tại'} ` +
          `nên chưa ${actionLabel.charAt(0).toLowerCase() + actionLabel.slice(1)} được. ` +
          'Hãy xoá một quy trình cũ ở mục “Quy trình của tôi”, hoặc nâng gói ở mục ' +
          'Gói & thanh toán. Sửa/lưu phiên bản mới của quy trình đã có thì không tính thêm suất.',
        confirmLabel: 'Xem gói & nâng cấp',
        cancelLabel: 'Đóng'});
      if (goBilling) switchTab('billing', {skipDirtyConfirm: true});
      return false;
    }
    return await confirmDialog({
      title: 'Sắp hết hạn mức quy trình',
      message: `Shop đã dùng ${used}/${max} quy trình của gói ${me.plan?.nameVi || ''}. ` +
        `${actionLabel} sẽ dùng suất cuối cùng.`,
      confirmLabel: 'Tiếp tục',
      cancelLabel: 'Huỷ'});
  } catch { return true; }
}
const warnQuotaBeforeCreate = ensureQuotaForNewWorkflow;

export async function saveWorkflow(status) {
  const name = $('wfName').value.trim() || 'Quy trình của tôi';
  const isNewWorkflow = !S.lastSavedWorkflow || S.lastSavedWorkflow.name !== name;
  if (isNewWorkflow && !await warnQuotaBeforeCreate(
      status === 'published' ? 'Xuất bản quy trình mới này' : 'Lưu quy trình mới này',
      name)) return;
  // Kiểm tra tĩnh luật trước xuất bản: cảnh báo thì hỏi (vẫn xuất bản
  // được), xung đột nghiêm trọng thì dừng ở lại sửa. Lưu nháp không hỏi.
  if (status === 'published' && !await confirmWorkflowPublish(S.graph)) return;
  try {
    const saved = await client().workflows.save({
      tenantId: currentTenantId(), name: $('wfName').value.trim() || 'Quy trình của tôi',
      description: S.currentDescription || null, status, graph: S.graph,
      expectedVersion: S.loadedWorkflowVersion ?? undefined});
    S.lastSavedWorkflow = saved;
    S.canvasDirty = false; // vừa lưu xong
  notifyPresence();
    notifyPresence(); // island: shell hiện đúng workflow đang sửa
    S.loadedWorkflowVersion = saved.version;
    const note = $('wfTemplateNote');
    if (note) note.hidden = true;
    toast(status === 'published'
      ? `Đã xuất bản “${saved.name}” (phiên bản ${saved.version}). Quy tắc bắt đầu áp dụng thật.`
      : `Đã lưu nháp “${saved.name}” (phiên bản ${saved.version}).`);
    $('aiBanner').hidden = true;
    // Panel bước (vd trạng thái xuất bản webhook/lịch) phải đổi nhãn
    // ngay theo bản vừa lưu, không chờ chọn lại bước hay reload.
    refreshWorkflow();
    ensureNodesVisible(); // lưu không nhảy zoom, chỉ fit lại nếu canvas trống
    renderPublishInfo(saved, status);
    // Dropdown “đã lưu” + dropdown quy trình con (uiOptions) cập nhật ngay
    // sau lưu/xuất bản, không chờ mở lại tab hay reload trang.
    await Promise.all([loadSavedWorkflows(saved.id, saved), loadMyWorkflows(),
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
      switchTab('runs', {skipDirtyConfirm: true});
      loadRuns(data.runId);
    } catch (e) { toast('Gửi thử không được: ' + e.message); }
  });
}

/* ───────────────────────── My Workflows ───────────────────────── */
export const TRIGGER_LABELS = {webhook:'Webhook từ hệ thống khác', schedule:'Theo lịch',
  crud:'Dữ liệu thay đổi', manual:'Chạy tay', pricing:'Tính giá', campaign:'Campaign',
  data:'Đơn/dữ liệu mới trong Dữ liệu', 'data+webhook':'Đơn mới trong Dữ liệu + webhook'};
export async function loadMyWorkflows() {
  const seq = ++myListSeq;
  try {
    const list = await client().workflows.list();
    if (seq !== myListSeq) return; // lượt tải cũ hơn, không ghi đè nhãn mới
    $('myWorkflows').innerHTML = list.length
      ? `<div class="table-wrap"><table><tr><th>Tên</th><th>Bắt đầu bằng</th><th>Trạng thái</th><th>Phiên bản</th><th>Cập nhật</th><th></th></tr>
        ${list.map(w => `<tr>
          <td><strong>${esc(w.name)}</strong>
            ${w.createdBy === 'agent' ? `<span class="agent-badge" title="Do agent ${esc(w.agentName || '')} tạo — bạn duyệt rồi xuất bản">${icon('bot', 13)} Agent tạo</span>` : ''}
            ${w.description ? `<br/><span class="muted">${esc(w.description)}</span>` : ''}</td>
          <td>${esc(TRIGGER_LABELS[w.triggerType] || w.triggerType || '—')}
            ${w.nextRunAtUtc ? `<br/><span class="muted">chạy tới ${esc(fmtDateTime(w.nextRunAtUtc))} (giờ Việt Nam)</span>` : ''}</td>
          <td>${w.status === 'published'
            ? '<span class="run-badge ok">Đã xuất bản</span>'
            : w.publishedVersion
              ? `<span class="run-badge skipped">Nháp</span><br/><span class="muted">bản v${w.publishedVersion} đã xuất bản đang chạy</span>`
              : '<span class="run-badge skipped">Nháp</span>'}</td>
          <td>v${w.version}</td>
          <td>${esc(fmtDateTime(w.updatedAt || w.createdAt))}</td>
          <td style="white-space:nowrap">
            <button class="btn secondary small" data-wf-open="${w.id}">Mở</button>
            <button class="btn secondary small" data-wf-dup="${w.id}" data-wf-name="${esc(w.name)}">Nhân bản</button>
            <button class="btn secondary small" data-wf-rename="${w.id}" data-wf-name="${esc(w.name)}">Đổi tên</button>
            <button class="btn secondary small" data-wf-del="${w.id}" data-wf-name="${esc(w.name)}">Xoá</button>
          </td></tr>`).join('')}</table></div>`
      : '<p class="muted">Chưa có quy trình nào. Bấm “Tạo workflow mới” để dựng cái đầu tiên.</p>';
    $('myWorkflows').querySelectorAll('[data-wf-open]').forEach(b =>
      b.addEventListener('click', () => openSavedWorkflow(Number(b.dataset.wfOpen))));
    $('myWorkflows').querySelectorAll('[data-wf-dup]').forEach(b =>
      b.addEventListener('click', async () => {
        if (!await warnQuotaBeforeCreate('Nhân bản quy trình này', b.dataset.wfName)) return;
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
  if (!await confirmDiscardCanvasDraft('Mở quy trình đã lưu khác')) return;
  const saved = await client().workflows.get(id);
  S.graph = saved.graph;
  S.templateType = S.graph.metadata?.templateType || 'blank';
  S.currentDescription = saved.description || '';
  S.lastSavedWorkflow = saved;
  S.loadedWorkflowVersion = saved.version;
  S.selectedNodeId = null; S.selectedEdgeIdx = -1;
  S.simResult = null; S.genericResult = null; S.campaignResult = null; S.undoStack = [];
  S.canvasDirty = false; // vừa mở bản đã lưu, chưa sửa gì
  $('wfName').value = saved.name;
  const note = $('wfTemplateNote');
  if (note) note.hidden = true;
  $('aiBanner').hidden = true;
  renderSimPanel();
  refreshWorkflow();
  renderPublishInfo(saved, saved.status);
  switchTab('workflow');
  fitToView();
  notifyPresence();
  toast(`Đã mở “${saved.name}” phiên bản ${saved.version} (${workflowStatusLabel(saved)}).`);
}
