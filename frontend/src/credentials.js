/* Muonroi Studio — Kết nối & khoá (credentials vault).
   Quản trị shop lưu khoá API (header HTTP) / email SMTP / Slack webhook;
   máy chủ mã hoá khi lưu và chỉ trả tên + loại + 4 ký tự cuối. Form tạo
   khoá đổi theo loại, ô bí mật có nút hiện/ẩn, mỗi khoá có nút Kiểm tra
   (SMTP kết nối thật, Slack gửi tin nhắn thử thật; khoá API header chỉ
   kiểm tra định dạng — giao diện nói rõ là chưa chứng thực) và Xoá. Sau khi
   tạo/xoá, dropdown khoá trong panel bước workflow được tải lại.
   Chuỗi hiển thị tiếng Việt, icon SVG (icons.js), không emoji. */
import { api, authToken, loadUiOptions } from './api.js';
import { getCurrentUser, isAuthReady } from './auth.js';
import { icon } from './icons.js';
import { $, confirmDialog, esc, fmtDateTime, toast } from './util.js';

const TYPE_META = {
  'http-header': {label: 'Khoá API (header HTTP)', icon: 'key',
    usedFor: 'Bước “Gọi API bên ngoài (HTTP)” sẽ tự gắn header này khi gọi API.'},
  'smtp': {label: 'Email SMTP', icon: 'mail',
    usedFor: 'Bước “Gửi thông báo” (kênh Email) và campaign sẽ gửi email thật qua máy chủ này.'},
  'slack-webhook': {label: 'Slack webhook', icon: 'send',
    usedFor: 'Bước “Gửi thông báo” (kênh Slack) sẽ gửi tin nhắn thật vào kênh Slack.'},
  'telegram-bot': {label: 'Telegram bot', icon: 'send',
    usedFor: 'Bước “Gửi thông báo” (kênh Telegram) và mục Kênh thông báo ở Hộp thư đi sẽ gửi thật qua bot này.'},
  'zalo-oa': {label: 'Zalo OA', icon: 'send',
    usedFor: 'Bước “Gửi thông báo” (kênh Zalo) và mục Kênh thông báo ở Hộp thư đi sẽ gửi thật qua OA này.'}
};

let items = [];
let vaultKeyConfigured = true;
let planKey = null; // gói của shop (máy chủ trả kèm danh sách)
let formType = 'http-header';
let testResults = {}; // id -> {ok, message}

function errorText(e, fallback) {
  if (e?.status === 403 && (e?.data?.code === 'plan_gate_pro' || e?.body?.code === 'plan_gate_pro'))
    return e?.data?.error || e?.body?.error || e?.message;
  if (e?.status === 403)
    return 'Tài khoản của bạn chưa có quyền quản lý khoá kết nối (credentials.manage). ' +
      'Hãy nhờ quản trị shop cấp quyền, hoặc đăng nhập bằng tài khoản quản trị (demo).';
  if (e?.status === 401) return 'Phiên đăng nhập đã hết hạn. Hãy đăng nhập lại rồi thử tiếp.';
  return e?.data?.error || e?.message || fallback || 'Máy chủ chưa phản hồi. Hãy thử lại sau ít phút.';
}

function secretField(id, label, placeholder, hint) {
  return `<div class="field"><label for="${id}">${esc(label)}</label>
    <div class="secret-row">
      <input id="${id}" type="password" autocomplete="off" placeholder="${esc(placeholder)}"/>
      <button class="btn small secondary" type="button" data-toggle-secret="${id}"
        aria-label="Hiện hoặc ẩn giá trị">${icon('eye', 15)} Hiện/ẩn</button>
    </div>
    ${hint ? `<div class="hint">${esc(hint)}</div>` : ''}</div>`;
}

