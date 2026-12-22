/* Muonroi Studio — Quản trị (admin write ops).
   Host: tạo shop (tenant), đổi gói (edition), tạm khoá/mở shop.
   Quản trị shop (và host theo shop đang chọn): tạo/mời người dùng, đổi
   vai trò, cấp/thu quyền theo tính năng, tạm khoá/mở, đặt lại mật khẩu.
   Mật khẩu tạm do máy chủ sinh chỉ hiện MỘT lần trong hộp nổi bật kèm nút
   sao chép — không lưu vào đâu cả. Nhật ký quản trị (audit) ở cuối trang.
   Mọi thao tác qua client().admin.* của SDK; máy chủ kiểm tra quyền lại,
   lỗi 403 hiển thị tiếng Việt thân thiện. */
import { api, client, loadUiOptions, setAuthSession } from './api.js';
import { icon } from './icons.js';
import { $, confirmDialog, esc, fmtDate, fmtDateTime, planLabel, toast } from './util.js';
import { editionOptions, permissionOptions } from './workflow-utils.js';

let ctx = null; // {currentUser, hasPermission, loginPromptHtml, wireLoginDemo, onTenants}
let selectedTenantId = null;
let tenants = [];
let users = [];
let auditEntries = null;
let auditError = null;
let tempSecret = null; // {title, account, password} — shown once, memory only
let orgUnits = []; // flat list for selected tenant

const tenantIdOf = t => t?.tenantId ?? t?.id ?? t?.slug ?? '';
const userIdOf = u => u?.id ?? u?.userId ?? '';
const isActiveOf = x => x?.isActive ?? !['suspended', 'inactive', 'locked']
  .includes(String(x?.subscriptionStatus || x?.status || '').toLowerCase());
const ROLE_OPTIONS = [['Admin', 'Quản trị shop'], ['User', 'Người dùng']];

function errorText(e, fallback) {
  if (e?.status === 403)
    return 'Máy chủ từ chối: tài khoản của bạn chưa có quyền cho thao tác này. ' +
      'Hãy nhờ quản trị shop cấp quyền, hoặc đăng nhập bằng tài khoản quản trị.';
  if (e?.status === 401) return 'Phiên đăng nhập đã hết hạn. Hãy đăng nhập lại rồi thử tiếp.';
  if (e?.status === 409) return e.message || 'Dữ liệu đã tồn tại (mã shop hoặc email đã được dùng). Hãy đổi giá trị khác.';
  return e?.message || fallback || 'Máy chủ chưa phản hồi. Hãy thử lại sau ít phút.';
}
function unwrapList(result, keys) {
  if (Array.isArray(result)) return result;
  for (const key of keys) if (Array.isArray(result?.[key])) return result[key];
  return [];
}
/* Temporary password may sit at the top level or nested in user/admin. */
function findTempPassword(result) {
  const seen = new Set();
  const walk = obj => {
    if (!obj || typeof obj !== 'object' || seen.has(obj)) return null;
    seen.add(obj);
    for (const key of ['temporaryPassword', 'tempPassword', 'initialPassword', 'password'])
      if (typeof obj[key] === 'string' && obj[key]) return obj[key];
    for (const value of Object.values(obj)) {
      const found = walk(value);
      if (found) return found;
    }
    return null;
  };
  return walk(result);
}
function editions() {
  const fromOptions = editionOptions();
  if (fromOptions.length) return fromOptions;
  const seen = new Map([['Free', planLabel('Free')]]);
  for (const t of tenants) if (t.edition) seen.set(t.edition, planLabel(t.edition));
  return [...seen.entries()].map(([value, label]) => ({value, label}));
}
function permissionsCatalog() {
  const fromOptions = permissionOptions();
  if (fromOptions.length) return fromOptions;
  const seen = new Set();
  for (const u of users) for (const p of u.permissions || []) seen.add(p);
  return [...seen].sort().map(key => ({key, label: key}));
}
const statusBadge = active => active
  ? '<span class="status-badge ok">Đang hoạt động</span>'
  : '<span class="status-badge bad">Tạm khoá</span>';
const editionSelect = (value, attrs) =>
  `<select class="inline-select" ${attrs}>${editions().map(e =>
    `<option value="${esc(e.value)}" ${String(value) === String(e.value) ? 'selected' : ''}>${esc(e.label)}</option>`).join('')}
    ${value && !editions().some(e => String(e.value) === String(value))
      ? `<option value="${esc(value)}" selected>${esc(value)}</option>` : ''}</select>`;
