/* Muonroi Studio — đăng nhập người dùng (tiếng Việt cho end user).
   Phiên đăng nhập: token lưu sessionStorage (mất khi đóng tab) + cookie
   HttpOnly do máy chủ đặt. Chưa đăng nhập vẫn xem/chạy thử được; lưu,
   xuất bản, chạy thật và kích hoạt giao diện cần đăng nhập (hoặc ApiKey). */
import { api, client, loadUiActivation, setAuthSession } from './api.js';
import { $, toast } from './util.js';

export const DEMO_EMAIL = 'demo@muonroi.com';
export const DEMO_PASSWORD = 'Demo@12345';
export const HOST_EMAIL = 'host@muonroi.com';
export const HOST_PASSWORD = 'Host@12345';

const esc = (v) => String(v ?? '').replace(/[&<>"']/g,
  (c) => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));

let mode = 'login'; // login | register
let currentUser = null;

export function getCurrentUser() { return currentUser; }

function renderSessionBanner() {
  const banner = $('sessionBanner');
  if (!banner) return;
  if (currentUser?.impersonatedBy) {
    banner.hidden = false;
    banner.className = 'session-banner impersonation';
    banner.innerHTML =
      `<span><strong>Đang đăng nhập thay mặt</strong> ${esc(currentUser.displayName || currentUser.email)}` +
      ` (shop ${esc(currentUser.tenantId)}) — host ${esc(currentUser.impersonatedBy.email || '')} ` +
      `đang xem/thao tác như quản trị shop này. Mọi thao tác đều được ghi nhật ký kiểm toán.</span>` +
      `<button id="stopImpersonateBtn" class="btn small primary" type="button">Thoát đăng nhập thay mặt</button>`;
    $('stopImpersonateBtn').addEventListener('click', stopImpersonation);
    return;
  }
  if (currentUser?.isGuest || currentUser?.isDemoSession) {
    // BE stores DemoExpiresAt as UTC DateTime; JSON may omit the zone
    // suffix, and a naive string would parse as local time (+07) making
    // a fresh 2h session look already expired ("0 phút"). Force UTC.
    const rawExpires = currentUser.demoExpiresAt;
    const expires = rawExpires
      ? new Date(/(Z|[+-]\d{2}:?\d{2})$/.test(rawExpires)
          ? rawExpires : `${rawExpires}Z`)
      : null;
    const mins = expires && !Number.isNaN(expires)
      ? Math.round((expires - Date.now()) / 60000) : null;
    const ttlText = mins == null || mins <= 0
      ? '2 giờ không hoạt động'
      : mins >= 90
        ? `khoảng ${Math.round(mins / 60)} giờ không hoạt động`
        : `khoảng ${mins} phút không hoạt động`;
    banner.hidden = false;
    banner.className = 'session-banner demo';
    banner.innerHTML =
      `<span><strong>Phiên dùng thử — shop riêng của bạn</strong> (${esc(currentUser.tenantId)}). ` +
      `Dữ liệu tự xoá sau ${ttlText}; ` +
      `khách khác không thấy dữ liệu của bạn. Muốn giữ lâu dài hãy đăng ký tài khoản thật.</span>`;
    return;
  }
  banner.hidden = true;
  banner.innerHTML = '';
}

async function stopImpersonation() {
  try {
    const session = await api('/api/admin/impersonate/stop', {method: 'POST', body: '{}'});
    setAuthSession(session.token, session.user);
    toast('Đã thoát đăng nhập thay mặt, quay lại tài khoản host.');
    location.reload();
  } catch (e) { toast(e.message || 'Chưa thoát được phiên thay mặt.', 7000); }
}

export async function startGuestSession() {
  const session = await api('/api/auth/guest', {method: 'POST', body: '{}'});
  setAuthSession(session.token, session.user);
  currentUser = session.user;
  renderAuthState();
  toast('Đã tạo shop dùng thử riêng cho bạn — dữ liệu tự xoá sau 2 giờ không hoạt động.', 8000);
  location.reload();
}

function renderAuthState() {
  window.dispatchEvent(new CustomEvent('muonroi-auth', {detail: {user: currentUser}}));
  renderSessionBanner();
  const area = $('authArea');
  if (!area) return;
  if (currentUser) {
    area.innerHTML =
      `<span class="badge" title="Shop (tenant): ${esc(currentUser.tenantId || 'default')}">` +
      `Xin chào, ${esc(currentUser.displayName || currentUser.email)}` +
      ` · ${currentUser.isHostAdmin ? 'Host admin' : esc(currentUser.role || 'User')}</span>` +
      `<button id="logoutBtn" class="btn small secondary" type="button">Đăng xuất</button>`;
    $('logoutBtn').addEventListener('click', logout);
  } else {
    area.innerHTML =
      `<button class="btn small primary" type="button" data-guest-login>Dùng thử ngay</button>` +
      `<button id="loginBtn" class="btn small secondary" type="button">Đăng nhập</button>`;
    $('loginBtn').addEventListener('click', () => openAuthModal('login'));
    area.querySelector('[data-guest-login]').addEventListener('click', async (e) => {
      e.target.disabled = true;
      try { await startGuestSession(); }
      catch (err) { toast(err.message || 'Chưa tạo được phiên dùng thử.', 7000); e.target.disabled = false; }
    });
  }
}