function formFieldsHtml() {
  if (formType === 'http-header') return `
    <div class="field"><label for="credHeaderName">Tên header</label>
      <input id="credHeaderName" value="Authorization" autocomplete="off"/>
      <div class="hint">Thường là Authorization (Bearer token) hoặc X-Api-Key, tuỳ API bạn gọi.</div></div>
    ${secretField('credHeaderValue', 'Giá trị khoá', 'vd Bearer abc123… hoặc khoá API của bạn',
      'Gõ cả tiền tố nếu API yêu cầu, ví dụ “Bearer ” + token. Giá trị này không hiện lại sau khi lưu.')}`;
  if (formType === 'smtp') return `
    <div class="field"><label for="credSmtpHost">Máy chủ SMTP</label>
      <input id="credSmtpHost" placeholder="vd smtp.gmail.com" autocomplete="off"/></div>
    <div class="field"><label for="credSmtpPort">Cổng</label>
      <input id="credSmtpPort" type="number" value="587" min="1" max="65535"/>
      <div class="hint">Thường là 587 (STARTTLS). Gmail/Outlook dùng 587 với mật khẩu ứng dụng.</div></div>
    <div class="field"><label for="credSmtpUser">Tài khoản đăng nhập SMTP</label>
      <input id="credSmtpUser" placeholder="vd shop@congty.vn" autocomplete="off"/></div>
    ${secretField('credSmtpPass', 'Mật khẩu SMTP', 'Mật khẩu hoặc mật khẩu ứng dụng',
      'Với Gmail hãy dùng “mật khẩu ứng dụng” 16 ký tự, không dùng mật khẩu đăng nhập chính.')}
    <div class="field"><label for="credSmtpFrom">Email gửi đi (From)</label>
      <input id="credSmtpFrom" type="email" placeholder="vd shop@congty.vn" autocomplete="off"/>
      <div class="hint">Người nhận sẽ thấy email đến từ địa chỉ này.</div></div>
    <div class="field"><label for="credSmtpFromName">Tên người gửi (tuỳ chọn)</label>
      <input id="credSmtpFromName" placeholder="vd Muonroi Store" autocomplete="off"/></div>`;
  if (formType === 'telegram-bot') return `
    ${secretField('credTelegramToken', 'Bot token', 'vd 123456789:AAE…',
      'Lấy từ @BotFather trên Telegram (/newbot). Token không hiện lại sau khi lưu.')}
    <div class="field"><label for="credTelegramChat">Chat ID người nhận</label>
      <input id="credTelegramChat" placeholder="vd 123456789 hoặc -100…" autocomplete="off"/>
      <div class="hint">Người nhận phải nhắn /start cho bot trước. Hướng dẫn từng bước ở mục Kênh thông báo (Hộp thư đi).</div></div>`;
  if (formType === 'zalo-oa') return `
    ${secretField('credZaloToken', 'Access token Zalo OA', 'Dán access token của OA',
      'Lấy tại developers.zalo.me. Lưu ý access token hết hạn sau khoảng 1 giờ, cần refresh token để gia hạn.')}
    <div class="field"><label for="credZaloUser">User ID người nhận</label>
      <input id="credZaloUser" placeholder="User ID trên Zalo OA" autocomplete="off"/>
      <div class="hint">Người nhận phải từng nhắn tin/Quan tâm OA. Hướng dẫn từng bước ở mục Kênh thông báo (Hộp thư đi).</div></div>`;
  return `
    ${secretField('credSlackUrl', 'Địa chỉ Slack webhook',
      'https://hooks.slack.com/services/…',
      'Lấy trong Slack: Apps → Incoming Webhooks → chọn kênh → sao chép Webhook URL. ' +
      'Ai có địa chỉ này đều gửi được vào kênh, nên hãy giữ như mật khẩu.')}`;
}

/* Hướng dẫn lấy khoá từng bước ngay tại form — người dùng không phải
   sang mục khác mới biết lấy Gmail/Zalo/Telegram ở đâu. */
function guideHtml() {
  if (formType === 'smtp') return `<div class="hint guide-steps">
    <strong>Lấy mật khẩu ứng dụng Gmail:</strong>
    1) Bật xác minh 2 bước cho tài khoản Google.
    2) Vào myaccount.google.com/apppasswords, tạo mật khẩu ứng dụng “Muonroi”.
    3) Dán mã 16 ký tự vào ô Mật khẩu SMTP; máy chủ smtp.gmail.com, cổng 587.
    Không dùng mật khẩu đăng nhập chính.</div>`;
  if (formType === 'zalo-oa') return `<div class="hint guide-steps">
    <strong>Lấy khoá Zalo OA:</strong>
    1) Vào developers.zalo.me, tạo ứng dụng và liên kết Official Account của shop.
    2) Lấy Access Token (và Refresh Token + Secret Key nếu có) rồi dán vào đây.
    3) Người nhận phải từng nhắn tin hoặc bấm Quan tâm OA thì mới gửi được.
    Access token hết hạn sau khoảng 1 giờ; có refresh token thì hệ thống tự gia hạn.</div>`;
  if (formType === 'telegram-bot') return `<div class="hint guide-steps">
    <strong>Tạo bot Telegram:</strong>
    1) Nhắn @BotFather, gõ /newbot, đặt tên bot và sao chép Bot token.
    2) Thêm bot vào nhóm nhận thông báo, hoặc người nhận nhắn /start cho bot.
    3) Lấy Chat ID (nhắn @userinfobot, hoặc xem trong nhóm) rồi dán vào ô Chat ID.</div>`;
  return '';
}