const roleSelect = (value, attrs) => {
  const options = ROLE_OPTIONS.some(([v]) => v === value) || !value
    ? ROLE_OPTIONS : [...ROLE_OPTIONS, [value, value]];
  return `<select class="inline-select" ${attrs}>${options.map(([v, label]) =>
    `<option value="${esc(v)}" ${value === v ? 'selected' : ''}>${esc(label)}</option>`).join('')}</select>`;
};

function tempSecretHtml() {
  if (!tempSecret) return '';
  return `<div class="temp-password" role="alert">
    <strong>${icon('key', 16)} ${esc(tempSecret.title)}</strong>
    <p>Tài khoản: <strong>${esc(tempSecret.account || '')}</strong></p>
    <div class="temp-password-row">
      <code id="tempPasswordValue">${esc(tempSecret.password)}</code>
      <button class="btn small primary" type="button" data-action="copy-temp">${icon('copy', 14)} Sao chép mật khẩu</button>
      <button class="btn small secondary" type="button" data-action="dismiss-temp">Đã lưu, đóng lại</button>
    </div>
    <p class="temp-password-warn">${icon('alert', 14)} Mật khẩu tạm này chỉ hiện <strong>một lần duy nhất</strong> tại đây.
      Hãy sao chép và gửi cho người dùng ngay; đóng hộp này là không xem lại được (chỉ đặt lại mật khẩu mới).</p>
  </div>`;
}

function tenantsHtml() {
  const rows = tenants.length ? tenants.map(t => {
    const id = tenantIdOf(t), active = isActiveOf(t);
    return `<tr>
      <td><strong>${esc(t.shopName || t.name || id)}</strong>
        ${t.isDemoSession ? '<span class="edition-badge">Phiên dùng thử</span>' : ''}
        <br/><span class="muted">Mã shop: ${esc(id)}</span></td>
      <td>${editionSelect(t.edition || 'Free', `data-action="tenant-edition" data-tenant-id="${esc(id)}" aria-label="Gói của shop ${esc(id)}"`)}</td>
      <td>${esc(t.subscriptionStatus || '—')}</td>
      <td>${statusBadge(active)}</td>
      <td>${esc(t.userCount ?? '—')}</td>
      <td><div class="admin-actions">
        <button class="btn small secondary" type="button" data-action="select-tenant" data-tenant-id="${esc(id)}">Xem người dùng</button>
        <button class="btn small secondary" type="button" data-action="impersonate" data-tenant-id="${esc(id)}"
          title="Đăng nhập với tư cách quản trị shop này (có banner + nhật ký kiểm toán)">Đăng nhập thay mặt</button>
        ${active
          ? `<button class="btn small secondary" type="button" data-action="suspend-tenant" data-tenant-id="${esc(id)}">Tạm khoá shop</button>`
          : `<button class="btn small primary" type="button" data-action="activate-tenant" data-tenant-id="${esc(id)}">Mở lại shop</button>`}
      </div></td></tr>`;
  }).join('') : '<tr><td colspan="6" class="muted">Chưa có shop nào. Tạo shop đầu tiên bằng form bên dưới.</td></tr>';
  return `<h3>Các shop trong hệ thống</h3>
    <div class="table-wrap"><table class="admin-table">
      <tr><th>Shop</th><th>Gói đăng ký</th><th>Trạng thái gói</th><th>Trạng thái</th><th>Người dùng</th><th>Thao tác</th></tr>
      ${rows}</table></div>
    <form id="adminCreateTenantForm" class="admin-form" autocomplete="off">
      <h4>Tạo shop mới</h4>
      <div class="admin-form-grid">
        <div class="field"><label for="newTenantSlug">Mã shop</label>
          <input id="newTenantSlug" name="slug" required pattern="[a-z0-9][a-z0-9-]*"
            title="Chỉ chữ thường, số và dấu gạch ngang, vd shop-thoi-trang" placeholder="vd shop-thoi-trang"/></div>
        <div class="field"><label for="newTenantName">Tên shop</label>
          <input id="newTenantName" name="shopName" required placeholder="vd Shop Thời Trang"/></div>
        <div class="field"><label for="newTenantEdition">Gói đăng ký</label>
          ${editionSelect('Free', 'id="newTenantEdition" name="edition"')}</div>
        <div class="field"><label for="newTenantAdminEmail">Email quản trị shop</label>
          <input id="newTenantAdminEmail" name="adminEmail" type="email" required placeholder="admin@shop.vn"/></div>
        <div class="field"><label for="newTenantAdminName">Tên quản trị shop</label>
          <input id="newTenantAdminName" name="adminDisplayName" required placeholder="vd Nguyễn Văn A"/></div>
      </div>
      <button class="btn primary" type="submit">${icon('plus', 15)} Tạo shop &amp; tài khoản quản trị</button>
      <span class="muted">Mật khẩu tạm của quản trị shop sẽ hiện một lần ngay sau khi tạo.</span>
    </form>`;
}

