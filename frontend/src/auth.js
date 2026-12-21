/* Muonroi Studio — đăng nhập người dùng (tiếng Việt cho end user).
   Phiên đăng nhập: token lưu sessionStorage (mất khi đóng tab) + cookie
   HttpOnly do máy chủ đặt. Chưa đăng nhập vẫn xem/chạy thử được; lưu,
   xuất bản, chạy thật và kích hoạt giao diện cần đăng nhập (hoặc ApiKey). */
import { client, loadUiActivation, setAuthSession } from './api.js';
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

function renderAuthState() {
  window.dispatchEvent(new CustomEvent('muonroi-auth', {detail: {user: currentUser}}));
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
      `<span class="badge">Chưa đăng nhập</span>` +
      `<button id="loginBtn" class="btn small" type="button">Đăng nhập</button>`;
    $('loginBtn').addEventListener('click', () => openAuthModal('login'));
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
  await loadUiActivation();
}

async function logout() {
  try { await client().auth.logout(); } catch { /* vẫn xoá phiên phía trình duyệt */ }
  setAuthSession(null, null);
  currentUser = null;
  window.__muonroiActivation = undefined;
  renderAuthState();
  toast('Đã đăng xuất. Bạn vẫn xem và chạy thử được; hãy đăng nhập lại khi cần lưu/xuất bản.');
  await loadUiActivation();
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
