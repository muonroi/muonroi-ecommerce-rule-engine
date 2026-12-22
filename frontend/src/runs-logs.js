/* Muonroi Studio — Run history, system log viewer, outbox.
   Split from the former wwwroot/studio.js; user-facing strings stay Vietnamese. */
import { api, authToken, client, currentTenantId } from './api.js';
import { icon } from './icons.js';
import { $, esc, fmtDateTime, fmtTime } from './util.js';

/* ───────────────────────── Run history ───────────────────────── */
export const RUN_TRIGGER_LABELS = {webhook:'Webhook từ hệ thống khác', schedule:'Theo lịch',
  manual:'Chạy tay', campaign:'Campaign', crud:'Quy tắc dữ liệu',
  'data-create':'Đơn/dữ liệu mới trong Dữ liệu (tạo tay)',
  'data-import':'Đơn/dữ liệu mới trong Dữ liệu (nhập Excel/CSV)'};
export const RUN_STATUS_LABELS = {success:['ok','Thành công'], failed:['error','Thất bại'],
  partial:['partial','Xong nhưng có lỗi']};
export async function loadRuns(selectRunId) {
  try {
    const runs = await client().runs.list({tenantId: currentTenantId(), take: 50});
    $('runsList').innerHTML = runs.length
      ? `<div class="table-wrap"><table><tr><th>Thời gian</th><th>Quy trình</th><th>Kích hoạt</th><th>Kết quả</th><th>Thời lượng</th></tr>
        ${runs.map(r => {
          const [cls, label] = RUN_STATUS_LABELS[r.status] || ['skipped', r.status];
          return `<tr class="run-row" data-run-id="${r.id}">
            <td>${esc(fmtDateTime(r.startedAt))}</td>
            <td><strong>${esc(r.workflowName)}</strong>${r.workflowVersion ? ` <span class="muted">v${r.workflowVersion}</span>` : ''}
              ${r.createdBy === 'agent' ? `<span class="agent-badge">${icon('bot', 12)} Agent</span>` : ''}</td>
            <td>${esc(RUN_TRIGGER_LABELS[r.triggerType] || r.triggerType)}</td>
            <td><span class="run-badge ${cls}">${label}</span></td>
            <td>${r.durationMs >= 1000 ? (r.durationMs / 1000).toFixed(1) + ' giây' : Math.round(r.durationMs) + ' ms'}</td></tr>`;
        }).join('')}</table></div>`
      : '<p class="muted">Chưa có lượt chạy thật nào. Xuất bản quy trình nhận dữ liệu rồi gửi thử, ' +
        'hoặc bấm “Chạy thật ngay” ở cột chạy thử của quy trình.</p>';
    $('runsList').querySelectorAll('[data-run-id]').forEach(row =>
      row.addEventListener('click', () => loadRunDetail(row.dataset.runId)));
    if (selectRunId) await loadRunDetail(selectRunId);
  } catch (e) { $('runsList').textContent = e.message; }
}
export async function loadRunDetail(runId) {
  try {
    const r = await client().runs.detail(runId);
    const [cls, label] = RUN_STATUS_LABELS[r.status] || ['skipped', r.status];
    $('runDetail').innerHTML = `
      <h3>${esc(r.workflowName)} — <span class="run-badge ${cls}">${label}</span></h3>
      <p class="muted">${esc(RUN_TRIGGER_LABELS[r.triggerType] || r.triggerType)} ·
        ${esc(fmtDateTime(r.startedAt))} ·
        ${r.durationMs >= 1000 ? (r.durationMs / 1000).toFixed(1) + ' giây' : Math.round(r.durationMs) + ' ms'}</p>
      ${r.error ? `<div class="issue error" style="background:#fde8e8;border-radius:10px;padding:11px">${icon('ban', 15)} ${esc(r.error)}</div>` : ''}
      <details><summary><strong>Dữ liệu đầu vào</strong></summary>
        <pre class="json-pre">${esc(JSON.stringify(r.input, null, 2))}</pre></details>
      ${r.output?.pdfDownloadUrl ? `<p><a class="btn primary" href="${esc(r.output.pdfDownloadUrl)}" download>${icon('download', 15)} Tải PDF đã tạo</a></p>` : ''}
      <ol class="step-timeline">
        ${r.steps.map(st => `<li class="${esc(st.status)}">
          <strong>${st.status === 'skipped' ? 'Bỏ qua' : st.status === 'error' ? 'Lỗi' : 'Đã chạy'} — ${esc(st.label)}</strong>
          ${st.durationMs ? `<span class="muted">(${Math.round(st.durationMs)} ms)</span>` : ''}
          <br/>${esc(st.effectText)}
          ${st.error && st.status === 'error' ? `<br/><span style="color:var(--bad)">${esc(st.error)}</span>` : ''}
          ${st.output?.pdfDownloadUrl
            ? `<br/><a class="btn small primary" href="${esc(st.output.pdfDownloadUrl)}" download>${icon('download', 14)} Tải PDF đã tạo</a>` : ''}
          ${st.output && Object.keys(st.output).length
            ? `<details><summary class="muted">Dữ liệu sau bước này</summary><pre class="json-pre">${esc(JSON.stringify(st.output, null, 2))}</pre></details>` : ''}
        </li>`).join('')}
      </ol>`;
  } catch (e) { $('runDetail').textContent = e.message; }
}