function permissionEditorHtml(u) {
  const catalog = permissionsCatalog();
  if (!catalog.length)
    return '<span class="muted">Chưa tải được danh mục quyền.</span>';
  const custom = Array.isArray(u.explicitPermissions) ? u.explicitPermissions
    : Array.isArray(u.customPermissions) ? u.customPermissions
    : Array.isArray(u.permissionOverrides) ? u.permissionOverrides : null;
  const checked = new Set(custom ?? u.permissions ?? []);
  return `<details class="perm-editor">
    <summary>${custom ? 'Quyền tuỳ chỉnh' : 'Quyền theo vai trò'} (${checked.size}) — bấm để cấp/thu</summary>
    <p class="muted">${custom
      ? 'Người dùng này đang dùng danh sách quyền tuỳ chỉnh bên dưới.'
      : 'Đang theo quyền mặc định của vai trò. Tick/bỏ tick rồi bấm Lưu sẽ chuyển sang quyền tuỳ chỉnh.'}</p>
    <div class="perm-list">${catalog.map(p => `
      <label class="perm-item"><input type="checkbox" data-perm="${esc(p.key)}" ${checked.has(p.key) ? 'checked' : ''}/>
        <span>${esc(p.label)} <code>${esc(p.key)}</code></span></label>`).join('')}</div>
    <div class="admin-actions">
      <button class="btn small primary" type="button" data-action="save-permissions" data-user-id="${esc(userIdOf(u))}">Lưu quyền</button>
      <button class="btn small secondary" type="button" data-action="reset-permissions" data-user-id="${esc(userIdOf(u))}">Về mặc định theo vai trò</button>
    </div></details>`;
}

function usersHtml() {
  const isHost = !!ctx.currentUser.isHostAdmin;
  const tenantPicker = isHost && tenants.length
    ? `<label class="inline">Shop đang xem
        <select class="inline-select" data-action="tenant-picker" aria-label="Chọn shop để xem người dùng">
          ${tenants.map(t => `<option value="${esc(tenantIdOf(t))}" ${tenantIdOf(t) === selectedTenantId ? 'selected' : ''}>
            ${esc(t.shopName || t.name || tenantIdOf(t))} (${esc(tenantIdOf(t))})</option>`).join('')}
        </select></label>`
    : '';
  const rows = users.length ? users.map(u => {
    const id = userIdOf(u), active = isActiveOf(u);
    const self = String(u.email || '').toLowerCase() === String(ctx.currentUser.email || '').toLowerCase();
    return `<tr>
      <td><strong>${esc(u.displayName || u.email || '')}</strong>
        ${u.isHostAdmin ? ' <span class="edition-badge">Quản trị toàn hệ thống</span>' : ''}${self ? ' <span class="muted">(bạn)</span>' : ''}
        <br/><span class="muted">${esc(u.email || '')}</span></td>
      <td>${u.isHostAdmin ? esc(u.role || 'Admin')
        : roleSelect(u.role || 'User', `data-action="user-role" data-user-id="${esc(id)}" aria-label="Vai trò của ${esc(u.email || '')}"`)}
        ${u.isHostAdmin ? '' : `<br/><label class="muted">Phòng ban
          <select class="inline-select" data-action="user-org" data-user-id="${esc(id)}"
            aria-label="Phòng ban của ${esc(u.email || '')}">
            <option value="">— Chưa gán —</option>
            ${orgUnits.map(o => `<option value="${esc(o.id)}" ${String(u.orgUnitId ?? '') === String(o.id) ? 'selected' : ''}>${esc(o.name)}</option>`).join('')}
          </select></label>`}</td>
      <td>${statusBadge(active)}</td>
      <td>${permissionEditorHtml(u)}</td>
      <td>${esc(u.createdAt ? fmtDate(u.createdAt) : '')}</td>
      <td><div class="admin-actions">
        <button class="btn small secondary" type="button" data-action="reset-password" data-user-id="${esc(id)}">Đặt lại mật khẩu</button>
        ${active
          ? `<button class="btn small secondary" type="button" data-action="suspend-user" data-user-id="${esc(id)}" ${self ? 'disabled title="Không tự khoá tài khoản của mình"' : ''}>Tạm khoá</button>`
          : `<button class="btn small primary" type="button" data-action="activate-user" data-user-id="${esc(id)}">Mở lại</button>`}
      </div></td></tr>`;
  }).join('') : '<tr><td colspan="6" class="muted">Shop này chưa có người dùng nào. Tạo người dùng đầu tiên bằng form bên dưới.</td></tr>';
  const selectedShop = tenants.find(t => tenantIdOf(t) === selectedTenantId);
  return `<div class="admin-section-head"><h3>Người dùng ${isHost ? `của shop “${esc(selectedShop?.shopName || selectedShop?.name || 'đang chọn')}”` : 'trong shop của bạn'}</h3>${tenantPicker}</div>
    <div class="table-wrap"><table class="admin-table">
      <tr><th>Người dùng</th><th>Vai trò</th><th>Trạng thái</th><th>Quyền theo tính năng</th><th>Ngày tạo</th><th>Thao tác</th></tr>
      ${rows}</table></div>
    <form id="adminCreateUserForm" class="admin-form" autocomplete="off">
      <h4>Mời / tạo người dùng mới</h4>
      <div class="admin-form-grid">
        <div class="field"><label for="newUserEmail">Email</label>
          <input id="newUserEmail" name="email" type="email" required placeholder="nhanvien@shop.vn"/></div>
        <div class="field"><label for="newUserName">Tên hiển thị</label>
          <input id="newUserName" name="displayName" required placeholder="vd Trần Thị B"/></div>
        <div class="field"><label for="newUserRole">Vai trò</label>
          ${roleSelect('User', 'id="newUserRole" name="role"')}</div>
      </div>
      <button class="btn primary" type="submit">${icon('plus', 15)} Tạo người dùng</button>
      <span class="muted">Mật khẩu tạm sẽ hiện một lần để bạn gửi cho người dùng; họ nên đổi ngay sau lần đăng nhập đầu.</span>
    </form>`;
}