export function openAuthModal(nextMode = 'login') {
  mode = nextMode;
  renderMode();
  $('authModal').hidden = false;
  $('authEmail').focus();
}

function closeAuthModal() { $('authModal').hidden = true; }

function renderMode() {
  const register = mode === 'register';
  $('authTitle').textContent = register ? 'Tạo tài khoản mới' : 'Đăng nhập Muonroi Studio';
  $('authSubmit').textContent = register ? 'Tạo tài khoản và vào Studio' : 'Đăng nhập';
  $('authNameRow').hidden = !register;
  $('authSwitchText').textContent = register ? 'Đã có tài khoản?' : 'Chưa có tài khoản?';
  $('authSwitch').textContent = register ? 'Đăng nhập' : 'Đăng ký miễn phí';
  $('authError').textContent = '';
}

async function submitAuth(email, password, displayName) {
  const sdk = client();
  const session = mode === 'register'
    ? await sdk.auth.register({email, password, displayName: displayName || undefined})
    : await sdk.auth.login({email, password});
  setAuthSession(session.token, session.user);
  currentUser = session.user;
  renderAuthState();
  closeAuthModal();
  toast(`Đăng nhập thành công. Xin chào ${currentUser.displayName || currentUser.email}!`);
  location.reload();
}

async function logout() {
  try { await client().auth.logout(); } catch { /* vẫn xoá phiên phía trình duyệt */ }
  setAuthSession(null, null);
  currentUser = null;
  window.__muonroiActivation = undefined;
  renderAuthState();
  toast('Đã đăng xuất.');
  location.reload();
}

export async function initAuth() {
  $('authClose').addEventListener('click', closeAuthModal);
  $('authLater').addEventListener('click', closeAuthModal);
  $('authSwitch').addEventListener('click', () => {
    mode = mode === 'login' ? 'register' : 'login';
    renderMode();
  });
  const quickLogin = async (email, password) => {
    mode = 'login';
    $('authEmail').value = email;
    $('authPassword').value = password;
    $('authError').textContent = '';
    try { await submitAuth(email, password); }
    catch (e) { $('authError').textContent = e.message; }
  };
  $('authDemo').addEventListener('click', () => quickLogin(DEMO_EMAIL, DEMO_PASSWORD));
  $('authGuest')?.addEventListener('click', async () => {
    $('authError').textContent = '';
    try { await startGuestSession(); }
    catch (e) { $('authError').textContent = e.message || 'Chưa tạo được phiên dùng thử.'; }
  });
  $('authHost')?.addEventListener('click', () => quickLogin(HOST_EMAIL, HOST_PASSWORD));
  $('authForm').addEventListener('submit', async (event) => {
    event.preventDefault();
    $('authError').textContent = '';
    $('authSubmit').disabled = true;
    try {
      await submitAuth($('authEmail').value.trim(), $('authPassword').value,
        $('authName').value.trim());
    } catch (e) {
      $('authError').textContent = e.message || 'Chưa đăng nhập được, hãy thử lại.';
    } finally {
      $('authSubmit').disabled = false;
    }
  });

  // Khôi phục phiên cũ (nếu token còn hạn) qua /api/auth/me.
  const savedUser = sessionStorage.getItem('muonroi-auth-user');
  if (sessionStorage.getItem('muonroi-auth-token')) {
    try {
      const me = await client().auth.me();
      currentUser = me.user;
      setAuthSession(sessionStorage.getItem('muonroi-auth-token'), me.user);
    } catch {
      setAuthSession(null, null);
      currentUser = null;
    }
  } else if (savedUser) {
    sessionStorage.removeItem('muonroi-auth-user');
  }
  renderAuthState();
  // Lần đầu vào Studio: mời đăng nhập ngay (có tài khoản demo thử 1 chạm),
  // nhưng không chặn xem/chạy thử.
  if (!currentUser && !sessionStorage.getItem('muonroi-auth-dismissed')) {
    openAuthModal('login');
    const dismiss = () => sessionStorage.setItem('muonroi-auth-dismissed', '1');
    $('authClose').addEventListener('click', dismiss, {once: true});
    $('authLater').addEventListener('click', dismiss, {once: true});
  }
}
