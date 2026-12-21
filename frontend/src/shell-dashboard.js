/* Muonroi Studio — SaaS shell (<mu-app-shell> from
   @muonroi/ui-engine-components) + dashboard trang chủ + quản trị
   người dùng/tenant. Số liệu thật từ /api/admin/* qua client SDK;
   menu ẩn/khoá theo quyền của người dùng (máy chủ vẫn kiểm tra lại).
   Chuỗi hiển thị tiếng Việt cho end user. */
import { defineMuComponents } from '@muonroi/ui-engine-components';
import { client } from './api.js';
import { $, esc, toast } from './util.js';

const TAB_TITLES = {
  dashboard: 'Tổng quan',
  workflow: 'Quy trình',
  data: 'Dữ liệu của tôi',
  pdf: 'Thiết kế PDF',
  runs: 'Lịch sử chạy',
  logs: 'Nhật ký hệ thống',
  outbox: 'Hộp thư đi',
  admin: 'Quản trị'
};

let currentUser = null;
let switchTabFn = null;
let shellEl = null;

function hasPermission(permission) {
  if (!currentUser) return false;
  if (currentUser.isHostAdmin) return true;
  return (currentUser.permissions || []).includes(permission);
}

/* Menu sidebar theo quyền: chưa đăng nhập thấy mục cơ bản (bấm vào sẽ được
   mời đăng nhập); User thường không thấy Quản trị; chỉ host thấy tenant. */
function navItems() {
  const items = [
    {id: 'dashboard', label: 'Tổng quan', icon: 'home'},
    {id: 'workflow', label: 'Quy trình', icon: 'workflow'},
    {id: 'data', label: 'Dữ liệu của tôi', icon: 'database'},
    {id: 'pdf', label: 'Thiết kế PDF', icon: 'receipt'},
    {id: 'runs', label: 'Lịch sử chạy', icon: 'history'},
    {id: 'logs', label: 'Nhật ký hệ thống', icon: 'list'},
    {id: 'outbox', label: 'Hộp thư đi', icon: 'inbox'}
  ];
  if (hasPermission('users.manage') || currentUser?.isHostAdmin)
    items.push({id: 'admin', label: currentUser?.isHostAdmin ? 'Quản trị hệ thống' : 'Người dùng & shop', icon: 'users'});
  items.push({id: 'components', label: 'Nhúng thử component', icon: 'sparkles'});
  return items;
}