const AUDIT_ACTION_LABELS = {
  'tenant.create': 'Tạo shop', 'tenant.update': 'Cập nhật shop', 'tenant.suspend': 'Tạm khoá shop',
  'tenant.activate': 'Mở lại shop', 'user.create': 'Tạo người dùng', 'user.update': 'Cập nhật người dùng',
  'user.suspend': 'Tạm khoá người dùng', 'user.activate': 'Mở lại người dùng',
  'user.reset-password': 'Đặt lại mật khẩu',
  'impersonation.start': 'Bắt đầu đăng nhập thay mặt', 'impersonation.stop': 'Kết thúc đăng nhập thay mặt',
  'orgunit.create': 'Tạo phòng ban', 'orgunit.update': 'Cập nhật phòng ban', 'orgunit.delete': 'Xoá phòng ban',
  'billing.checkout.simulated': 'Đổi gói (giả lập)', 'billing.cancel': 'Huỷ gia hạn (giả lập)',
  'billing.change_plan': 'Nâng/hạ gói', 'billing.cancel_renewal': 'Huỷ gia hạn (giả lập)',
  'apikey.create': 'Tạo khoá API', 'apikey.revoke': 'Thu hồi khoá API',
  'credential.create': 'Tạo khoá kết nối', 'credential.save': 'Lưu khoá kết nối',
  'credential.delete': 'Xoá khoá kết nối',
  'credential.test': 'Kiểm tra khoá kết nối',
  'notify.sent': 'Gửi thông báo thành công', 'notify.failed': 'Gửi thông báo thất bại',
  'notify.outbox': 'Thông báo chưa gửi thật (hộp thư đi)',
  'promotion.wizard.publish': 'Xuất bản khuyến mãi', 'promotion.wizard.save': 'Lưu khuyến mãi',
  'demo.session.create': 'Tạo phiên dùng thử', 'auth.logout': 'Đăng xuất',
  'quota.blocked': 'Bị chặn hạn mức (quota)',
  'golden.capture': 'Lưu mốc bộ đơn mẫu',
  'plan.gate_blocked': 'Bị chặn tính năng gói Pro',
  'workflow.publish': 'Xuất bản quy trình',
  'pricing.simulate': 'Chạy thử tính giá',
  'demo.reset': 'Đặt lại dữ liệu demo'
};
function auditHtml() {
  let inner;
  if (auditError) inner = `<p class="muted">${esc(auditError)}</p>`;
  else if (!auditEntries?.length)
    inner = '<p class="muted">Chưa có hoạt động quản trị nào được ghi lại cho shop này.</p>';
  else inner = `<div class="table-wrap"><table class="admin-table">
    <tr><th>Thời gian</th><th>Người thực hiện</th><th>Hành động</th><th>Đối tượng</th><th>Chi tiết</th></tr>
    ${auditEntries.map(a => {
      const when = a.createdAt || a.time || a.timestamp || a.at;
      const actor = a.actorEmail || a.actorDisplayName || a.actor || a.userEmail || a.performedBy || '—';
      const action = a.actionLabelVi || AUDIT_ACTION_LABELS[a.action] || a.action || '—';
      const target = a.targetLabel || [a.targetType, a.targetId].filter(Boolean).join(' ')
        || a.target || a.tenantId || '—';
      const details = typeof a.details === 'string' ? a.details
        : a.details ? JSON.stringify(a.details) : (a.detail || a.message || '');
      return `<tr><td>${esc(when ? fmtDateTime(when) : '')}</td>
        <td>${esc(actor)}</td><td>${esc(action)}</td><td>${esc(target)}</td>
        <td class="audit-details">${esc(details)}</td></tr>`;
    }).join('')}</table></div>`;
  return `<div class="admin-section-head"><h3>Nhật ký quản trị</h3>
    <button class="btn small secondary" type="button" data-action="refresh-audit">${icon('refresh', 14)} Tải lại nhật ký</button></div>${inner}`;
}

