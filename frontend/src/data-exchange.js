/* Muonroi Studio — Excel/CSV import-export (products/customers/orders) +
   read-only notification-channel status. Panels are injected into the
   Data tab and Outbox tab so studio.html stays untouched. Channel keys
   are saved ONLY at Kết nối & khoá (credentials.js); this module never
   renders a key form. */
import { S } from './state.js';
import { apiHeaders } from './api.js';
import { isAuthReady } from './auth.js';
import { $, esc, toast } from './util.js';

const ENTITY_LABEL = {products: 'Sản phẩm', customers: 'Khách hàng', orders: 'Đơn hàng', promotions: 'Khuyến mãi'};
const IMPORTABLE = ['products', 'customers', 'orders'];
let built = false;

async function fetchJson(path, options = {}) {
  const res = await fetch(path, {...options, headers: {...apiHeaders(), ...(options.headers || {})}});
  const body = await res.json().catch(() => null);
  if (!res.ok) throw Object.assign(new Error(body?.error || `Máy chủ trả lỗi ${res.status}`), {status: res.status, data: body});
  return body;
}

async function download(path, fallbackName) {
  const res = await fetch(path, {headers: apiHeaders()});
  if (!res.ok) {
    const body = await res.json().catch(() => null);
    throw new Error(body?.error || 'Không tải được file. Bạn đã đăng nhập chưa?');
  }
  const name = /filename="?([^";]+)"?/.exec(res.headers.get('content-disposition') || '')?.[1] || fallbackName;
  const url = URL.createObjectURL(await res.blob());
  const a = document.createElement('a');
  a.href = url; a.download = name; a.click();
  setTimeout(() => URL.revokeObjectURL(url), 4000);
}

/* ───────────────────── Import / export panel (Data tab) ───────────────────── */

function buildExchangePanel() {
  const host = $('tab-data')?.querySelector('.card');
  if (!host || $('dataExchangePanel')) return;
  const panel = document.createElement('div');
  panel.id = 'dataExchangePanel';
  panel.innerHTML = `
    <hr/>
    <h3>Nhập / xuất dữ liệu bằng Excel &amp; CSV</h3>
    <p class="muted">Nhập <b>Sản phẩm</b>, <b>Khách hàng</b> hoặc <b>Đơn hàng</b> từ file .xlsx/.csv (tối đa 2 MB, 1.000 dòng/lần).
      Dòng đúng sẽ vào ngay, dòng sai được báo rõ từng dòng để sửa. Trùng SKU (sản phẩm), trùng email (khách)
      hoặc trùng mã đơn (đơn hàng) sẽ <b>cập nhật</b> bản ghi cũ thay vì tạo trùng; đơn không có mã đơn luôn tạo mới.
      Trạng thái đơn ghi được bằng tiếng Việt (mới / đã thanh toán / chờ duyệt / đã giao / đã huỷ).
      Xuất CSV áp dụng cho mọi loại dữ liệu đang chọn.</p>
    <div class="toolbar-group" style="flex-wrap:wrap;gap:8px">
      <button class="btn secondary" id="dxTemplateXlsx">Tải file mẫu Excel</button>
      <button class="btn secondary" id="dxTemplateCsv">Tải file mẫu CSV</button>
      <label class="btn secondary" for="dxFile" style="cursor:pointer">Chọn file để nhập…</label>
      <input id="dxFile" type="file" accept=".csv,.xlsx,.txt" hidden/>
      <span id="dxFileName" class="muted">Chưa chọn file</span>
      <button class="btn primary" id="dxImport" disabled>Nhập dữ liệu</button>
      <button class="btn secondary" id="dxExport">Xuất CSV dữ liệu đang chọn</button>
    </div>
    <p class="muted" id="dxEntityHint"></p>
    <div id="dxResult" aria-live="polite"></div>`;
  host.appendChild(panel);

  const fileInput = $('dxFile');
  fileInput.addEventListener('change', () => {
    const f = fileInput.files?.[0];
    $('dxFileName').textContent = f ? `${f.name} (${Math.max(1, Math.round(f.size / 1024))} KB)` : 'Chưa chọn file';
    $('dxImport').disabled = !f;
  });
  const template = format => download(
    `/api/data/${S.currentEntity}/template?format=${format}`, `mau-nhap.${format}`)
    .catch(e => toast(e.message, 7000));
  $('dxTemplateXlsx').addEventListener('click', () => template('xlsx'));
  $('dxTemplateCsv').addEventListener('click', () => template('csv'));
  $('dxExport').addEventListener('click', () =>
    download(`/api/data/${S.currentEntity}/export`, `${S.currentEntity}.csv`)
      .then(() => toast(`Đã xuất CSV ${ENTITY_LABEL[S.currentEntity] || S.currentEntity}.`))
      .catch(e => toast(e.message, 7000)));
  $('dxImport').addEventListener('click', async () => {
    const f = fileInput.files?.[0];
    if (!f) return;
    if (!IMPORTABLE.includes(S.currentEntity)) {
      toast('Chỉ nhập được Sản phẩm, Khách hàng hoặc Đơn hàng — hãy chọn đúng tab loại dữ liệu ở trên.', 7000);
      return;
    }
    if (f.size > 2 * 1024 * 1024) {
      toast(`File quá lớn (${Math.round(f.size / 1024)} KB). Giới hạn 2 MB — hãy chia nhỏ file rồi nhập từng phần.`, 8000);
      return;
    }
    const form = new FormData();
    form.append('file', f);
    $('dxImport').disabled = true;
    $('dxResult').innerHTML = '<p class="muted">Đang nhập dữ liệu…</p>';
    try {
      const headers = apiHeaders();
      delete headers['Content-Type']; // browser sets multipart boundary
      const res = await fetch(`/api/data/${S.currentEntity}/import`, {method: 'POST', headers, body: form});
      const body = await res.json().catch(() => null);
      if (!res.ok) throw new Error(body?.error || `Máy chủ trả lỗi ${res.status}`);
      const errors = (body.errors || []).map(e =>
        `<li><b>Dòng ${e.row}:</b> ${esc(e.message)}</li>`).join('');
      $('dxResult').innerHTML = `
        <p><b>${esc(body.message)}</b></p>
        ${errors ? `<p class="muted">Các dòng chưa nhập được (sửa trong file rồi nhập lại, dòng đã đúng không bị trùng):</p><ul>${errors}</ul>` : ''}`;
      toast(body.message, 7000);
      document.dispatchEvent(new CustomEvent('muonroi:data-imported',
        {detail: {entity: S.currentEntity}}));
    } catch (e) {
      $('dxResult').innerHTML = `<p><b>Chưa nhập được:</b> ${esc(e.message)}</p>`;
      toast(e.message, 8000);
    } finally {
      $('dxImport').disabled = false;
    }
  });
}

