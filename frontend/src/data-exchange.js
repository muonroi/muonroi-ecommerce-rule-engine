/* Muonroi Studio — P1: Excel/CSV import-export + Zalo/Telegram channels.
   Panels are injected into the Data tab and Outbox tab so studio.html stays
   untouched. Secrets are typed into password fields, sent once, then cleared;
   the server only ever returns a masked hint. */
import { S } from './state.js';
import { apiHeaders } from './api.js';
import { $, esc, toast } from './util.js';

const ENTITY_LABEL = {products: 'Sản phẩm', customers: 'Khách hàng', orders: 'Đơn hàng', promotions: 'Khuyến mãi'};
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
    <p class="muted">Nhập <b>Sản phẩm</b> hoặc <b>Khách hàng</b> từ file .xlsx/.csv (tối đa 2 MB, 1.000 dòng/lần).
      Dòng đúng sẽ vào ngay, dòng sai được báo rõ từng dòng để sửa. Trùng SKU (sản phẩm) hoặc trùng email (khách)
      sẽ <b>cập nhật</b> bản ghi cũ thay vì tạo trùng. Xuất CSV áp dụng cho mọi loại dữ liệu đang chọn.</p>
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
    if (!['products', 'customers'].includes(S.currentEntity)) {
      toast('Chỉ nhập được Sản phẩm hoặc Khách hàng — hãy chọn đúng tab loại dữ liệu ở trên.', 7000);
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
      document.dispatchEvent(new CustomEvent('muonroi:data-imported'));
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
  hint.textContent = ['products', 'customers'].includes(S.currentEntity)
    ? `Đang chọn: ${label} — nhập và xuất đều dùng được.`
    : `Đang chọn: ${label} — loại này chỉ xuất CSV; muốn nhập hãy chọn Sản phẩm hoặc Khách hàng.`;
}

/* ───────────────── Zalo / Telegram channels (Outbox tab) ───────────────── */

const CHANNELS = [
  {id: 'telegram', label: 'Telegram', secretLabel: 'Bot token', targetLabel: 'Chat ID người nhận/nhóm',
   secretPh: '123456789:AAE…', targetPh: 'Ví dụ: 123456789 hoặc -1001234567890'},
  {id: 'zalo', label: 'Zalo OA', secretLabel: 'Access token của OA', targetLabel: 'User ID người nhận trên Zalo',
   secretPh: 'Dán access token lấy từ Zalo OA', targetPh: 'Ví dụ: 1234567890123456789'}
];

function buildNotifyPanel() {
  const host = $('tab-outbox')?.querySelector('.card') || $('tab-outbox');
  if (!host || $('notifyChannelsPanel')) return;
  const panel = document.createElement('div');
  panel.id = 'notifyChannelsPanel';
  panel.innerHTML = `
    <hr/>
    <h3>Kênh thông báo Zalo / Telegram</h3>
    <p class="muted">Cấu hình khoá một lần cho shop: quy trình dùng bước <b>Gửi thông báo</b> chọn kênh
      Zalo/Telegram sẽ <b>gửi thật</b>. Chưa có khoá thì thông báo chỉ ghi vào hộp thư đi bên trên —
      hệ thống nói rõ, không giả vờ đã gửi. Khoá được mã hoá trong két của shop, không hiển thị lại
      (chỉ hiện 4 ký tự cuối để bạn đối chiếu). Cần quyền quản trị shop (Admin) để lưu khoá/gửi thử.</p>
    <div id="notifyChannelsBody"><p class="muted">Đang tải trạng thái kênh…</p></div>
    <h4>Lịch sử gửi gần đây</h4>
    <div id="notifyDeliveries"><p class="muted">—</p></div>`;
  host.appendChild(panel);
  loadNotifyChannels();
}

