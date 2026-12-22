/* Muonroi Studio — Small DOM/format helpers + toast.
   Split from the former wwwroot/studio.js; user-facing strings stay Vietnamese. */
import { S } from './state.js';

export const $ = id => document.getElementById(id);
export const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
/* Tiền luôn hiển thị VNĐ theo định dạng Việt Nam (vd 449.000 ₫), kể cả
   dữ liệu mẫu — giá trị số gửi máy chủ giữ nguyên để không đổi ngưỡng rule. */
const vndFormat = new Intl.NumberFormat('vi-VN',
  {style: 'currency', currency: 'VND', maximumFractionDigits: 0});
export const money = v => vndFormat.format(Number(v || 0));

/* Một nguồn nhãn/giá gói (subscription plan) cho mọi màn hình. Bản quyền
   hệ thống (license) là khái niệm riêng, không dùng để gọi tên gói.
   Máy chủ là nguồn giá VNĐ chính (monthlyPriceVnd + currency VND, hoá
   đơn VND); bảng dưới chỉ dự phòng khi màn hình chưa có dữ liệu API. */
export const PLAN_PRICES_VND = {Free: 0, Pro: 449000, Enterprise: 2490000};
export const planLabel = key =>
  ({Free: 'Miễn phí', Pro: 'Pro', Enterprise: 'Enterprise'}[key] || key || 'Miễn phí');
export const planPriceVnd = key => PLAN_PRICES_VND[key] ?? null;
export const planPriceText = key => {
  const price = planPriceVnd(key);
  return price == null ? 'Liên hệ' : money(price);
};

/* Mọi giờ hiển thị theo Asia/Ho_Chi_Minh, bất kể múi giờ máy người dùng. */
export const VN_TIME_ZONE = 'Asia/Ho_Chi_Minh';
const dateTimeFormat = new Intl.DateTimeFormat('vi-VN',
  {timeZone: VN_TIME_ZONE, dateStyle: 'short', timeStyle: 'short'});
const dateFormat = new Intl.DateTimeFormat('vi-VN',
  {timeZone: VN_TIME_ZONE, dateStyle: 'short'});
const timeFormat = new Intl.DateTimeFormat('vi-VN',
  {timeZone: VN_TIME_ZONE, timeStyle: 'medium'});
const asDate = v => { const d = v instanceof Date ? v : new Date(v);
  return Number.isNaN(d.getTime()) ? null : d; };
export const fmtDateTime = v => { const d = asDate(v); return d ? dateTimeFormat.format(d) : '—'; };
export const fmtDate = v => { const d = asDate(v); return d ? dateFormat.format(d) : '—'; };
export const fmtTime = v => { const d = asDate(v); return d ? timeFormat.format(d) : '—'; };
export const debounce = (fn, ms) => { let t; return (...a) => { clearTimeout(t); t = setTimeout(() => fn(...a), ms); }; };

/* Toast có nút đóng, tự hết hạn; thông báo mới thay thông báo cũ và
   đặt lại đồng hồ nên không bao giờ kẹt trên màn hình. */
export function toast(msg, ms = 3600) {
  const el = $('toast');
  if (!el) return;
  el.innerHTML = `<span class="toast-text">${esc(msg)}</span>
    <button type="button" class="toast-close" aria-label="Đóng thông báo">×</button>`;
  el.classList.add('show');
  const close = () => { el.classList.remove('show'); clearTimeout(S.toastTimer); };
  el.querySelector('.toast-close').addEventListener('click', close);
  clearTimeout(S.toastTimer);
  S.toastTimer = setTimeout(close, Math.max(1200, ms));
}

/** Xoá toast ngay (đổi trang trong island: toast trang trước không treo). */
export function dismissToast() {
  $('toast')?.classList.remove('show');
  clearTimeout(S.toastTimer);
}

/* In-page confirm dialog (Vietnamese). window.confirm can be suppressed by
   the browser/embedder, which made destructive buttons look dead; this
   always renders. Resolves true only when the user confirms. */