export function refreshExchangeHint() {
  const hint = $('dxEntityHint');
  if (!hint) return;
  const label = ENTITY_LABEL[S.currentEntity] || S.currentEntity;
  hint.textContent = IMPORTABLE.includes(S.currentEntity)
    ? `Đang chọn: ${label} — nhập và xuất đều dùng được.`
    : `Đang chọn: ${label} — loại này chỉ xuất CSV; muốn nhập hãy chọn Sản phẩm, Khách hàng hoặc Đơn hàng.`;
}

/* ─────── Trạng thái kênh thông báo (Outbox tab) ───────
   Chỉ hiển thị trạng thái + lịch sử gửi. Lưu khoá/gửi thử nằm duy nhất ở
   mục Kết nối & khoá — không còn form lưu trùng tại đây. */

const CHANNEL_LABEL = {email: 'Gmail (SMTP)', slack: 'Slack',
  telegram: 'Telegram', zalo: 'Zalo OA'};

function buildNotifyPanel() {
  const host = $('tab-outbox')?.querySelector('.card') || $('tab-outbox');
  if (!host || $('notifyChannelsPanel')) return;
  const panel = document.createElement('div');
  panel.id = 'notifyChannelsPanel';
  panel.innerHTML = `
    <hr/>
    <h3>Trạng thái kênh thông báo Gmail (SMTP) / Slack / Telegram / Zalo OA</h3>
    <p class="muted">Quy trình dùng bước <b>Gửi thông báo</b> chọn kênh nào đã kết nối sẽ
      <b>gửi thật</b> qua kênh đó; chưa có khoá thì thông báo chỉ ghi vào hộp thư đi bên trên —
      hệ thống nói rõ, không giả vờ đã gửi. Khoá chỉ lưu tại một nơi duy nhất:
      mục <b>Kết nối &amp; khoá</b> (kèm hướng dẫn lấy khoá và nút gửi thử từng kênh).</p>
    <p><button class="btn primary" id="notifyGoCredentials" type="button">
      Mở Kết nối &amp; khoá để cài đặt kênh / gửi thử</button></p>
    <div id="notifyChannelsBody"><p class="muted">Đang tải trạng thái kênh…</p></div>
    <h4>Lịch sử gửi gần đây</h4>
    <div id="notifyDeliveries"><p class="muted">—</p></div>`;
  host.appendChild(panel);
  $('notifyGoCredentials').addEventListener('click', () => {
    // Tab button wiring (main.js) handles island/shell sync; fall back to
    // the hash route used by the Angular shell.
    const tab = document.querySelector('[data-tab="credentials"]');
    if (tab) tab.click();
    else location.hash = '#/ket-noi';
  });
  loadNotifyChannels();
}