export async function loadNotifyChannels() {
  const body = $('notifyChannelsBody');
  if (!body) return;
  let status;
  try {
    status = await fetchJson('/api/notify-channels');
  } catch (e) {
    body.innerHTML = `<p class="muted">${esc(e.message)}</p>`;
    return;
  }
  body.innerHTML = CHANNELS.map(ch => {
    const s = (status.channels || []).find(c => c.channel === ch.id) || {};
    return `
    <div class="card" style="margin:10px 0">
      <h4 style="margin-top:0">${ch.label} — ${s.configured
        ? `đã cấu hình (khoá ${esc(s.secretHint || '')}, người nhận ${esc(s.targetId || '')})`
        : 'chưa cấu hình khoá'}</h4>
      <details><summary>Hướng dẫn lấy khoá ${ch.label} từng bước</summary>
        <p class="muted">${esc(s.guide || '')}</p></details>
      <div class="toolbar-group" style="flex-wrap:wrap;gap:8px;margin-top:8px">
        <input id="nc-${ch.id}-secret" type="password" autocomplete="off"
          placeholder="${esc(ch.secretPh)}" aria-label="${esc(ch.secretLabel)}" style="min-width:260px"/>
        <input id="nc-${ch.id}-target" type="text" autocomplete="off"
          placeholder="${esc(ch.targetPh)}" aria-label="${esc(ch.targetLabel)}"
          value="${esc(s.targetId || '')}" style="min-width:220px"/>
        <button class="btn primary" data-nc-save="${ch.id}">Lưu khoá</button>
        ${s.configured ? `<button class="btn secondary" data-nc-delete="${ch.id}">Xoá khoá</button>` : ''}
      </div>
      <div class="toolbar-group" style="flex-wrap:wrap;gap:8px;margin-top:8px">
        <input id="nc-${ch.id}-message" type="text" style="min-width:320px"
          value="Xin chào! Đây là tin nhắn thử từ Muonroi Studio." aria-label="Nội dung gửi thử"/>
        <button class="btn secondary" data-nc-send="${ch.id}">Gửi thử qua ${ch.label}</button>
      </div>
      <div id="nc-${ch.id}-result" aria-live="polite"></div>
    </div>`;
  }).join('');

  body.querySelectorAll('[data-nc-save]').forEach(btn => btn.addEventListener('click', async () => {
    const id = btn.dataset.ncSave;
    const secretEl = $(`nc-${id}-secret`);
    try {
      const r = await fetchJson(`/api/notify-channels/${id}`, {
        method: 'PUT',
        body: JSON.stringify({secret: secretEl.value, targetId: $(`nc-${id}-target`).value})
      });
      secretEl.value = '';
      toast(r.message, 7000);
      loadNotifyChannels();
    } catch (e) { toast(e.message, 8000); }
  }));
  body.querySelectorAll('[data-nc-delete]').forEach(btn => btn.addEventListener('click', async () => {
    if (!confirm('Xoá khoá kênh này? Thông báo sau đó chỉ ghi vào hộp thư đi.')) return;
    try {
      const r = await fetchJson(`/api/notify-channels/${btn.dataset.ncDelete}`, {method: 'DELETE'});
      toast(r.message, 7000);
      loadNotifyChannels();
    } catch (e) { toast(e.message, 8000); }
  }));
  body.querySelectorAll('[data-nc-send]').forEach(btn => btn.addEventListener('click', async () => {
    const id = btn.dataset.ncSend;
    const out = $(`nc-${id}-result`);
    out.innerHTML = '<p class="muted">Đang gửi…</p>';
    try {
      const r = await fetchJson(`/api/notify-channels/${id}/send`, {
        method: 'POST',
        body: JSON.stringify({message: $(`nc-${id}-message`).value})
      });
      out.innerHTML = `<p><b>${esc(r.message)}</b>${r.detail ? `<br/><span class="muted">Chi tiết kỹ thuật: ${esc(r.detail)}</span>` : ''}</p>`;
      loadDeliveries();
    } catch (e) {
      out.innerHTML = `<p><b>Chưa gửi được:</b> ${esc(e.message)}</p>`;
    }
  }));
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
        <td>${d.channel === 'telegram' ? 'Telegram' : 'Zalo OA'}</td>
        <td>${esc(label[d.status] || d.status)}</td><td>${esc(d.message)}</td></tr>`).join('')}</table>`
      : '<p class="muted">Chưa có lần gửi Zalo/Telegram nào.</p>';
  } catch { host.innerHTML = '<p class="muted">Đăng nhập để xem lịch sử gửi.</p>'; }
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