function listHtml() {
  if (!items.length)
    return `<p class="muted">Shop chưa có khoá kết nối nào. Tạo khoá đầu tiên bằng form bên dưới —
      sau đó bước Gọi API / Gửi thông báo trong quy trình sẽ chọn được khoá này,
      và campaign gửi email thật khi đã có khoá SMTP.</p>`;
  const rows = items.map(c => {
    const meta = TYPE_META[c.type] || {label: c.typeLabel || c.type, icon: 'key', usedFor: ''};
    const test = testResults[c.id];
    return `<tr>
      <td><strong>${icon(meta.icon, 15)} ${esc(c.name)}</strong>
        <br/><span class="muted">••••${esc(c.last4 || '')}</span></td>
      <td>${esc(meta.label)}<br/><span class="muted">${esc(meta.usedFor)}</span>
        ${c.status === 'suspended' ? '<br/><strong>Tạm ngưng (gói Miễn phí)</strong>' : ''}</td>
      <td>${c.createdAt ? esc(fmtDateTime(c.createdAt)) : '—'}
        <br/><span class="muted">${esc(c.createdByEmail || '')}</span></td>
      <td><div class="admin-actions">
        <button class="btn small secondary" type="button" data-cred-test="${c.id}"
          ${c.status === 'suspended' ? 'disabled title="Khoá đang tạm ngưng vì shop ở gói Miễn phí — nâng Pro để kiểm tra/dùng lại"' : ''}>
          ${icon('send', 14)} Kiểm tra</button>
        <button class="btn small secondary" type="button" data-cred-delete="${c.id}"
          data-cred-name="${esc(c.name)}">${icon('trash', 14)} Xoá</button>
      </div>
      ${test ? `<div class="hint" role="status">${test.ok && test.verified ? icon('checkCircle', 14) : icon('alert', 14)}
        ${test.ok && !test.verified ? '<strong>Chỉ kiểm tra định dạng — chưa chứng thực kết nối thật.</strong> ' : ''}${esc(test.message)}</div>` : ''}</td></tr>`;
  }).join('');
  return `<div class="table-wrap"><table class="admin-table">
    <tr><th>Tên khoá</th><th>Loại &amp; dùng ở đâu</th><th>Ngày tạo</th><th>Thao tác</th></tr>
    ${rows}</table></div>`;
}

