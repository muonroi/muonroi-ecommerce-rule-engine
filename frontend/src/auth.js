/* Muonroi Studio — đăng nhập người dùng (tiếng Việt cho end user).
   Phiên đăng nhập: token lưu sessionStorage (mất khi đóng tab) + cookie
   HttpOnly do máy chủ đặt. Chưa đăng nhập vẫn xem/chạy thử được; lưu,
   xuất bản, chạy thật và kích hoạt giao diện cần đăng nhập (hoặc ApiKey). */
import { api, client, loadUiActivation, setAuthSession } from './api.js';
import { $, confirmDialog, toast } from './util.js';
import { isEmbed, notifyAuthExpired } from './embed.js';

const DEMO_EMAIL = 'demo@muonroi.com';
const DEMO_PASSWORD = 'Demo@12345';

const esc = (v) => String(v ?? '').replace(/[&<>"']/g,
  (c) => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));

let mode = 'login'; // login | register
let currentUser = null;
// Đã biết chắc đăng nhập hay chưa? Trước khi initAuth khôi phục xong
// (hoặc shell gửi phiên vào island), currentUser=null chỉ nghĩa là
// "chưa biết" — các trang phải hiện đang tải, không kết luận
// "Đăng nhập để xem…" gây flash khi người dùng đã đăng nhập.
let authReady = false;

export function getCurrentUser() { return currentUser; }
export function isAuthReady() { return authReady; }

/** Cập nhật user hiện tại (vd sau khi đổi gói) và phát sự kiện đồng bộ
 *  cho mọi màn hình đang hiện gói/quyền — không chờ tải lại trang. */
export function setCurrentUser(user) {
  currentUser = user || null;
  if (currentUser) sessionStorage.setItem('muonroi-auth-user', JSON.stringify(currentUser));
  renderAuthState();
}

function renderSessionBanner() {
  const banner = $('sessionBanner');
  if (!banner) return;
  if (currentUser?.impersonatedBy) {
    banner.hidden = false;
    banner.className = 'session-banner impersonation';
    banner.innerHTML =
      `<span><strong>Đang đăng nhập thay mặt</strong> ${esc(currentUser.displayName || currentUser.email)}` +
      ` — quản trị toàn hệ thống ${esc(currentUser.impersonatedBy.email || '')} ` +
      `đang xem/thao tác như quản trị shop này. Mọi thao tác đều được ghi nhật ký kiểm toán.</span>` +
      `<button id="stopImpersonateBtn" class="btn small primary" type="button">Thoát đăng nhập thay mặt</button>`;
    $('stopImpersonateBtn').addEventListener('click', stopImpersonation);
    return;
  }
  // Trong shell Angular, banner dùng thử do shell hiện đúng một lần;
  // island không hiện bản thứ hai (phút còn lại lệch nhau gây rối).
  if (!isEmbed && (currentUser?.isGuest || currentUser?.isDemoSession)) {
    const expires = currentUser.demoExpiresAt
      ? new Date(currentUser.demoExpiresAt) : null;
    const mins = expires
      ? Math.max(0, Math.round((expires - Date.now()) / 60000)) : null;
    banner.hidden = false;
    banner.className = 'session-banner demo';
    banner.innerHTML =
      `<span><strong>Phiên dùng thử — shop riêng của bạn</strong>. ` +
      `Dữ liệu tự xoá sau ${mins != null ? `khoảng ${mins} phút không hoạt động` : '2 giờ không hoạt động'}; ` +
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
    toast('Đã thoát đăng nhập thay mặt, quay lại tài khoản quản trị toàn hệ thống.');
    location.reload();
  } catch (e) { toast(e.message || 'Chưa thoát được phiên thay mặt.', 7000); }
}

export async function startGuestSession() {
  sessionStorage.removeItem('muonroi-logged-out');
  const session = await api('/api/auth/guest', {method: 'POST', body: '{}'});
  setAuthSession(session.token, session.user);
  currentUser = session.user;
  renderAuthState();
  toast('Đã tạo shop dùng thử riêng cho bạn — dữ liệu tự xoá sau 2 giờ không hoạt động.', 8000);
  location.reload();
}

