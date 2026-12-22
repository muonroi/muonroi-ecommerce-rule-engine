/* Muonroi Studio — Kết nối & khoá (credentials vault).
   Nơi DUY NHẤT lưu khoá Gmail (SMTP) / Slack / Telegram / Zalo OA / API:
   quản trị shop lưu khoá tại đây; Hộp thư đi/Nâng cao chỉ hiển thị trạng
   thái kênh + link về đây, không có form lưu trùng. Gửi thử từng kênh
   cũng ở đây.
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
  'smtp': {label: 'Gmail (SMTP)', icon: 'mail',
    usedFor: 'Bước “Gửi thông báo” (kênh Gmail (SMTP)) và campaign sẽ gửi email thật qua máy chủ này.'},
  'slack-webhook': {label: 'Slack webhook', icon: 'send',
    usedFor: 'Bước “Gửi thông báo” (kênh Slack) sẽ gửi tin nhắn thật vào kênh Slack.'},
  'telegram-bot': {label: 'Telegram bot', icon: 'send',
    usedFor: 'Bước “Gửi thông báo” (kênh Telegram) sẽ gửi thật qua bot này.'},
  'zalo-oa': {label: 'Zalo OA', icon: 'send',
    usedFor: 'Bước “Gửi thông báo” (kênh Zalo OA) sẽ gửi thật qua OA này; có refresh token thì access token tự gia hạn.'}
};

let items = [];
let channelStatus = []; // /api/notify-channels: trạng thái 4 kênh + hướng dẫn
let channelResults = {}; // channel -> {message} kết quả gửi thử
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
      <div class="hint">Người nhận phải nhắn /start cho bot trước. Hướng dẫn từng bước ngay dưới form và ở thẻ trạng thái kênh phía trên.</div></div>`;
  if (formType === 'zalo-oa') return `
    ${secretField('credZaloToken', 'Access token Zalo OA', 'Dán access token của OA',
      'Lấy tại developers.zalo.me. Access token chỉ sống khoảng 1 ngày; dán thêm bộ refresh bên dưới để hệ thống tự gia hạn. Có đủ bộ refresh thì ô này để trống cũng được.')}
    ${secretField('credZaloRefresh', 'Refresh token (để tự gia hạn)', 'Dán refresh token của OA',
      'Refresh token dùng một lần rồi xoay vòng: hệ thống tự lưu refresh token mới sau mỗi lần gia hạn. Khoảng 3 tháng không gửi thì refresh token hết hạn, phải cấp quyền lại cho OA.')}
    <div class="field"><label for="credZaloAppId">App ID của ứng dụng Zalo</label>
      <input id="credZaloAppId" placeholder="vd 1234567890123456789" autocomplete="off"/>
      <div class="hint">API gia hạn của Zalo cần đủ Refresh token + App ID + Secret Key cùng lúc.</div></div>
    ${secretField('credZaloAppSecret', 'Secret Key của ứng dụng Zalo', 'Secret Key trong trang ứng dụng ở developers.zalo.me', '')}
    <div class="field"><label for="credZaloUser">User ID người nhận</label>
      <input id="credZaloUser" placeholder="User ID trên Zalo OA" autocomplete="off"/>
      <div class="hint">Người nhận phải từng nhắn tin/Quan tâm OA. Hướng dẫn từng bước ngay dưới form và ở thẻ trạng thái kênh phía trên.</div></div>`;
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
    2) Lấy Access Token, Refresh Token, App ID và Secret Key rồi dán đủ vào các ô trên.
    3) Người nhận phải từng nhắn tin hoặc bấm Quan tâm OA; lấy User ID của người nhận dán vào ô cuối.
    Access token chỉ sống khoảng 1 ngày; có đủ bộ refresh thì hệ thống tự gia hạn và tự lưu
    refresh token mới. Khoảng 3 tháng không gửi thì phải cấp quyền lại cho OA.</div>`;
  if (formType === 'telegram-bot') return `<div class="hint guide-steps">
    <strong>Tạo bot Telegram:</strong>
    1) Nhắn @BotFather, gõ /newbot, đặt tên bot và sao chép Bot token.
    2) Thêm bot vào nhóm nhận thông báo, hoặc người nhận nhắn /start cho bot.
    3) Lấy Chat ID (nhắn @userinfobot, hoặc xem trong nhóm) rồi dán vào ô Chat ID.</div>`;
  return '';
}

/* Trạng thái + gửi thử 4 kênh thông báo — cùng một nơi với form lưu khoá
   (trước đây nằm ở Hộp thư đi, gây hai form trùng). Chưa có khoá thì gửi
   thử vẫn bấm được: máy chủ ghi hộp thư đi và nói rõ chưa gửi thật. */