function render() {
  const body = $('credentialsBody');
  if (!body) return;
  const isFree = planKey === 'Free';
  body.innerHTML = `
    ${vaultKeyConfigured ? '' : `<div class="temp-password" role="alert">
      <strong>${icon('alert', 16)} Máy chủ chưa đặt khoá mã hoá Vault__Key</strong>
      <p>Khoá kết nối đang được mã hoá bằng khoá phát triển mặc định. Quản trị máy chủ nên đặt
      biến môi trường <code>Vault__Key</code> (base64 của 32 byte ngẫu nhiên) trước khi lưu khoá thật.</p>
    </div>`}
    <h3>Khoá kết nối của shop</h3>
    ${isFree ? `<div class="locked-panel"><strong>Khoá kết nối thuộc gói Pro — shop đang ở gói Miễn phí</strong>
      <p class="muted">Form tạo khoá mới đã khoá theo bảng giá. Nâng cấp giả lập là dùng ngay, chưa thu tiền thật.</p>
      ${items.length ? `<p class="muted"><strong>Khoá cũ vẫn còn nguyên nhưng đang tạm ngưng:</strong>
        không kiểm tra/gửi thử được, vẫn xem và xoá được tại đây. Nâng lại Pro thì khoá tự dùng lại,
        không cần tạo mới.</p>` : ''}
      <button class="btn primary" data-goto-billing type="button">Xem gói &amp; nâng cấp Pro (giả lập)</button></div>` : ''}
    ${listHtml()}
    ${isFree ? '' : `<form id="credCreateForm" class="admin-form" autocomplete="off">
      <h4>${icon('plus', 15)} Tạo khoá kết nối mới</h4>
      <div class="admin-form-grid">
        <div class="field"><label for="credType">Loại khoá</label>
          <select id="credType">${Object.entries(TYPE_META).map(([value, meta]) =>
            `<option value="${value}" ${formType === value ? 'selected' : ''}>${esc(meta.label)}</option>`).join('')}
          </select>
          <div class="hint">${esc(TYPE_META[formType].usedFor)}</div></div>
        <div class="field"><label for="credName">Tên gợi nhớ</label>
          <input id="credName" required maxlength="80"
            placeholder="vd ${formType === 'smtp' ? 'Email shop (Gmail)' : formType === 'slack-webhook' ? 'Slack đội vận hành' : 'Khoá CRM'}"/>
          <div class="hint">Tên này hiện trong danh sách chọn khoá của bước quy trình.</div></div>
        ${formFieldsHtml()}
      </div>
      ${guideHtml()}
      <button class="btn primary" type="submit">${icon('lock', 15)} Lưu khoá (mã hoá)</button>
      <span class="muted">Sau khi lưu chỉ hiện 4 ký tự cuối; muốn đổi giá trị hãy xoá và tạo lại.</span>
    </form>`}`;
  body.querySelector('[data-goto-billing]')?.addEventListener('click', () =>
    document.querySelector('[data-tab="billing"]')?.click());
  wire();
}

function wire() {
  const body = $('credentialsBody');
  body.querySelector('#credType')?.addEventListener('change', e => {
    formType = e.target.value;
    render();
    $('credName')?.focus();
  });
  body.querySelectorAll('[data-toggle-secret]').forEach(btn =>
    btn.addEventListener('click', () => {
      const input = $(btn.dataset.toggleSecret);
      if (input) input.type = input.type === 'password' ? 'text' : 'password';
    }));
  body.querySelector('#credCreateForm')?.addEventListener('submit', createCredential);
  body.querySelectorAll('[data-cred-test]').forEach(btn =>
    btn.addEventListener('click', () => testCredential(Number(btn.dataset.credTest), btn)));
  body.querySelectorAll('[data-cred-delete]').forEach(btn =>
    btn.addEventListener('click', () =>
      deleteCredential(Number(btn.dataset.credDelete), btn.dataset.credName)));
}

function collectValues() {
  const val = id => $(id)?.value.trim() || '';
  if (formType === 'http-header')
    return {headerName: val('credHeaderName') || 'Authorization', headerValue: val('credHeaderValue')};
  if (formType === 'smtp')
    return {host: val('credSmtpHost'), port: val('credSmtpPort') || '587',
      username: val('credSmtpUser'), password: $('credSmtpPass')?.value || '',
      fromAddress: val('credSmtpFrom'), fromName: val('credSmtpFromName')};
  if (formType === 'telegram-bot')
    return {botToken: val('credTelegramToken'), targetId: val('credTelegramChat')};
  if (formType === 'zalo-oa')
    return {accessToken: val('credZaloToken'), targetId: val('credZaloUser')};
  return {webhookUrl: val('credSlackUrl')};
}

async function refreshOptions() {
  // Dropdown khoá trong panel bước workflow đọc từ /api/ui/options.
  await loadUiOptions(undefined, {force: true});
}

async function createCredential(e) {
  e.preventDefault();
  const name = $('credName')?.value.trim();
  if (!name) { toast('Hãy đặt tên gợi nhớ cho khoá kết nối.'); return; }
  try {
    const created = await api('/api/studio/credentials', {method: 'POST',
      body: JSON.stringify({name, type: formType, values: collectValues()})});
    toast(`Đã lưu khoá “${created.name}” (••••${created.last4}). ` +
      'Bấm Kiểm tra (SMTP/Slack sẽ thử kết nối thật; khoá API header chỉ kiểm tra định dạng), ' +
      'rồi chọn khoá này trong bước quy trình.');
    await loadCredentials();
    await refreshOptions();
  } catch (err) {
    toast(errorText(err, 'Chưa lưu được khoá kết nối.'), 7000);
  }
}