function orgTreeHtml(units, parentId = null, depth = 0) {
  return units.filter(u => (u.parentId ?? null) === parentId).map(u => `
    <li style="margin-left:${depth * 18}px">
      <strong>${esc(u.name)}</strong>
      <span class="muted">· ${esc(u.memberCount ?? 0)} thành viên${
        (u.permissions || []).length
          ? ` · quyền cấp cho nhóm (kế thừa xuống nhóm con): ${esc(u.permissions.join(', '))}`
          : ' · chưa cấp quyền riêng'}</span>
      <button class="btn small secondary" type="button" data-action="delete-org" data-org-id="${esc(u.id)}">Xoá</button>
      ${orgTreeHtml(units, u.id, depth + 1) ? `<ul class="org-tree">${orgTreeHtml(units, u.id, depth + 1)}</ul>` : ''}
    </li>`).join('');
}
function orgUnitsHtml() {
  const catalog = permissionsCatalog().filter(p => p.key !== 'tenants.manage');
  return `<div class="admin-section-head"><h3>Phòng ban / nhóm</h3></div>
    <p class="muted">Cây phòng ban trong shop. Quyền cấp cho một phòng ban được
      <strong>kế thừa xuống các nhóm con</strong> và cộng thêm vào quyền theo vai trò của thành viên.
      Gán người dùng vào phòng ban ở cột Vai trò trong bảng người dùng phía trên.</p>
    ${orgUnits.length
      ? `<ul class="org-tree">${orgTreeHtml(orgUnits)}</ul>`
      : '<p class="muted">Chưa có phòng ban nào. Tạo phòng ban đầu tiên bằng form bên dưới.</p>'}
    <form id="adminCreateOrgForm" class="admin-form" autocomplete="off">
      <h4>Tạo phòng ban / nhóm</h4>
      <div class="admin-form-grid">
        <div class="field"><label for="newOrgName">Tên phòng ban</label>
          <input id="newOrgName" name="name" required placeholder="vd Kinh doanh"/></div>
        <div class="field"><label for="newOrgParent">Thuộc phòng ban cha</label>
          <select id="newOrgParent" name="parentId">
            <option value="">— Cấp cao nhất —</option>
            ${orgUnits.map(o => `<option value="${esc(o.id)}">${esc(o.name)}</option>`).join('')}
          </select></div>
      </div>
      <div class="perm-list">${catalog.map(p => `
        <label class="perm-item"><input type="checkbox" name="orgPerm" value="${esc(p.key)}"/>
          <span>${esc(p.label)} <code>${esc(p.key)}</code></span></label>`).join('')}</div>
      <button class="btn primary" type="submit">${icon('plus', 15)} Tạo phòng ban</button>
    </form>`;
}

function render() {
  const body = $('adminBody');
  if (!body || !ctx) return;
  body.innerHTML = tempSecretHtml()
    + (ctx.currentUser.isHostAdmin ? tenantsHtml() : '')
    + usersHtml()
    + orgUnitsHtml()
    + auditHtml();
  if (tempSecret) body.querySelector('.temp-password')?.scrollIntoView({behavior: 'smooth', block: 'center'});
}