const CHANNEL_META = [
  {id: 'email', label: 'Gmail (SMTP)'},
  {id: 'slack', label: 'Slack'},
  {id: 'telegram', label: 'Telegram'},
  {id: 'zalo', label: 'Zalo OA'}
];
function guideWithLinks(text) {
  return esc(text || '').replace(/https:\/\/[^\s<]+/g, url => {
    const clean = url.replace(/[.,)]+$/, '');
    return `<a href="${clean}" target="_blank" rel="noopener noreferrer">${clean}</a>${url.slice(clean.length)}`;
  });
}
function channelStatusHtml(isFree) {
  if (!channelStatus.length) return '';
  const cards = CHANNEL_META.map(ch => {
    const s = channelStatus.find(c => c.channel === ch.id) || {};
    const zaloExtra = ch.id === 'zalo' && s.configured
      ? (s.hasRefreshToken
          ? ` · đã có refresh token (${esc(s.refreshHint || '')}) nên access token tự gia hạn khi hết hạn` +
            (s.accessTokenExpiresAt
              ? ` · access token hiện tại hết hạn ${esc(fmtDateTime(s.accessTokenExpiresAt))}` : '')
          : ' · chưa có refresh token — access token hết hạn (khoảng 1 ngày) sẽ phải dán lại, ' +
            'hãy tạo lại khoá Zalo OA kèm đủ Refresh token + App ID + Secret Key')
      : '';
    const result = channelResults[ch.id];
    return `<div class="card" style="margin:10px 0">
      <h4 style="margin-top:0">${esc(ch.label)} — ${s.configured && (isFree || s.suspended)
        ? `khoá đang tạm ngưng do gói Miễn phí (khoá ${esc(s.secretHint || '')}) — thông báo chỉ ghi hộp thư đi, chưa gửi thật; nâng Pro là khoá tự dùng lại`
        : s.configured
        ? `đã kết nối (khoá ${esc(s.secretHint || '')}${s.targetId ? `, ${esc(s.targetId)}` : ''})${zaloExtra}`
        : 'chưa kết nối — thông báo qua kênh này chỉ ghi vào hộp thư đi, chưa gửi thật'}</h4>
      ${isFree ? `<p class="muted"><strong>Kết nối ${esc(ch.label)} thuộc gói Pro</strong> —
          shop đang ở gói Miễn phí nên hướng dẫn lấy khoá và ô dán khoá chỉ hiện sau khi nâng Pro.
          ${s.configured
            ? 'Khoá cũ vẫn còn nguyên nhưng đang tạm ngưng; nâng Pro là khoá tự dùng lại, không cần dán lại.'
            : 'Ở gói Miễn phí, thông báo qua kênh này chỉ ghi vào hộp thư đi, chưa gửi thật.'}</p>
        <div class="toolbar-group" style="flex-wrap:wrap;gap:8px;margin-top:8px">
          <button class="btn primary" type="button" data-goto-billing>Xem gói &amp; nâng cấp Pro (giả lập)</button>
          <button class="btn secondary" type="button" disabled
            title="Gửi thử qua ${esc(ch.label)} thuộc gói Pro — nâng Pro để kết nối và gửi thử">
            ${icon('send', 14)} Gửi thử qua ${esc(ch.label)} (gói Pro)</button>
        </div>`
      : `<details ${s.configured ? '' : 'open'}><summary>Hướng dẫn lấy khoá ${esc(ch.label)} từng bước</summary>
        <p class="muted">${guideWithLinks(s.guide)}</p></details>
      <div class="toolbar-group" style="flex-wrap:wrap;gap:8px;margin-top:8px">
        ${ch.id === 'email' ? `<label class="inline">Gửi thử tới
          <input id="credTestTo-email" type="email" autocomplete="off"
            placeholder="Để trống = gửi về chính Gmail của shop" style="min-width:260px"/></label>` : ''}
        <label class="inline">Nội dung gửi thử
          <input id="credTestMsg-${ch.id}" type="text" style="min-width:300px"
            value="Xin chào! Đây là tin nhắn thử từ Muonroi Studio."
            aria-label="Nội dung gửi thử ${esc(ch.label)}"/></label>
        <button class="btn secondary" type="button" data-channel-send="${ch.id}">
          ${icon('send', 14)} Gửi thử qua ${esc(ch.label)}</button>
      </div>`}
      ${result ? `<p role="status"><strong>${esc(result.message)}</strong>${
        result.detail ? `<br/><span class="muted">Chi tiết kỹ thuật: ${esc(result.detail)}</span>` : ''}</p>` : ''}
    </div>`;
  }).join('');
  return `<h3>Kênh thông báo của shop</h3>
    <p class="muted">Bước “Gửi thông báo” trong quy trình chọn kênh Gmail (SMTP), Slack, Telegram
      hoặc Zalo OA sẽ <b>gửi thật</b> khi kênh đã kết nối; chưa có khoá thì chỉ ghi vào hộp thư đi
      và hệ thống nói rõ, không giả vờ đã gửi. ${isFree
        ? 'Shop đang ở gói Miễn phí: kết nối kênh là tính năng Pro nên trang này không có ô dán khoá ' +
          'và không hiện hướng dẫn lấy khoá — nâng Pro (giả lập, chưa thu tiền thật) rồi quay lại đây để kết nối.'
        : 'Lưu khoá bằng form bên dưới — đây là nơi duy nhất lưu khoá;'} Hộp thư đi chỉ hiển thị trạng thái và lịch sử gửi.</p>${cards}`;
}