function renderShellUser() {
  if (!shellEl) return;
  shellEl.navItems = navItems();
  shellEl.user = currentUser;
  shellEl.setAttribute('tenant-name',
    currentUser?.isHostAdmin ? 'Host (toàn hệ thống)'
      : (currentUser?.tenantId || 'Chưa đăng nhập'));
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
    const id = event.detail.id;
    if (id === 'components') { location.href = '/components-demo.html'; return; }
    switchTabFn?.(id);
    document.querySelector('main')?.scrollIntoView({behavior: 'smooth'});
  });
  shellEl.addEventListener('logout', () => $('logoutBtn')?.click());
  shellEl.addEventListener('tenant-change', (event) => {
    toast(`Đã chọn shop “${event.detail.tenantId}”. Danh sách người dùng bên dưới thuộc shop này.`);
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
      Thử ngay bằng tài khoản demo (quản trị shop demo) — một chạm là vào.</p>
    <button class="btn primary" data-login-demo type="button">Đăng nhập bằng tài khoản demo</button>
  </div>`;
}

function wireLoginDemo(container) {
  container?.querySelector('[data-login-demo]')?.addEventListener('click', () => {
    document.querySelector('#loginBtn')?.click();
    setTimeout(() => $('authDemo')?.click(), 50);
  });
}

const COUNT_CARDS = [
  ['workflows', 'Quy trình đã lưu', 'workflow'],
  ['pdfTemplates', 'Mẫu PDF', 'pdf'],
  ['users', 'Người dùng', 'admin'],
  ['runsLast7Days', 'Lần chạy 7 ngày qua', 'runs'],
  ['runsTotal', 'Tổng lần chạy', 'runs'],
  ['executions', 'Lượt tính giá/quy tắc', 'workflow']
];

export async function loadDashboard() {
  const body = $('dashboardBody');
  if (!body) return;
  if (!currentUser) {
    body.innerHTML = loginPromptHtml('tổng quan của shop');
    wireLoginDemo(body);
    return;
  }
  if (!hasPermission('dashboard.view')) {
    body.innerHTML = `<div class="locked-panel"><strong>Tài khoản của bạn chưa có quyền xem tổng quan.</strong>
      <p class="muted">Hãy nhờ quản trị shop cấp quyền “dashboard.view”, hoặc đăng nhập bằng tài khoản demo để xem thử.</p></div>`;
    return;
  }
  body.innerHTML = '<p class="muted">Đang tải số liệu thật từ máy chủ…</p>';
  try {
    const stats = await client().admin.dashboard();
    const counts = stats.counts || {};
    if (shellEl && stats.edition) shellEl.setAttribute('edition', stats.edition);
    if (shellEl && stats.shopName) shellEl.setAttribute('tenant-name', stats.shopName);
    const cards = COUNT_CARDS.map(([key, label, tab]) =>
      `<button class="stat-card" data-goto="${tab}" type="button">
         <span class="stat-num">${esc(counts[key] ?? 0)}</span>
         <span class="stat-label">${esc(label)}</span>
       </button>`).join('');
    const runs = (stats.recentRuns || []).length
      ? `<table><tr><th>Lần chạy</th><th>Quy trình</th><th>Trạng thái</th><th>Thời gian</th></tr>
         ${stats.recentRuns.map(r => `<tr><td>#${esc(r.id ?? '')}</td>
           <td>${esc(r.workflowName ?? r.workflowId ?? '')}</td>
           <td>${esc(r.status ?? '')}</td>
           <td>${esc(r.startedAt ? new Date(r.startedAt).toLocaleString('vi-VN') : '')}</td></tr>`).join('')}
         </table>`
      : '<p class="muted">Chưa có lần chạy thật nào. Xuất bản một quy trình rồi bấm “Chạy thật ngay”, hoặc gửi webhook thử — lần chạy sẽ hiện tại đây và ở tab Lịch sử chạy.</p>';
    body.innerHTML = `
      <div class="dash-head">
        <div>
          <strong>${esc(stats.shopName || (stats.isHostAdmin ? 'Toàn hệ thống (host)' : stats.tenantId || ''))}</strong>
          <span class="muted"> · Vai trò ${stats.isHostAdmin ? 'Host admin' : esc(stats.role || '')}</span>
        </div>
        <span class="edition-badge">Gói ${esc(stats.edition || 'Free')}${
          stats.licenseTier ? ` · License ${esc(stats.licenseTier)}${stats.licenseValid ? '' : ' (chưa hợp lệ)'}` : ''}${
          stats.subscriptionStatus ? ` · ${esc(stats.subscriptionStatus)}` : ''}</span>
      </div>
      <div class="stat-grid">${cards}</div>
      <h3>Lần chạy gần đây</h3>${runs}`;
    body.querySelectorAll('[data-goto]').forEach(b =>
      b.addEventListener('click', () => switchTabFn?.(b.dataset.goto)));
  } catch (e) {
    body.innerHTML = `<div class="locked-panel"><strong>Chưa tải được tổng quan.</strong>
      <p class="muted">${esc(e.message || 'Máy chủ chưa phản hồi. Hãy thử lại sau ít phút.')}</p></div>`;
  }
}

function usersTable(users) {
  if (!users.length) return '<p class="muted">Shop này chưa có người dùng nào.</p>';
  return `<table><tr><th>Người dùng</th><th>Email</th><th>Vai trò</th><th>Quyền</th><th>Ngày tạo</th></tr>
    ${users.map(u => `<tr>
      <td><strong>${esc(u.displayName || u.email || '')}</strong>${u.isHostAdmin ? ' <span class="edition-badge">Host</span>' : ''}</td>
      <td>${esc(u.email || '')}</td>
      <td>${esc(u.role || 'User')}</td>
      <td class="muted">${esc((u.permissions || []).join(', '))}</td>
      <td>${esc(u.createdAt ? new Date(u.createdAt).toLocaleDateString('vi-VN') : '')}</td>
    </tr>`).join('')}</table>`;
}

function tenantsTable(tenants) {
  if (!tenants.length) return '<p class="muted">Chưa có shop (tenant) nào.</p>';
  return `<table><tr><th>Shop</th><th>Mã tenant</th><th>Gói (edition)</th><th>Đăng ký</th><th>Người dùng</th></tr>
    ${tenants.map(t => `<tr>
      <td><strong>${esc(t.shopName || t.tenantId)}</strong></td>
      <td><code>${esc(t.tenantId)}</code></td>
      <td>${esc(t.edition || 'Free')}</td>
      <td>${esc(t.subscriptionStatus || '—')}</td>
      <td>${esc(t.userCount ?? 0)}</td>
    </tr>`).join('')}</table>`;
}

export async function loadAdmin(tenantId) {
  const body = $('adminBody');
  if (!body) return;
  if (!currentUser) {
    body.innerHTML = loginPromptHtml('quản trị người dùng/shop');
    wireLoginDemo(body);
    return;
  }
  if (!hasPermission('users.manage') && !currentUser.isHostAdmin) {
    body.innerHTML = `<div class="locked-panel">
      <strong>Mục này dành cho quản trị shop.</strong>
      <p class="muted">Tài khoản của bạn (vai trò ${esc(currentUser.role || 'User')}) chưa có quyền
        “users.manage” nên không xem được danh sách người dùng. Bạn vẫn dùng được Quy trình,
        Dữ liệu, PDF và Tổng quan. Hãy nhờ quản trị shop cấp quyền nếu cần.</p></div>`;
    return;
  }
  body.innerHTML = '<p class="muted">Đang tải danh sách thật từ máy chủ…</p>';
  try {
    const sdk = client();
    let html = '';
    if (currentUser.isHostAdmin) {
      const tenants = await sdk.admin.tenants();
      if (shellEl) shellEl.tenants = tenants;
      html += `<h3>Các shop (tenant) trong hệ thống</h3>${tenantsTable(tenants)}`;
      const chosen = tenantId || tenants[0]?.tenantId;
      const users = await sdk.admin.users(chosen);
      html += `<h3 style="margin-top:18px">Người dùng của shop “${esc(chosen || '')}”</h3>
        <p class="muted">Đổi shop ở hộp chọn tenant trên sidebar để xem người dùng của shop khác.</p>
        ${usersTable(users)}`;
    } else {
      const users = await sdk.admin.users();
      html += `<h3>Người dùng trong shop của bạn</h3>
        <p class="muted">Người dùng mới tự đăng ký sẽ vào shop này với vai trò User.
          Việc mời người dùng, đổi vai trò và khoá tài khoản sẽ có ở đợt sau.</p>
        ${usersTable(users)}`;
    }
    body.innerHTML = html;
  } catch (e) {
    body.innerHTML = `<div class="locked-panel"><strong>Chưa tải được dữ liệu quản trị.</strong>
      <p class="muted">${esc(e.status === 403
        ? 'Máy chủ từ chối: tài khoản của bạn chưa có quyền cho mục này.'
        : (e.message || 'Máy chủ chưa phản hồi. Hãy thử lại sau ít phút.'))}</p></div>`;
  }
}