/* ───────────────────────── System log ───────────────────────── */

let logSeq = 0;
let lastLogQuery = null;
let logPage = 1;
let logTotalPages = 1;
const LOG_PAGE_SIZE = 50;

/* Nhật ký bền vững (P7-B): nguồn là DB (kiểm toán + log hệ thống đã lưu),
   lọc mức/loại/khoảng ngày/từ khoá, phân trang, xuất CSV/JSON. */
function logQueryParams() {
  const params = new URLSearchParams();
  const level = $('logLevel').value;
  const q = $('logSearch').value.trim();
  const type = $('logType')?.value;
  const from = $('logFrom')?.value;
  const to = $('logTo')?.value;
  if (level) params.set('level', level);
  if (q) params.set('q', q);
  if (type) params.set('type', type);
  if (from) params.set('from', `${from}T00:00:00Z`);
  if (to) params.set('to', `${to}T23:59:59Z`);
  return params;
}

export async function exportLogs(format) {
  const params = logQueryParams();
  params.set('format', format);
  try {
    const headers = {};
    const token = authToken();
    if (token) headers.Authorization = `Bearer ${token}`;
    const apiKey = $('apiKey')?.value.trim();
    if (apiKey) headers['X-Api-Key'] = apiKey;
    const res = await fetch(`/api/studio/logs/export?${params}`, {headers});
    if (!res.ok) throw new Error(`Máy chủ trả ${res.status}`);
    const blob = await res.blob();
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = `nhat-ky.${format}`;
    a.click();
    URL.revokeObjectURL(url);
  } catch (e) {
    $('logsList').innerHTML =
      `<p class="muted">Không xuất được nhật ký: ${esc(e.message)}</p>`;
  }
}

