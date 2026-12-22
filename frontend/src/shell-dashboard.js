/* Muonroi Studio — SaaS shell (<mu-app-shell> from
   @muonroi/ui-engine-components) + dashboard trang chủ + quản trị
   người dùng/tenant. Số liệu thật từ /api/admin/* qua client SDK;
   menu ẩn/khoá theo quyền của người dùng (máy chủ vẫn kiểm tra lại).
   Chuỗi hiển thị tiếng Việt cho end user. */
import { defineMuComponents } from '@muonroi/ui-engine-components';
import { loadAdminPanel } from './admin.js';
import { client } from './api.js';
import { isAuthReady } from './auth.js';
import { $, esc, fmtDateTime, planLabel, toast } from './util.js';

const TAB_TITLES = {
  dashboard: 'Tổng quan',
  workflow: 'Quy trình',
  data: 'Dữ liệu của tôi',
  pdf: 'Thiết kế PDF',
  runs: 'Lịch sử chạy',
  logs: 'Nhật ký hệ thống',
  outbox: 'Hộp thư đi',
  credentials: 'Kết nối & khoá',
  billing: 'Gói & thanh toán',
  admin: 'Quản trị',
  advanced: 'Ruleset động & phân quyền'
};

let currentUser = null;
let switchTabFn = null;
let shellEl = null;

function hasPermission(permission) {
  if (!currentUser) return false;
  if (currentUser.isHostAdmin) return true;
  return (currentUser.permissions || []).includes(permission);
}

/* Sidebar là lớp điều hướng duy nhất: tên/thứ tự khớp TAB_TITLES và hàng
   tab ẩn trong studio.html. Mục kỹ thuật (nhúng thử giao diện, tài liệu
   API) nằm trong "Nâng cao" ở Quản trị, không hiện mặc định. */
function navItems() {
  const items = [
    {id: 'dashboard', label: 'Tổng quan', icon: 'home'},
    {id: 'workflow', label: 'Quy trình', icon: 'workflow'},
    {id: 'data', label: 'Dữ liệu của tôi', icon: 'database'},
    {id: 'pdf', label: 'Thiết kế PDF', icon: 'receipt'},
    {id: 'runs', label: 'Lịch sử chạy', icon: 'history'},
    {id: 'logs', label: 'Nhật ký hệ thống', icon: 'list'},
    {id: 'outbox', label: 'Hộp thư đi', icon: 'inbox'},
    {id: 'billing', label: 'Gói & thanh toán', icon: 'receipt'}
  ];
  if (hasPermission('credentials.manage') || currentUser?.isHostAdmin)
    items.push({id: 'credentials', label: 'Kết nối & khoá', icon: 'key'});
  if (hasPermission('users.manage') || currentUser?.isHostAdmin)
    items.push({id: 'admin', label: 'Quản trị', icon: 'users'});
  if (hasPermission('users.manage') || currentUser?.isHostAdmin)
    items.push({id: 'advanced', label: 'Ruleset động & phân quyền', icon: 'shield'});
  return items;
}

function renderShellUser() {
  if (!shellEl) return;
  shellEl.navItems = navItems();
  shellEl.user = currentUser;
  shellEl.setAttribute('tenant-name',
    currentUser?.isHostAdmin ? 'Toàn hệ thống'
      : (currentUser?.shopName || (currentUser ? 'Shop của bạn' : 'Chưa đăng nhập')));
}

export function setShellTitle(tab) {
  const title = $('shellTitle');
  if (title) title.textContent = TAB_TITLES[tab] || 'Muonroi Studio';
  if (shellEl) shellEl.active = tab;
}

