/* Muonroi Studio — Data tab: dynamic CRUD records + rule trace.
   Split from the former wwwroot/studio.js; user-facing strings stay Vietnamese. */
import { S } from './state.js';
import { api, currentTenantId } from './api.js';
import { fieldHtml, optionLabel } from './workflow-utils.js';
import { icon } from './icons.js';
import { loadOutbox } from './runs-logs.js';
import { refreshExchangeHint } from './data-exchange.js';
import { $, confirmDialog, esc, idempotencyKeyFor, money, toast } from './util.js';

/* ───────────────────────── Data tab ───────────────────────── */

/* Nhập Excel/CSV thành công (data-exchange.js phát sự kiện này) thì bảng
   dữ liệu tự tải lại ngay — không cần reload trang. Trước đây sự kiện
   được phát nhưng không ai nghe nên bảng đứng yên sau khi nhập. */
document.addEventListener('muonroi:data-imported', e => {
  if (!e.detail?.entity || e.detail.entity === S.currentEntity) loadData();
});

export async function loadSchemas() {
  S.schemas = await api('/api/dynamic/schemas');
  $('entityTabs').innerHTML = S.schemas.map(s =>
    `<button class="btn ${s.entity === S.currentEntity ? 'primary' : 'secondary'}" data-entity="${s.entity}">${esc(s.label)}</button>`).join('');
  $('entityTabs').querySelectorAll('[data-entity]').forEach(b =>
    b.addEventListener('click', () => { S.currentEntity = b.dataset.entity; S.editingRecordId = null; loadSchemas(); loadData(); refreshExchangeHint(); }));
}
/* Hiển thị bảng dữ liệu bằng tiếng Việt + tiền có dấu chấm nghìn
   (P4-B): không lộ mã thô new/true/pending-approval/fashion hay số
   600000 trần. Giá trị lưu/gửi máy chủ giữ nguyên, chỉ đổi cách hiện. */
const MONEY_FIELDS = new Set(['price', 'total', 'totalSpent', 'maxDiscount',
  'originalTotal', 'promotionDiscount']);
/* P5-A: máy chủ tự điền kết quả khuyến mãi không mã trên đơn — chỉ hiện
   ở bảng, không cho sửa tay trong form (sửa tổng tiền thì máy chủ tính lại). */
const READONLY_FIELDS = new Set(['originalTotal', 'promotionDiscount', 'promotionNote']);
function displayCell(field, value) {
  if (value === null || value === undefined || value === '') return '—';
  if (field.type === 'bool' || typeof value === 'boolean')
    return value ? 'Đang bật' : 'Đang tắt';
  if (field.type === 'select') return optionLabel(value);
  if (field.type === 'number' || typeof value === 'number') {
    if (MONEY_FIELDS.has(field.name)) return money(value);
    if (field.name === 'discountPercent')
      return `${Number(value).toLocaleString('vi-VN')}%`;
    return Number(value).toLocaleString('vi-VN');
  }
  return String(value);
}

/* P6-C (blind vòng 8): bảng đơn/dữ liệu chật — cột mã/tên/tiền bị bóp
   wrap dọc từng chữ vì cột "Giải thích khuyến mãi" dài chiếm hết chỗ.
   Tiền/mã/số không bao giờ xuống dòng, tên có bề rộng tối thiểu, giải
   thích rút gọn 2 dòng + bấm xem đầy đủ; bảng hẹp thì cuộn ngang
   (studio.css .data-table) thay vì bóp chữ. */
const NOWRAP_FIELDS = new Set(['code', 'sku', 'status', 'tier', 'category',
  'quantity', 'stock', 'discountPercent', 'lastOrderDays']);