export async function loadLogs(pageArg) {
  if (pageArg === 'prev') logPage = Math.max(1, logPage - 1);
  else if (pageArg === 'next') logPage = Math.min(logTotalPages, logPage + 1);
  else if (typeof pageArg === 'number') logPage = pageArg;
  const q = $('logSearch').value.trim();
  const seq = ++logSeq;
  const params = logQueryParams();
  params.set('page', String(logPage));
  params.set('pageSize', String(LOG_PAGE_SIZE));
  /* Bộ lọc đã đổi: xoá ngay thông báo rỗng của từ khoá cũ (P4-B). */
  const queryKey = params.toString();
  if (queryKey !== lastLogQuery) {
    lastLogQuery = queryKey;
    $('logsList').innerHTML = '<p class="muted">Đang tìm…</p>';
  }
  try {
    const data = await api(`/api/studio/logs?${params}`);
    if (seq !== logSeq) return;
    logTotalPages = Math.max(1, data.totalPages || 1);
    if ($('logsPageInfo')) {
      $('logsPageInfo').textContent =
        `Trang ${data.page}/${logTotalPages} · ${data.total} dòng` +
        ` · lưu bền ${data.retentionDays} ngày (hệ thống)` +
        ` / ${data.auditRetentionDays} ngày (kiểm toán)`;
      $('logsPrev').disabled = data.page <= 1;
      $('logsNext').disabled = data.page >= logTotalPages;
    }
    const levelBadge = lvl => lvl === 'Error' || lvl === 'Critical' ? 'error'
      : lvl === 'Warning' ? 'partial' : lvl === 'Debug' ? 'skipped' : 'ok';
    const levelLabel = lvl => ({Error: 'Lỗi', Critical: 'Nghiêm trọng',
      Warning: 'Cảnh báo', Debug: 'Gỡ lỗi', Information: 'Thông tin',
      Trace: 'Chi tiết'}[lvl] || lvl);
    $('logsList').innerHTML = data.entries.length
      ? `<div class="table-wrap"><table class="log-table"><tr><th>Thời gian</th><th>Mức</th><th>Nội dung</th></tr>
        ${data.entries.map(e => `<tr>
          <td style="white-space:nowrap">${esc(fmtDateTime(e.timeUtc))}</td>
          <td><span class="run-badge ${levelBadge(e.level)}">${esc(levelLabel(e.level))}</span></td>
          <td><span class="log-msg">${esc(e.message)}</span>
            <br/><span class="muted">${e.source === 'audit' ? 'Kiểm toán' : esc(e.category.split('.').pop())}${
              e.tenantId ? ' · mã shop ' + esc(e.tenantId) : ''}${
              e.properties?.CorrelationId ? ' · mã truy vết ' + esc(String(e.properties.CorrelationId).slice(0, 8)) : ''}${
              e.properties?.WorkflowRunId ? ' · lượt chạy ' + esc(String(e.properties.WorkflowRunId).slice(0, 8)) : ''}</span></td>
        </tr>`).join('')}</table></div>`
      : `<p class="muted">${q
          ? `Không có dòng nhật ký nào khớp “${esc(q)}” trong phạm vi tìm (nội dung, mức, nguồn, mã shop, mã truy vết, mã lượt chạy). Hãy thử từ khoá khác.`
          : 'Chưa có dòng nhật ký nào trong khoảng đã chọn. Hãy chạy thử một quy trình hoặc tính giá rồi quay lại.'}</p>`;
  } catch (e) {
    if (seq !== logSeq) return;
    $('logsList').innerHTML = `<div class="issue warning" style="background:#fff3cd;border-radius:10px;padding:11px">
      Không đọc được nhật ký: ${esc(e.message)}.
      Nếu máy chủ bật khoá API, hãy nhập khoá ở mục “Nâng cao: khoá API” trong mục Quy trình.</div>`;
  }
}

/* ───────────────────────── Outbox ───────────────────────── */
export async function loadOutbox() {
  try {
    const items = await api(`/api/studio/outbox?tenantId=${currentTenantId()}&take=50`);
    $('outboxList').innerHTML = items.length
      ? `<div class="table-wrap"><table><tr><th>Thời gian</th><th>Loại</th><th>Người nhận</th><th>Nội dung</th></tr>
         ${items.map(o => `<tr><td>${esc(fmtDateTime(o.createdAt))}</td>
           <td>${esc({email: 'Email', slack: 'Slack', telegram: 'Telegram',
            zalo: 'Zalo OA', notification: 'Thông báo', campaign: 'Campaign'}[o.kind] || o.kind)}</td><td>${esc(o.recipient)}</td>
           <td><strong>${esc(o.subject)}</strong><br/><span class="muted">${esc(String(o.body).slice(0, 180))}</span></td></tr>`).join('')}</table></div>`
      : '<p class="muted">Hộp thư đi đang trống. Chạy campaign hoặc xuất bản quy tắc thông báo để thấy nội dung tại đây.</p>';
  } catch (e) { $('outboxList').textContent = e.message; }
}