async function testCredential(id, btn) {
  if (btn) btn.disabled = true;
  testResults[id] = {ok: false, verified: false, message: 'Đang kiểm tra…'};
  render();
  try {
    const result = await api(`/api/studio/credentials/${id}/test`, {method: 'POST', body: '{}'});
    // verified = a live system accepted the credential (SMTP connected /
    // Slack received the test message). http-header tests are format-only:
    // ok but NOT verified, and the UI says so instead of "hợp lệ".
    testResults[id] = {ok: !!result.ok, verified: !!result.verified,
      checkKind: result.checkKind || null, message: result.message || ''};
    toast(result.message || (result.verified
      ? 'Kết nối thật thành công.'
      : result.ok ? 'Chỉ mới kiểm tra định dạng — chưa chứng thực kết nối thật.'
      : 'Kiểm tra thất bại.'), 8000);
  } catch (err) {
    testResults[id] = {ok: false, verified: false,
      message: errorText(err, 'Chưa kiểm tra được kết nối.')};
    toast(testResults[id].message, 7000);
  }
  render();
}

async function deleteCredential(id, name) {
  const ok = await confirmDialog({
    title: `Xoá khoá kết nối “${name}”?`,
    message: 'Bước quy trình đang chọn khoá này sẽ báo lỗi khi chạy, và thông báo/campaign ' +
      'sẽ quay về ghi hộp thư đi. Hành động này không hoàn tác được.',
    confirmLabel: 'Xoá khoá', danger: true});
  if (!ok) return;
  try {
    await api(`/api/studio/credentials/${id}`, {method: 'DELETE'});
    delete testResults[id];
    toast(`Đã xoá khoá “${name}”.`);
    await loadCredentials();
    await refreshOptions();
  } catch (err) {
    toast(errorText(err, 'Chưa xoá được khoá kết nối.'), 7000);
  }
}

export async function loadCredentials() {
  const body = $('credentialsBody');
  if (!body) return;
  // Đồng bộ session như trang Gói: phiên do shell tạo có thể chỉ có
  // cookie HttpOnly + user (island không giữ token) — vẫn là đã đăng nhập.
  if (!getCurrentUser() && !authToken() && !isAuthReady()) {
    body.innerHTML = '<p class="muted" aria-busy="true">Đang tải khoá kết nối của shop…</p>';
    return;
  }
  if (!getCurrentUser() && !authToken()) {
    body.innerHTML = `<div class="locked-panel">
      <strong>Đăng nhập để quản lý khoá kết nối</strong>
      <p class="muted">Khoá API/SMTP/Slack thuộc về shop của bạn và chỉ quản trị shop xem được
        (chỉ tên + 4 ký tự cuối). Bấm Dùng thử ngay để có shop riêng, hoặc vào tài khoản demo chung.</p>
      <button class="btn primary" data-cred-guest type="button">Dùng thử ngay</button>
      <button class="btn secondary" data-cred-login-demo type="button">Vào tài khoản demo</button>
    </div>`;
    body.querySelector('[data-cred-guest]')?.addEventListener('click', () =>
      document.querySelector('#authArea [data-guest-login]')?.click());
    body.querySelector('[data-cred-login-demo]')?.addEventListener('click', () => {
      document.querySelector('#loginBtn')?.click();
      setTimeout(() => $('authDemo')?.click(), 50);
    });
    return;
  }
  body.innerHTML = '<p class="muted">Đang tải khoá kết nối của shop…</p>';
  try {
    const result = await api('/api/studio/credentials');
    items = result.items || [];
    planKey = result.plan || null;
    vaultKeyConfigured = result.vaultKeyConfigured !== false;
    render();
  } catch (e) {
    body.innerHTML = `<div class="locked-panel"><strong>Chưa tải được khoá kết nối.</strong>
      <p class="muted">${esc(errorText(e))}</p></div>`;
  }
}

export function initCredentials() {
  $('credentialsRefresh')?.addEventListener('click', loadCredentials);
  window.addEventListener('muonroi-auth', () => {
    if (document.querySelector('#tab-credentials.active')) loadCredentials();
  });
}
