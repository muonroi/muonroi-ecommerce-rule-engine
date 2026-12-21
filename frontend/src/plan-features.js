/* Muonroi Studio — Tính năng theo gói Pro trong tab Kết nối & khoá:
   khoá API của shop + phòng ban. Gói Miễn phí bị máy chủ chặn tạo mới
   bằng lỗi 403 tiếng Việt (kèm nhật ký kiểm toán) — giao diện hiện rõ
   lối nâng cấp giả lập thay vì để người dùng đoán. */
import { api, authToken } from './api.js';
import { getCurrentUser, isAuthReady } from './auth.js';
import { $, confirmDialog, esc, fmtDateTime, toast } from './util.js';

function sessionUser() {
  try { return JSON.parse(sessionStorage.getItem('muonroi-auth-user') || 'null'); }
  catch { return null; }
}

function gateHtml(hasExisting) {
  return `<div class="locked-panel"><strong>Tính năng thuộc gói Pro — shop đang ở gói Miễn phí</strong>
    <p class="muted">Khoá API/khoá kết nối và phòng ban &amp; phân quyền thuộc gói Pro
      theo bảng giá nên form tạo mới đã khoá. Nâng cấp giả lập là dùng ngay, chưa thu tiền thật.</p>
    ${hasExisting ? `<p class="muted"><strong>Khoá/phòng ban cũ vẫn còn nguyên:</strong> khoá API cũ
      đang <strong>tạm ngưng</strong> (không dùng được) nhưng vẫn xem và thu hồi được tại đây;
      phòng ban cũ vẫn xem và xoá được. Nâng lại Pro thì khoá chưa thu hồi tự hoạt động lại,
      không cần tạo khoá mới.</p>` : ''}
    <button class="btn primary" data-goto-billing type="button">Xem gói &amp; nâng cấp Pro (giả lập)</button></div>`;
}

const KEY_STATUS_LABEL = {
  active: 'Đang dùng',
  suspended: 'Tạm ngưng (gói Miễn phí)',
  revoked: 'Đã thu hồi'
};

export async function loadPlanFeatures() {
  const body = $('planFeaturesBody');
  if (!body) return;
  if (!getCurrentUser() && !authToken() && !isAuthReady()) {
    body.innerHTML = '<hr/><p class="muted" aria-busy="true">Đang tải khoá API và phòng ban…</p>';
    return;
  }
  if (!getCurrentUser() && !authToken()) {
    body.innerHTML = `<hr/><h3>Khoá API &amp; phòng ban (gói Pro)</h3>
      <p class="muted">Đăng nhập để xem khoá API và phòng ban của shop.</p>`;
    return;
  }
  const user = sessionUser();
  if (user?.isHostAdmin) {
    body.innerHTML = `<hr/><h3>Khoá API &amp; phòng ban (gói Pro)</h3>
      <p class="muted">Quản trị hệ thống (host) không thuộc shop nào; khoá API và phòng ban
        thuộc về từng shop theo gói của shop đó.</p>`;
    return;
  }
  body.innerHTML = '<hr/><p class="muted">Đang tải khoá API và phòng ban…</p>';
  try {
    const [keys, units] = await Promise.all([api('/api/api-keys'), api('/api/org-units')]);
    const isFree = (keys.plan || 'Free') === 'Free';
    const keyRows = (keys.keys || []).length
      ? `<div class="table-wrap"><table class="admin-table">
          <tr><th>Tên khoá</th><th>Nhận diện</th><th>Người tạo</th><th>Tạo lúc</th><th>Trạng thái</th><th></th></tr>
          ${keys.keys.map(k => `<tr><td><strong>${esc(k.name)}</strong></td><td><code>${esc(k.prefix)}…</code></td>
            <td>${esc(k.createdByEmail || '')}</td><td>${esc(fmtDateTime(k.createdAt))}</td>
            <td>${esc(KEY_STATUS_LABEL[k.status] || (k.revokedAt ? 'Đã thu hồi' : 'Đang dùng'))}</td>
            <td>${k.revokedAt ? '' : `<button class="btn secondary small" data-revoke-key="${esc(k.id)}" type="button">Thu hồi</button>`}</td></tr>`).join('')}
          </table></div>`
      : '<p class="muted">Shop chưa có khoá API nào.</p>';
    const unitRows = (units.orgUnits || []).length
      ? `<div class="table-wrap"><table class="admin-table">
          <tr><th>Phòng ban</th><th>Tạo lúc</th><th></th></tr>
          ${units.orgUnits.map(o => `<tr><td><strong>${esc(o.name)}</strong></td>
            <td>${esc(fmtDateTime(o.createdAt))}</td>
            <td><button class="btn secondary small" data-del-unit="${esc(o.id)}" data-unit-name="${esc(o.name)}" type="button">Xoá</button></td></tr>`).join('')}
          </table></div>`
      : '<p class="muted">Shop chưa có phòng ban nào.</p>';
    const hasExisting = (keys.keys || []).length > 0 || (units.orgUnits || []).length > 0;
    body.innerHTML = `
      <hr/>
      <h3>Khoá API &amp; phòng ban (gói Pro)</h3>
      ${isFree ? gateHtml(hasExisting) : ''}
      <h4>Khoá API của shop</h4>
      ${isFree ? '' : `<div class="toolbar-group">
        <input id="newApiKeyName" placeholder="Tên khoá, vd: Khoá cho hệ thống bán hàng" style="min-width:280px"/>
        <button class="btn primary small" id="createApiKey" type="button">Tạo khoá API</button>
      </div>`}
      <div id="newApiKeyResult" role="status"></div>
      ${keyRows}
      <h4 style="margin-top:20px">Phòng ban &amp; phân quyền</h4>
      ${isFree ? '' : `<div class="toolbar-group">
        <input id="newOrgUnitName" placeholder="Tên phòng ban, vd: Kinh doanh" style="min-width:220px"/>
        <button class="btn primary small" id="createOrgUnit" type="button">Thêm phòng ban</button>
      </div>`}
      ${unitRows}`;
    body.querySelector('[data-goto-billing]')?.addEventListener('click', () =>
      document.querySelector('[data-tab="billing"]')?.click());
    $('createApiKey')?.addEventListener('click', createApiKey);
    $('createOrgUnit')?.addEventListener('click', createOrgUnit);
    body.querySelectorAll('[data-revoke-key]').forEach(b =>
      b.addEventListener('click', async () => {
        if (!await confirmDialog({title: 'Thu hồi khoá API này?',
          message: 'Hệ thống đang dùng khoá sẽ không gọi được nữa.',
          confirmLabel: 'Thu hồi', danger: true})) return;
        try {
          await api('/api/api-keys/' + b.dataset.revokeKey, {method: 'DELETE'});
          toast('Đã thu hồi khoá API.'); loadPlanFeatures();
        } catch (e) { toast('Chưa thu hồi được: ' + e.message, 8000); }
      }));
    body.querySelectorAll('[data-del-unit]').forEach(b =>
      b.addEventListener('click', async () => {
        if (!await confirmDialog({title: `Xoá phòng ban “${b.dataset.unitName}”?`,
          message: 'Phòng ban con sẽ chuyển lên phòng ban cha; thành viên sẽ bỏ gán phòng ban.',
          confirmLabel: 'Xoá phòng ban', danger: true})) return;
        try {
          await api('/api/org-units/' + b.dataset.delUnit, {method: 'DELETE'});
          toast('Đã xoá phòng ban.'); loadPlanFeatures();
        } catch (e) { toast('Chưa xoá được: ' + e.message, 8000); }
      }));
  } catch (e) {
    body.innerHTML = `<hr/><div class="locked-panel"><strong>Chưa tải được khoá API &amp; phòng ban.</strong>
      <p class="muted">${esc(e.message || 'Máy chủ chưa phản hồi.')}</p></div>`;
  }
}