export function confirmDialog({title, message, confirmLabel = 'Đồng ý', cancelLabel = 'Huỷ', danger = false}) {
  return new Promise(resolve => {
    const backdrop = document.createElement('div');
    backdrop.className = 'modal-backdrop confirm-backdrop';
    backdrop.innerHTML = `
      <div class="modal confirm-modal" role="alertdialog" aria-modal="true" aria-label="${esc(title)}">
        <h3>${esc(title)}</h3>
        <p>${esc(message).replace(/\n/g, '<br/>')}</p>
        <div class="confirm-actions">
          <button type="button" class="btn secondary" data-confirm-cancel>${esc(cancelLabel)}</button>
          <button type="button" class="btn ${danger ? 'danger' : 'primary'}" data-confirm-ok>${esc(confirmLabel)}</button>
        </div>
      </div>`;
    const done = value => { backdrop.remove(); document.removeEventListener('keydown', onKey); resolve(value); };
    const onKey = e => { if (e.key === 'Escape') done(false); };
    backdrop.querySelector('[data-confirm-cancel]').addEventListener('click', () => done(false));
    backdrop.querySelector('[data-confirm-ok]').addEventListener('click', () => done(true));
    backdrop.addEventListener('click', e => { if (e.target === backdrop) done(false); });
    document.addEventListener('keydown', onKey);
    document.body.appendChild(backdrop);
    backdrop.querySelector('[data-confirm-cancel]').focus();
  });
}

/* In-page prompt dialog (Vietnamese): window.prompt/confirm can be
   suppressed inside an embedded frame, which made buttons look dead.
   Resolves the entered string, or null when cancelled/Esc. */
export function promptDialog({title, message = '', initial = '', confirmLabel = 'Đồng ý'}) {
  return new Promise(resolve => {
    const backdrop = document.createElement('div');
    backdrop.className = 'modal-backdrop confirm-backdrop';
    backdrop.innerHTML = `
      <div class="modal confirm-modal" role="dialog" aria-modal="true" aria-label="${esc(title)}">
        <h3>${esc(title)}</h3>
        ${message ? `<p>${esc(message)}</p>` : ''}
        <input type="text" data-prompt-input value="${esc(initial)}"
          style="width:100%;margin-top:12px" aria-label="${esc(title)}"/>
        <div class="confirm-actions">
          <button type="button" class="btn secondary" data-prompt-cancel>Huỷ</button>
          <button type="button" class="btn primary" data-prompt-ok>${esc(confirmLabel)}</button>
        </div>
      </div>`;
    const input = backdrop.querySelector('[data-prompt-input]');
    const done = value => { backdrop.remove(); document.removeEventListener('keydown', onKey); resolve(value); };
    const onKey = e => {
      if (e.key === 'Escape') done(null);
      if (e.key === 'Enter') done(input.value);
    };
    backdrop.querySelector('[data-prompt-cancel]').addEventListener('click', () => done(null));
    backdrop.querySelector('[data-prompt-ok]').addEventListener('click', () => done(input.value));
    backdrop.addEventListener('click', e => { if (e.target === backdrop) done(null); });
    document.addEventListener('keydown', onKey);
    document.body.appendChild(backdrop);
    input.focus(); input.select();
  });
}

/* Khoá chống chạy trùng (Idempotency-Key): cùng nội dung + cùng lượt
   (nonce) thì cùng khoá, nên bấm đúp / gửi lại do mạng chập chờn không
   tạo hai lần; đổi nội dung hoặc đã thành công (tăng nonce) thì khoá
   mới, thao tác chủ đích vẫn chạy. Máy chủ dedupe bằng core
   IRuleIdempotencyStore. */
export async function idempotencyKeyFor(scope, payload, nonce) {
  const text = `${scope}|${nonce}|${JSON.stringify(payload)}`;
  try {
    const digest = await crypto.subtle.digest(
      'SHA-256', new TextEncoder().encode(text));
    const hex = [...new Uint8Array(digest)]
      .map(b => b.toString(16).padStart(2, '0')).join('');
    return `${scope}-${nonce}-${hex.slice(0, 32)}`;
  } catch {
    let h = 5381;
    for (let i = 0; i < text.length; i++)
      h = ((h << 5) + h + text.charCodeAt(i)) >>> 0;
    return `${scope}-${nonce}-${h.toString(16)}`;
  }
}