async function loadAudit() {
  auditEntries = null; auditError = null;
  const sdk = client();
  if (typeof sdk.admin?.audit !== 'function') {
    auditError = 'Nhật ký quản trị chưa sẵn sàng trên máy chủ này.';
    return;
  }
  try {
    auditEntries = unwrapList(await sdk.admin.audit({tenantId: selectedTenantId || undefined, take: 50}),
      ['entries', 'items', 'audit', 'logs']);
  } catch (e) {
    if (e?.status === 403 || e?.status === 401) {
      auditError = errorText(e);
      return;
    }
    try { // older SDK shape: audit(tenantId)
      auditEntries = unwrapList(await sdk.admin.audit(selectedTenantId || undefined),
        ['entries', 'items', 'audit', 'logs']);
    } catch (e2) { auditError = errorText(e2, 'Chưa tải được nhật ký quản trị.'); }
  }
}

async function reload(tenantId) {
  const body = $('adminBody');
  const sdk = client();
  if (ctx.currentUser.isHostAdmin) {
    tenants = unwrapList(await sdk.admin.tenants(), ['tenants', 'items']);
    ctx.onTenants?.(tenants);
    if (tenantId) selectedTenantId = tenantId;
    if (!tenants.some(t => tenantIdOf(t) === selectedTenantId))
      selectedTenantId = tenantIdOf(tenants[0]) || null;
  } else {
    selectedTenantId = ctx.currentUser.tenantId || selectedTenantId;
  }
  await loadUiOptions(selectedTenantId || undefined, {force: true});
  users = selectedTenantId || !ctx.currentUser.isHostAdmin
    ? unwrapList(await sdk.admin.users(selectedTenantId || undefined), ['users', 'items'])
    : [];
  try {
    const org = await api(`/api/admin/org-units?tenantId=${encodeURIComponent(selectedTenantId || '')}`);
    orgUnits = org.units || [];
  } catch { orgUnits = []; }
  await loadAudit();
  if (body) render();
}

export async function loadAdminPanel(nextCtx, tenantId) {
  ctx = nextCtx;
  const body = $('adminBody');
  if (!body) return;
  wireAdmin(body);
  if (!ctx.currentUser && !ctx.authReady) {
    body.innerHTML = '<p class="muted" aria-busy="true">Đang tải dữ liệu quản trị…</p>';
    return;
  }
  if (!ctx.currentUser) {
    body.innerHTML = ctx.loginPromptHtml('quản trị người dùng/shop');
    ctx.wireLoginDemo(body);
    return;
  }
  if (!ctx.hasPermission('users.manage') && !ctx.currentUser.isHostAdmin) {
    body.innerHTML = `<div class="locked-panel">
      <strong>Mục này dành cho quản trị shop.</strong>
      <p class="muted">Tài khoản của bạn (vai trò ${esc(ctx.currentUser.role || 'User')}) chưa có quyền
        quản trị người dùng nên chưa vào được mục này. Bạn vẫn dùng được Quy trình,
        Dữ liệu, PDF và Tổng quan. Hãy nhờ quản trị shop cấp quyền nếu cần.</p></div>`;
    return;
  }
  if (tenantId) selectedTenantId = tenantId;
  body.innerHTML = '<p class="muted">Đang tải dữ liệu quản trị thật từ máy chủ…</p>';
  try {
    await reload(tenantId);
  } catch (e) {
    body.innerHTML = `<div class="locked-panel"><strong>Chưa tải được dữ liệu quản trị.</strong>
      <p class="muted">${esc(errorText(e))}</p></div>`;
  }
}

async function runAction(button, work, successMessage) {
  if (button) button.disabled = true;
  try {
    await work();
    if (successMessage) toast(successMessage);
    await reload();
  } catch (e) {
    toast(errorText(e), 7000);
    try { await reload(); } catch { render(); } // revert inline selects etc.
  } finally {
    if (button?.isConnected) button.disabled = false;
  }
}
const findUser = id => users.find(u => String(userIdOf(u)) === String(id));
const findTenant = id => tenants.find(t => String(tenantIdOf(t)) === String(id));