function renderAuthState() {
  // Mọi đường gọi tới đây đều đã xác định xong phiên (khôi phục, shell
  // gửi phiên, đăng nhập/đăng xuất) — từ giờ null mới nghĩa là chưa
  // đăng nhập thật.
  authReady = true;
  window.dispatchEvent(new CustomEvent('muonroi-auth', {detail: {user: currentUser}}));
  renderSessionBanner();
  const area = $('authArea');
  if (!area) return;
  if (currentUser) {
    area.innerHTML =
      `<span class="badge" title="Shop của bạn">` +
      `Xin chào, ${esc(currentUser.displayName || currentUser.email)}` +
      ` · ${currentUser.isHostAdmin ? 'Quản trị toàn hệ thống'
        : currentUser.role === 'Admin' ? 'Quản trị shop' : 'Người dùng'}</span>` +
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

export function closeAuthModal() { $('authModal').hidden = true; }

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
  sessionStorage.removeItem('muonroi-logged-out');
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
  // Hộp xác nhận trong trang, không native confirm (trình duyệt có thể tự đóng).
  if (currentUser?.isGuest || currentUser?.isDemoSession) {
    const ok = await confirmDialog({
      title: 'Đăng xuất khỏi phiên dùng thử?',
      message: 'Bạn đang ở phiên dùng thử. Đăng xuất sẽ xoá shop tạm và toàn bộ ' +
        'dữ liệu bạn đã tạo trong phiên này, không khôi phục được. ' +
        'Muốn giữ lại dữ liệu, hãy ở lại và đăng ký tài khoản thật trước.',
      confirmLabel: 'Đăng xuất và xoá dữ liệu dùng thử',
      cancelLabel: 'Ở lại', danger: true});
    if (!ok) return;
  }
  // Đánh dấu đã đăng xuất TRƯỚC khi tải lại trang: nếu cookie còn sót
  // (mạng lỗi, shell giữ token), initAuth không được hồi sinh shop cũ
  // qua /api/auth/me. Dấu này bị xoá khi đăng nhập/dùng thử thật.
  sessionStorage.setItem('muonroi-logged-out', '1');
  try {
    // Gọi thẳng kèm cookie + Bearer hiện tại để máy chủ xoá phiên khách/
    // thu hồi token và trả Set-Cookie hết hạn đúng thuộc tính.
    const token = sessionStorage.getItem('muonroi-auth-token');
    await fetch('/api/auth/logout', {method: 'POST', credentials: 'same-origin',
      headers: token ? {Authorization: 'Bearer ' + token} : {}});
  } catch { /* vẫn xoá phiên phía trình duyệt; dấu đăng xuất chặn hồi sinh */ }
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
  $('authModal').addEventListener('click', e => {
    if (e.target === $('authModal')) closeAuthModal();
  });
  document.addEventListener('keydown', e => {
    if (e.key === 'Escape' && !$('authModal').hidden) closeAuthModal();
  });
  $('authSwitch').addEventListener('click', () => {
    mode = mode === 'login' ? 'register' : 'login';
    renderMode();
  });
  $('authDemo').addEventListener('click', async e => {
    mode = 'login';
    $('authError').textContent = '';
    e.target.disabled = true;
    try { await submitAuth(DEMO_EMAIL, DEMO_PASSWORD); }
    catch (err) {
      $('authError').textContent = err.message || 'Chưa vào được tài khoản demo, hãy thử lại.';
      e.target.disabled = false;
    }
  });
  $('authGuest')?.addEventListener('click', async e => {
    $('authError').textContent = '';
    e.target.disabled = true;
    try { await startGuestSession(); }
    catch (err) {
      $('authError').textContent = err.message || 'Chưa tạo được phiên dùng thử.';
      e.target.disabled = false;
    }
  });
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

  // Đồng bộ phiên shell -> island: shell gửi token/user cùng origin khi
  // island sẵn sàng và sau mỗi lần shell đăng nhập/làm mới phiên. Token
  // khác token island đang giữ thì áp dụng ngay, không cần bấm lại.
  if (isEmbed) {
    window.addEventListener('message', async (event) => {
      if (event.origin !== location.origin) return;
      const data = event.data;
      if (!data || data.type !== 'muonroi:session') return;
      const incoming = data.token || null;
      if (incoming) sessionStorage.removeItem('muonroi-logged-out');
      if (incoming === sessionStorage.getItem('muonroi-auth-token')
        && (currentUser?.tenantId || null) === (data.user?.tenantId || null)) return;
      if (!incoming && !data.user) {
        setAuthSession(null, null);
        currentUser = null;
        renderAuthState();
        return;
      }
      setAuthSession(incoming, data.user);
      try {
        const me = await client().auth.me();
        currentUser = me.user;
        if (incoming) setAuthSession(incoming, me.user);
        else sessionStorage.setItem('muonroi-auth-user', JSON.stringify(me.user || {}));
      } catch {
        currentUser = data.user || null;
      }
      renderAuthState();
    });
  }

  // Khôi phục phiên qua /api/auth/me. Luôn thử kể cả khi island không
  // thấy token trong sessionStorage của nó: cookie HttpOnly dùng chung
  // với shell nên phiên shell vừa tạo vẫn nhận diện được ngay lần đầu.
  const hadToken = !!sessionStorage.getItem('muonroi-auth-token');
  if (!hadToken && sessionStorage.getItem('muonroi-logged-out')) {
    // Vừa đăng xuất trong tab này: không khôi phục phiên qua cookie còn
    // sót. Gọi lại logout để máy chủ xoá nốt cookie/phiên khách nếu lần
    // trước chưa tới được máy chủ, rồi hiện trạng thái chưa đăng nhập.
    try {
      await fetch('/api/auth/logout', {method: 'POST', credentials: 'same-origin'});
    } catch { /* giữ dấu đăng xuất, lần tải sau thử lại */ }
    setAuthSession(null, null);
    currentUser = null;
    renderAuthState();
    return;
  }
  try {
    const me = await client().auth.me();
    currentUser = me.user;
    const token = sessionStorage.getItem('muonroi-auth-token');
    if (token) setAuthSession(token, me.user);
    else sessionStorage.setItem('muonroi-auth-user', JSON.stringify(me.user || {}));
  } catch {
    if (hadToken) {
      setAuthSession(null, null);
      // Token còn mà /api/auth/me từ chối = phiên hết hạn thật: island
      // báo shell đưa về đăng nhập (giữ returnUrl), không tự đăng xuất.
      if (isEmbed) notifyAuthExpired();
    } else {
      sessionStorage.removeItem('muonroi-auth-user');
    }
    currentUser = null;
  }
  renderAuthState();
  // Không tự mở hộp đăng nhập: người dùng xem giới thiệu và chạy thử
  // trước; hộp chỉ mở khi bấm Đăng nhập/Dùng thử ngay.
}