let notifySeq = 0;
export async function loadNotifyChannels() {
  const body = $('notifyChannelsBody');
  if (!body) return;
  const seq = ++notifySeq;
  // Trạng thái cũ (vd "Chưa kết nối Slack") không được đứng yên trong lúc
  // tải lại sau khi shop vừa kết nối khoá ở mục Kết nối & khoá (P4-B).
  body.innerHTML = '<p class="muted">Đang tải trạng thái kênh…</p>';
  let status;
  try {
    status = await fetchJson('/api/notify-channels');
  } catch (e) {
    if (seq === notifySeq) body.innerHTML = `<p class="muted">${esc(e.message)}</p>`;
    return;
  }
  if (seq !== notifySeq) return;
  body.innerHTML = `<div class="table-wrap"><table>
    <tr><th>Kênh</th><th>Trạng thái</th><th>Người nhận / đích</th></tr>
    ${(status.channels || []).map(s => {
      const zaloExtra = s.channel === 'zalo' && s.configured
        ? (s.hasRefreshToken
            ? ' · access token tự gia hạn bằng refresh token'
            : ' · chưa có refresh token, access token hết hạn sẽ phải dán lại ở Kết nối & khoá')
        : '';
      return `<tr><td><strong>${esc(CHANNEL_LABEL[s.channel] || s.channel)}</strong></td>
        <td>${s.configured && s.suspended
          ? `Khoá đang tạm ngưng do gói Miễn phí (khoá ${esc(s.secretHint || '')}) — thông báo chỉ ghi hộp thư đi, chưa gửi thật; nâng Pro là khoá tự dùng lại`
          : s.configured
          ? `Đã kết nối (khoá ${esc(s.secretHint || '')})${esc(zaloExtra)}`
          : 'Chưa kết nối — thông báo chỉ ghi hộp thư đi, chưa gửi thật'}</td>
        <td>${esc(s.targetId || '—')}</td></tr>`;
    }).join('')}
    </table></div>`;
  loadDeliveries();
}

async function loadDeliveries() {
  const host = $('notifyDeliveries');
  if (!host) return;
  try {
    const rows = await fetchJson('/api/notify-channels/deliveries?take=15');
    const label = {sent: 'Đã gửi thật', failed: 'Gửi thất bại', outbox: 'Hộp thư đi (chưa gửi)'};
    host.innerHTML = rows.length ? `<table><tr><th>Thời gian</th><th>Kênh</th><th>Kết quả</th><th>Nội dung</th></tr>
      ${rows.map(d => `<tr><td>${esc(new Date(d.createdAt).toLocaleString('vi-VN'))}</td>
        <td>${esc(CHANNEL_LABEL[d.channel] || d.channel)}</td>
        <td>${esc(label[d.status] || d.status)}</td><td>${esc(d.message)}</td></tr>`).join('')}</table>`
      : '<p class="muted">Chưa có lần gửi nào qua các kênh này.</p>';
  } catch {
    host.innerHTML = isAuthReady()
      ? '<p class="muted">Đăng nhập để xem lịch sử gửi.</p>'
      : '<p class="muted" aria-busy="true">Đang tải lịch sử gửi…</p>';
  }
}

/** Idempotent: safe to call on every Data-tab load; also refreshes labels. */
export function initDataExchange() {
  if (!built) {
    buildExchangePanel();
    buildNotifyPanel();
    built = true;
  }
  refreshExchangeHint();
}