function wireAdmin(body) {
  if (body.dataset.adminWired) return;
  body.dataset.adminWired = '1';

  body.addEventListener('submit', async event => {
    const form = event.target;
    if (!['adminCreateTenantForm', 'adminCreateUserForm', 'adminCreateOrgForm'].includes(form.id)) return;
    event.preventDefault();
    const data = Object.fromEntries(new FormData(form).entries());
    const submit = form.querySelector('[type="submit"]');
    if (form.id === 'adminCreateTenantForm') {
      await runAction(submit, async () => {
        const result = await client().admin.createTenant({
          tenantId: data.slug.trim(), shopName: data.shopName.trim(), edition: data.edition,
          adminEmail: data.adminEmail.trim(), adminDisplayName: data.adminDisplayName.trim()});
        selectedTenantId = data.slug.trim();
        const password = findTempPassword(result);
        tempSecret = password ? {
          title: `Đã tạo shop “${data.shopName.trim()}” — mật khẩu tạm của quản trị shop`,
          account: data.adminEmail.trim(), password} : null;
        if (!password) toast('Đã tạo shop. Máy chủ không trả mật khẩu tạm — quản trị shop hãy dùng “Quên mật khẩu” hoặc bạn đặt lại mật khẩu ở bảng người dùng.', 8000);
      }, 'Đã tạo shop mới.');
    } else if (form.id === 'adminCreateOrgForm') {
      const permissions = [...form.querySelectorAll('[name="orgPerm"]:checked')].map(x => x.value);
      await runAction(submit, () => api('/api/admin/org-units', {
        method: 'POST',
        body: JSON.stringify({
          name: data.name.trim(),
          parentId: data.parentId ? Number(data.parentId) : null,
          permissions, tenantId: selectedTenantId || undefined})}),
        'Đã tạo phòng ban.');
    } else {
      await runAction(submit, async () => {
        const result = await client().admin.createUser({
          tenantId: selectedTenantId || undefined, email: data.email.trim(),
          displayName: data.displayName.trim(), role: data.role});
        const password = findTempPassword(result);
        tempSecret = password ? {
          title: 'Đã tạo người dùng — mật khẩu tạm',
          account: data.email.trim(), password} : null;
        if (!password) toast('Đã tạo người dùng. Máy chủ không trả mật khẩu tạm — hãy bấm “Đặt lại mật khẩu” để lấy mật khẩu tạm mới.', 8000);
      }, 'Đã tạo người dùng mới.');
    }
  });

  body.addEventListener('change', async event => {
    const el = event.target.closest('[data-action]');
    if (!el) return;
    const {action, tenantId, userId} = el.dataset;
    if (action === 'tenant-picker') {
      selectedTenantId = el.value;
      try { await reload(el.value); } catch (e) { toast(errorText(e), 7000); }
    } else if (action === 'tenant-edition') {
      const tenant = findTenant(tenantId);
      await runAction(el, () => client().admin.updateTenant(tenantId, {edition: el.value}),
        `Đã đổi gói của shop “${tenant?.shopName || tenantId}” sang ${el.value}.`);
    } else if (action === 'user-org') {
      const user = findUser(userId);
      await runAction(el, () => client().admin.updateUser((user ? userIdOf(user) : userId),
        {orgUnitId: el.value ? Number(el.value) : null}),
        el.value ? 'Đã gán người dùng vào phòng ban.' : 'Đã bỏ gán phòng ban.');
    } else if (action === 'user-role') {
      const user = findUser(userId);
      await runAction(el, () => client().admin.updateUser((user ? userIdOf(user) : userId), {role: el.value}),
        `Đã đổi vai trò của ${user?.email || 'người dùng'} thành ${el.value === 'Admin' ? 'Quản trị shop' : 'Người dùng'}.`);
    }
  });

  body.addEventListener('click', async event => {
    const el = event.target.closest('[data-action]');
    if (!el || el.tagName === 'SELECT') return;
    const {action, tenantId, userId} = el.dataset;
    const user = userId ? findUser(userId) : null;
    const tenant = tenantId ? findTenant(tenantId) : null;
    switch (action) {
      case 'copy-temp': {
        const value = $('tempPasswordValue')?.textContent || tempSecret?.password || '';
        try {
          await navigator.clipboard.writeText(value);
          toast('Đã sao chép mật khẩu tạm. Hãy gửi cho người dùng qua kênh riêng.');
        } catch {
          const range = document.createRange();
          range.selectNodeContents($('tempPasswordValue'));
          const selection = getSelection();
          selection.removeAllRanges(); selection.addRange(range);
          toast('Trình duyệt chưa cho sao chép tự động — mật khẩu đã được bôi đen, bấm Ctrl+C để sao chép.', 7000);
        }
        break;
      }
      case 'dismiss-temp':
        tempSecret = null;
        render();
        break;
      case 'select-tenant':
        selectedTenantId = tenantId;
        try { await reload(tenantId); } catch (e) { toast(errorText(e), 7000); }
        break;
      case 'suspend-tenant':
        if (!await confirmDialog({title: 'Tạm khoá shop?', message: `Tạm khoá shop “${tenant?.shopName || tenantId}”? Người dùng của shop sẽ không đăng nhập/dùng được cho tới khi bạn mở lại.`, confirmLabel: 'Đồng ý'})) return;
        await runAction(el, () => client().admin.suspendTenant(tenantId), 'Đã tạm khoá shop.');
        break;
      case 'activate-tenant':
        await runAction(el, () => client().admin.activateTenant(tenantId), 'Đã mở lại shop.');
        break;
      case 'suspend-user':
        if (!await confirmDialog({title: 'Tạm khoá tài khoản?', message: `Tạm khoá tài khoản ${user?.email || ''}? Người dùng này sẽ không đăng nhập được cho tới khi bạn mở lại.`, confirmLabel: 'Đồng ý'})) return;
        await runAction(el, () => client().admin.suspendUser((user ? userIdOf(user) : userId)), 'Đã tạm khoá người dùng.');
        break;
      case 'activate-user':
        await runAction(el, () => client().admin.activateUser((user ? userIdOf(user) : userId)), 'Đã mở lại người dùng.');
        break;
      case 'reset-password':
        if (!await confirmDialog({title: 'Đặt lại mật khẩu?', message: `Đặt lại mật khẩu cho ${user?.email || 'người dùng này'}? Mật khẩu cũ sẽ hết hiệu lực ngay, mật khẩu tạm mới chỉ hiện một lần.`, confirmLabel: 'Đồng ý'})) return;
        await runAction(el, async () => {
          const result = await client().admin.resetUserPassword((user ? userIdOf(user) : userId));
          const password = findTempPassword(result);
          tempSecret = password ? {
            title: 'Mật khẩu tạm mới', account: user?.email || '', password} : null;
          if (!password) toast('Đã đặt lại mật khẩu nhưng máy chủ không trả mật khẩu tạm.', 7000);
        }, 'Đã đặt lại mật khẩu.');
        break;
      case 'save-permissions': {
        const editor = el.closest('.perm-editor');
        const permissions = [...editor.querySelectorAll('[data-perm]:checked')].map(x => x.dataset.perm);
        await runAction(el, () => client().admin.updateUser((user ? userIdOf(user) : userId), {permissions}),
          `Đã lưu quyền tuỳ chỉnh cho ${user?.email || 'người dùng'} (${permissions.length} quyền).`);
        break;
      }
      case 'reset-permissions':
        if (!await confirmDialog({title: 'Đưa quyền về mặc định?', message: `Đưa quyền của ${user?.email || 'người dùng này'} về mặc định theo vai trò?`, confirmLabel: 'Đồng ý'})) return;
        await runAction(el, () => client().admin.updateUser((user ? userIdOf(user) : userId), {permissions: null}),
          'Đã đưa quyền về mặc định theo vai trò.');
        break;
      case 'impersonate': {
        if (!await confirmDialog({title: 'Đăng nhập thay mặt?', message: `Đăng nhập với tư cách quản trị shop “${tenant?.shopName || tenantId}”?\n` +
          'Bạn sẽ thấy banner rõ ràng, có nút thoát, và mọi thao tác đều ghi nhật ký kiểm toán.', confirmLabel: 'Đồng ý'})) return;
        el.disabled = true;
        try {
          const session = await api('/api/admin/impersonate', {
            method: 'POST', body: JSON.stringify({tenantId})});
          setAuthSession(session.token, session.user);
          toast('Đang đăng nhập thay mặt quản trị shop. Bấm “Thoát đăng nhập thay mặt” trên banner để quay lại tài khoản quản trị toàn hệ thống.', 8000);
          location.reload();
        } catch (e) { toast(errorText(e), 7000); el.disabled = false; }
        break;
      }
      case 'delete-org': {
        if (!await confirmDialog({title: 'Xoá phòng ban này?', message: 'Xoá phòng ban này? Nhóm con chuyển lên cấp cha, thành viên bỏ gán (không xoá người dùng).', confirmLabel: 'Đồng ý'})) return;
        await runAction(el, () => api(
          `/api/admin/org-units/${el.dataset.orgId}?tenantId=${encodeURIComponent(selectedTenantId || '')}`,
          {method: 'DELETE'}), 'Đã xoá phòng ban.');
        break;
      }
      case 'refresh-audit':
        await loadAudit();
        render();
        break;
    }
  });
}