export function initShell(switchTab) {
  switchTabFn = switchTab;
  defineMuComponents();
  shellEl = $('appShell');
  if (!shellEl) return;
  renderShellUser();
  shellEl.addEventListener('navigate', (event) => {
    switchTabFn?.(event.detail.id);
    document.querySelector('main')?.scrollIntoView({behavior: 'smooth'});
  });
  shellEl.addEventListener('logout', () => $('logoutBtn')?.click());
  shellEl.addEventListener('tenant-change', (event) => {
    toast('Đã chuyển shop đang xem. Danh sách người dùng bên dưới thuộc shop này.');
    loadAdmin(event.detail.tenantId);
  });
  // auth.js phát sự kiện này mỗi khi đăng nhập/đăng xuất/khôi phục phiên.
  window.addEventListener('muonroi-auth', (event) => {
    currentUser = event.detail?.user || null;
    renderShellUser();
    if (document.querySelector('#tab-dashboard.active')) loadDashboard();
    if (document.querySelector('#tab-admin.active')) loadAdmin();
  });
  $('dashLoginDemo')?.addEventListener('click', () => {
    document.querySelector('#loginBtn')?.click();
    setTimeout(() => $('authDemo')?.click(), 50);
  });
  $('adminLoginDemo')?.addEventListener('click', () => {
    document.querySelector('#loginBtn')?.click();
    setTimeout(() => $('authDemo')?.click(), 50);
  });
  $('dashRefresh')?.addEventListener('click', loadDashboard);
  $('adminRefresh')?.addEventListener('click', () => loadAdmin());
}

function loginPromptHtml(what) {
  return `<div class="locked-panel">
    <strong>Đăng nhập để xem ${esc(what)}</strong>
    <p class="muted">Số liệu thật của shop bạn chỉ hiện sau khi đăng nhập.
      Bấm Dùng thử ngay để có shop riêng, hoặc vào tài khoản demo chung một chạm.</p>
    <button class="btn primary" data-guest-login type="button">Dùng thử ngay</button>
    <button class="btn secondary" data-login-demo type="button">Vào tài khoản demo</button>
  </div>`;
}

function wireLoginDemo(container) {
  container?.querySelector('[data-guest-login]')?.addEventListener('click', () =>
    document.querySelector('#authArea [data-guest-login]')?.click());
  container?.querySelector('[data-login-demo]')?.addEventListener('click', () => {
    document.querySelector('#loginBtn')?.click();
    setTimeout(() => $('authDemo')?.click(), 50);
  });
}

const COUNT_CARDS = [
  ['workflows', 'Quy trình đã lưu', 'workflow'],
  ['pdfTemplates', 'Mẫu PDF', 'pdf'],
  ['users', 'Người dùng', 'admin'],
  ['runsLast7Days', 'Lượt chạy 7 ngày qua', 'runs'],
  ['runsTotal', 'Tổng lượt chạy', 'runs'],
  ['executions', 'Lượt tính giá/quy tắc', 'workflow']
];