let creatingApiKey = false;
let pendingIdempotencyKey = null;
async function createApiKey() {
  // Chống bấm đúp: khoá nút ngay + một Idempotency-Key cho mỗi ý định
  // tạo (giữ nguyên khi thử lại sau lỗi mạng, máy chủ không tạo trùng).
  if (creatingApiKey) return;
  creatingApiKey = true;
  const btn = $('createApiKey');
  const input = $('newApiKeyName');
  if (btn) { btn.disabled = true; btn.textContent = 'Đang tạo khoá…'; }
  if (input) input.disabled = true;
  pendingIdempotencyKey ??= (crypto.randomUUID?.()
    || `key-${Date.now()}-${Math.random().toString(36).slice(2)}`);
  try {
    const created = await api('/api/api-keys', {
      method: 'POST',
      headers: {'Idempotency-Key': pendingIdempotencyKey},
      body: JSON.stringify({name: input?.value.trim() || 'Khoá API'})
    });
    pendingIdempotencyKey = null;
    toast(created.replayed
      ? 'Yêu cầu đã được xử lý trước đó — không tạo thêm khoá trùng.'
      : 'Đã tạo khoá API. Hãy sao chép khoá ngay, khoá đầy đủ chỉ hiện một lần.');
    await loadPlanFeatures();
    const box = $('newApiKeyResult');
    if (box) box.innerHTML = created.apiKey
      ? `<div class="locked-panel"><strong>Khoá API mới (chỉ hiện một lần):</strong>
        <p><code>${esc(created.apiKey)}</code></p><p class="muted">${esc(created.note || '')}</p></div>`
      : `<div class="locked-panel"><strong>Khoá “${esc(created.name)}” (${esc(created.prefix)}…) đã tồn tại.</strong>
        <p class="muted">${esc(created.note || '')}</p></div>`;
  } catch (e) {
    // Gói Miễn phí: máy chủ chặn 403 tiếng Việt — hiện nguyên văn + lối nâng gói.
    toast(e.message, 9000);
    if (e?.status === 403) { pendingIdempotencyKey = null; loadPlanFeatures(); }
    else if (btn) { btn.disabled = false; btn.textContent = 'Tạo khoá API'; if (input) input.disabled = false; }
  } finally {
    creatingApiKey = false;
  }
}

async function createOrgUnit() {
  const name = $('newOrgUnitName')?.value.trim();
  if (!name) { toast('Hãy nhập tên phòng ban.'); return; }
  try {
    await api('/api/org-units', {method: 'POST', body: JSON.stringify({name})});
    toast(`Đã thêm phòng ban “${name}”.`);
    loadPlanFeatures();
  } catch (e) {
    toast(e.message, 9000);
    if (e?.status === 403) loadPlanFeatures();
  }
}

window.addEventListener('muonroi-auth', () => {
  if (document.querySelector('#tab-credentials.active')) loadPlanFeatures();
});