function cellClass(field) {
  if (MONEY_FIELDS.has(field.name)) return 'cell-money';
  if (field.name === 'promotionNote') return 'cell-note';
  if (NOWRAP_FIELDS.has(field.name) || field.type === 'number' ||
      field.type === 'bool' || field.type === 'select') return 'cell-nowrap';
  return 'cell-text';
}
function cellHtml(field, value) {
  const text = displayCell(field, value);
  if (field.name === 'promotionNote' && text.length > 90)
    return `<td class="cell-note"><span class="note-clamp">${esc(text)}</span>` +
      `<details class="note-details"><summary>Xem đầy đủ</summary>${esc(text)}</details></td>`;
  return `<td class="${cellClass(field)}">${esc(text)}</td>`;
}

export async function loadData() {
  const schema = S.schemas.find(s => s.entity === S.currentEntity);
  if (!schema) {
    $('dataTable').innerHTML = '<p class="muted">Chưa tải được danh mục dữ liệu. Hãy tải lại trang sau ít phút.</p>';
    return;
  }
  let records;
  try {
    records = await api(`/api/dynamic/${S.currentEntity}?tenantId=${currentTenantId()}`);
  } catch (e) {
    $('dataTable').innerHTML = `<p class="muted">Chưa tải được dữ liệu: ${esc(e.message || 'máy chủ chưa phản hồi')}. Hãy thử lại sau ít phút.</p>`;
    return;
  }
  $('dataTable').innerHTML = records.length ? `<div class="table-wrap"><table class="data-table"><tr>${schema.fields.map(f => `<th class="${cellClass(f)}">${esc(f.label)}</th>`).join('')}<th></th></tr>
    ${records.map(r => `<tr>${schema.fields.map(f => cellHtml(f, r.data[f.name])).join('')}
      <td class="cell-actions">
        <button class="btn secondary small" data-edit-record="${r.id}">Sửa</button>
        <button class="btn secondary small" data-del-record="${r.id}">Xoá</button></td></tr>`).join('')}</table></div>`
    : '<p class="muted">Chưa có dữ liệu. Hãy thêm bản ghi đầu tiên bằng form bên cạnh.</p>';
  $('dataTable').querySelectorAll('[data-edit-record]').forEach(b =>
    b.addEventListener('click', () => {
      const rec = records.find(r => r.id === Number(b.dataset.editRecord));
      S.editingRecordId = rec.id;
      $('dataFormTitle').textContent = 'Sửa bản ghi #' + rec.id;
      renderDataForm(rec.data);
    }));
  $('dataTable').querySelectorAll('[data-del-record]').forEach(b =>
    b.addEventListener('click', async () => {
      if (!await confirmDialog({title: 'Xoá bản ghi này?',
        message: 'Quy tắc đã xuất bản (nếu có) sẽ chạy trước khi xoá.',
        confirmLabel: 'Xoá', danger: true})) return;
      try {
        const result = await api(`/api/dynamic/${S.currentEntity}/${b.dataset.delRecord}?tenantId=${currentTenantId()}`, {method:'DELETE'});
        showDataTrace(result, 'Đã xoá bản ghi.');
        loadData();
      } catch (e) { showDataError(e); }
    }));
  renderDataForm({});
}
export function renderDataForm(data) {
  const schema = S.schemas.find(s => s.entity === S.currentEntity);
  const hint = S.currentEntity === 'orders'
    ? `<p class="hint">Nhập <b>Tổng tiền</b> là tổng trước khuyến mãi. Nếu shop có
       khuyến mãi không mã đang bật và đơn đủ điều kiện, máy chủ tự giảm ngay khi lưu:
       cột “Tổng tiền” thành số khách phải trả, kèm “Giảm khuyến mãi tự động” và
       “Giải thích khuyến mãi” ở bảng bên cạnh.</p>`
    : '';
  $('dataForm').innerHTML = hint + schema.fields
    .filter(f => !READONLY_FIELDS.has(f.name)).map(f => fieldHtml(f.label,
    f.type === 'select'
      ? `<select data-field="${f.name}">${(f.options || []).map(o =>
          `<option value="${esc(o)}" ${String(data[f.name] ?? '') === o ? 'selected' : ''}>${esc(optionLabel(o))}</option>`).join('')}</select>`
      : f.type === 'bool'
        ? `<select data-field="${f.name}"><option value="true" ${data[f.name] ? 'selected' : ''}>Đang bật</option>
           <option value="false" ${!data[f.name] ? 'selected' : ''}>Đang tắt</option></select>`
        : `<input data-field="${f.name}" type="${f.type === 'number' ? 'number' : 'text'}"
             step="0.01" value="${esc(data[f.name] ?? '')}"/>`
  )).join('');
}
export function readDataForm() {
  const schema = S.schemas.find(s => s.entity === S.currentEntity);
  const data = {};
  $('dataForm').querySelectorAll('[data-field]').forEach(el => {
    const field = schema.fields.find(f => f.name === el.dataset.field);
    data[el.dataset.field] = field?.type === 'number' ? Number(el.value)
      : field?.type === 'bool' ? el.value === 'true' : el.value;
  });
  return data;
}
export function showDataTrace(result, headline) {
  $('dataTrace').innerHTML = `<div class="issue" style="background:#e9f7ee;border-radius:10px;padding:11px;margin-top:12px">
      ${icon('checkCircle', 15)} <strong>${esc(headline)}</strong></div>
    ${(result.trace || []).length
      ? `<h3>Quy tắc đã chạy</h3><ul class="trace">${result.trace.map(t =>
          `<li class="${t.isSuccess ? 'ok' : 'bad'}"><strong>${esc(t.label)}:</strong> ${esc(t.effectText)}</li>`).join('')}</ul>`
      : '<p class="muted">Chưa có quy tắc đã xuất bản nào cho thao tác này.</p>'}`;
}
export function showDataError(e) {
  const trace = e.data?.trace || [];
  $('dataTrace').innerHTML = `<div class="issue error" style="background:#fde8e8;border-radius:10px;padding:11px;margin-top:12px">
      ${icon('ban', 15)} <strong>Bị chặn bởi quy tắc${e.data?.workflow ? ' “' + esc(e.data.workflow) + '”' : ''}:</strong> ${esc(e.message)}</div>
    ${trace.length ? `<ul class="trace">${trace.map(t =>
      `<li class="${t.isSuccess ? 'ok' : 'bad'}"><strong>${esc(t.label)}:</strong> ${esc(t.effectText)}</li>`).join('')}</ul>` : ''}`;
  toast('Bị chặn: ' + e.message);
}
/* Lượt tạo bản ghi: tăng sau mỗi lần tạo thành công để tạo thêm một
   bản ghi giống hệt là thao tác mới; bấm đúp/gửi lại cùng lượt thì
   cùng khoá chống trùng, máy chủ không tạo hai đơn / áp khuyến mãi hai lần. */
let createNonce = 0;
export async function saveDataRecord() {
  const data = readDataForm();
  try {
    const result = S.editingRecordId
      ? await api(`/api/dynamic/${S.currentEntity}/${S.editingRecordId}?tenantId=${currentTenantId()}`,
          {method:'PUT', body: JSON.stringify(data)})
      : await api(`/api/dynamic/${S.currentEntity}?tenantId=${currentTenantId()}`,
          {method:'POST',
           headers: {'Idempotency-Key': await idempotencyKeyFor(
             `dynamic-create-${S.currentEntity}`, data, createNonce)},
           body: JSON.stringify(data)});
    if (!S.editingRecordId) createNonce++;
    const promoNote = result.record?.data?.promotionNote;
    showDataTrace(result, (S.editingRecordId ? 'Đã cập nhật bản ghi.' : 'Đã tạo bản ghi mới.') +
      (promoNote ? ' ' + promoNote : ''));
    toast('Đã lưu dữ liệu.');
    S.editingRecordId = null;
    $('dataFormTitle').textContent = 'Thêm mới';
    loadData(); loadOutbox();
  } catch (e) { showDataError(e); }
}