export async function loadDashboard() {
  const body = $('dashboardBody');
  if (!body) return;
  if (!currentUser && !isAuthReady()) {
    body.innerHTML = '<p class="muted" aria-busy="true">Đang tải tổng quan của shop…</p>';
    return;
  }
  if (!currentUser) {
    body.innerHTML = loginPromptHtml('tổng quan của shop');
    wireLoginDemo(body);
    return;
  }
  if (!hasPermission('dashboard.view')) {
    body.innerHTML = `<div class="locked-panel"><strong>Tài khoản của bạn chưa có quyền xem tổng quan.</strong>
      <p class="muted">Hãy nhờ quản trị shop cấp quyền xem tổng quan, hoặc vào tài khoản demo để xem thử.</p></div>`;
    return;
  }
  body.innerHTML = '<p class="muted">Đang tải số liệu thật từ máy chủ…</p>';
  try {
    const stats = await client().admin.dashboard();
    const counts = stats.counts || {};
    if (shellEl && stats.edition) shellEl.setAttribute('edition', stats.edition);
    if (shellEl && stats.shopName) shellEl.setAttribute('tenant-name', stats.shopName);
    const cards = COUNT_CARDS.map(([key, label, tab]) => {
      // Thẻ quy trình tách rõ đã xuất bản/nháp theo bản mới nhất — khớp
      // huy hiệu ở "Quy trình của tôi", không ghi tổng số như thể tất cả
      // đã xuất bản (blind vòng 6).
      const sub = key === 'workflows' && counts.workflowsPublished != null
        ? `<span class="stat-label">${esc(counts.workflowsPublished)} đã xuất bản · ${esc(counts.workflowsDraft ?? 0)} nháp${
            counts.workflowsDraftWithPublishedVersion
              ? ` (trong đó ${esc(counts.workflowsDraftWithPublishedVersion)} nháp vẫn có bản đã xuất bản đang chạy)` : ''}</span>`
        : '';
      return `<button class="stat-card" data-goto="${tab}" type="button">
         <span class="stat-num">${esc(counts[key] ?? 0)}</span>
         <span class="stat-label">${esc(label)}</span>${sub}
       </button>`;
    }).join('');
    const runs = (stats.recentRuns || []).length
      ? `<div class="table-wrap"><table><tr><th>Lượt chạy</th><th>Quy trình</th><th>Trạng thái</th><th>Thời gian</th></tr>
         ${stats.recentRuns.map(r => `<tr><td>#${esc(r.id ?? '')}</td>
           <td>${esc(r.workflowName ?? r.workflowId ?? '')}</td>
           <td>${esc({success: 'Thành công', failed: 'Thất bại', partial: 'Xong nhưng có lỗi', running: 'Đang chạy'}[r.status] || r.status || '')}</td>
           <td>${esc(r.startedAt ? fmtDateTime(r.startedAt) : '')}</td></tr>`).join('')}
         </table></div>`
      : '<p class="muted">Chưa có lượt chạy thật nào. Xuất bản một quy trình rồi bấm “Chạy thật ngay”, hoặc gửi dữ liệu thử — lượt chạy sẽ hiện tại đây và ở mục Lịch sử chạy.</p>';
    body.innerHTML = `
      <div class="dash-head">
        <div>
          <strong>${esc(stats.shopName || (stats.isHostAdmin ? 'Toàn hệ thống' : 'Shop của bạn'))}</strong>
          <span class="muted"> · Vai trò ${stats.isHostAdmin ? 'Quản trị toàn hệ thống'
            : stats.role === 'Admin' ? 'Quản trị shop' : 'Người dùng'}</span>
        </div>
        <span class="edition-badge">Gói ${esc(planLabel(stats.subscriptionPlan || stats.plan || stats.edition || 'Free'))}${
          stats.subscriptionStatus ? ` · ${esc({active:'đang hoạt động', trialing:'đang dùng thử',
            'past-due':'quá hạn thanh toán', cancelled:'đã huỷ'}[stats.subscriptionStatus]
            || stats.subscriptionStatus)}` : ''}</span>
        ${stats.licenseTier ? `<span class="muted">Bản quyền hệ thống: ${esc(stats.licenseTier)}${stats.licenseValid ? '' : ' (chưa hợp lệ)'}</span>` : ''}
      </div>
      <div class="stat-grid">${cards}</div>
      <h3>Lượt chạy gần đây</h3>${runs}`;
    body.querySelectorAll('[data-goto]').forEach(b =>
      b.addEventListener('click', () => switchTabFn?.(b.dataset.goto)));
  } catch (e) {
    body.innerHTML = `<div class="locked-panel"><strong>Chưa tải được tổng quan.</strong>
      <p class="muted">${esc(e.message || 'Máy chủ chưa phản hồi. Hãy thử lại sau ít phút.')}</p></div>`;
  }
}

/* Admin write ops (tenant/user CRUD, permissions, audit) live in
   admin.js; the shell only supplies the session context. */
export function loadAdmin(tenantId) {
  return loadAdminPanel({
    currentUser,
    authReady: isAuthReady(),
    hasPermission,
    loginPromptHtml,
    wireLoginDemo,
    onTenants: tenants => { if (shellEl) shellEl.tenants = tenants; }
  }, tenantId);
}