function listHtml(isFree) {
  if (!items.length)
    return `<p class="muted">Shop chưa có khoá kết nối nào. ${isFree
      ? 'Khoá kết nối thuộc gói Pro — bấm “Xem gói &amp; nâng cấp Pro” ở trên, nâng xong quay lại đây sẽ thấy form tạo khoá.'
      : 'Tạo khoá đầu tiên bằng form bên dưới — sau đó bước Gọi API / Gửi thông báo trong quy trình ' +
        'sẽ chọn được khoá này, và campaign gửi email thật khi đã có khoá SMTP.'}</p>`;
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
    ${channelStatusHtml(isFree)}
    <h3>Khoá kết nối của shop</h3>
    ${isFree ? `<div class="locked-panel"><strong>Khoá kết nối thuộc gói Pro — shop đang ở gói Miễn phí</strong>
      <p class="muted">Form tạo khoá mới đã khoá theo bảng giá. Nâng cấp giả lập là dùng ngay, chưa thu tiền thật.</p>
      ${items.length ? `<p class="muted"><strong>Khoá cũ vẫn còn nguyên nhưng đang tạm ngưng:</strong>
        không kiểm tra/gửi thử được, vẫn xem và xoá được tại đây. Nâng lại Pro thì khoá tự dùng lại,
        không cần tạo mới.</p>` : ''}
      <button class="btn primary" data-goto-billing type="button">Xem gói &amp; nâng cấp Pro (giả lập)</button></div>` : ''}
    ${listHtml(isFree)}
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
  body.querySelectorAll('[data-goto-billing]').forEach(btn =>
    btn.addEventListener('click', () =>
      document.querySelector('[data-tab="billing"]')?.click()));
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
  body.querySelectorAll('[data-channel-send]').forEach(btn =>
    btn.addEventListener('click', () => sendChannelTest(btn.dataset.channelSend, btn)));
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
    return {accessToken: val('credZaloToken'), refreshToken: val('credZaloRefresh'),
      appId: val('credZaloAppId'), appSecret: val('credZaloAppSecret'),
      targetId: val('credZaloUser')};
  return {webhookUrl: val('credSlackUrl')};
}

async function refreshOptions() {
  // Dropdown khoá trong panel bước workflow đọc từ /api/ui/options.
  await loadUiOptions(undefined, {force: true});
}

async function loadChannelStatus() {
  try {
    const result = await api('/api/notify-channels');
    channelStatus = result.channels || [];
  } catch { channelStatus = []; }
}

async function sendChannelTest(channel, btn) {
  // Đọc input trước khi render lại (render dựng lại ô nhập mặc định).
  const message = $(`credTestMsg-${channel}`)?.value || '';
  const targetId = channel === 'email' ? ($('credTestTo-email')?.value || null) : null;
  if (btn) btn.disabled = true;
  channelResults[channel] = {message: 'Đang gửi…'};
  render();
  try {
    const result = await api(`/api/notify-channels/${channel}/send`, {method: 'POST',
      body: JSON.stringify({message, targetId})});
    channelResults[channel] = {message: result.message || '', detail: result.detail || null};
    toast(result.message || 'Đã gửi thử.', 8000);
  } catch (err) {
    channelResults[channel] = {message: errorText(err, 'Chưa gửi thử được.')};
    toast(channelResults[channel].message, 8000);
  }
  render();
}

async function createCredential(e) {
  e.preventDefault();
  const name = $('credName')?.value.trim();
  if (!name) { toast('Hãy đặt tên gợi nhớ cho khoá kết nối.'); return; }
  try {
    const created = await api('/api/studio/credentials', {method: 'POST',
      body: JSON.stringify({name, type: formType, values: collectValues()})});
    toast(`Đã lưu khoá “${created.name}” (••••${created.last4}). ` +
      'Bấm Kiểm tra/Gửi thử (Gmail (SMTP)/Slack/Telegram/Zalo OA sẽ thử gửi thật; khoá API header chỉ kiểm tra định dạng), ' +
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
      <p class="muted">Khoá Gmail (SMTP)/Slack/Telegram/Zalo OA/API thuộc về shop của bạn và chỉ quản trị shop xem được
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
  /* Xoá kết quả kiểm tra/gửi thử cũ (P4-B): sau khi kết nối Slack xong,
     dòng "Chưa cấu hình khoá Slack…" của lần gửi thử trước không được
     còn sót cạnh trạng thái "đã kết nối" mới. */
  channelResults = {};
  testResults = {};
  try {
    const result = await api('/api/studio/credentials');
    await loadChannelStatus();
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
