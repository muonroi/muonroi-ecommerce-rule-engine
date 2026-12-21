/* Muonroi Studio — Small DOM/format helpers + toast.
   Split from the former wwwroot/studio.js; user-facing strings stay Vietnamese. */
import { S } from './state.js';

export const $ = id => document.getElementById(id);
export const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
export const money = v => Number(v || 0).toLocaleString('en-US', {minimumFractionDigits:2, maximumFractionDigits:2});
export const debounce = (fn, ms) => { let t; return (...a) => { clearTimeout(t); t = setTimeout(() => fn(...a), ms); }; };

export function toast(msg, ms = 3600) {
  const el = $('toast'); el.textContent = msg; el.classList.add('show');
  clearTimeout(S.toastTimer); S.toastTimer = setTimeout(() => el.classList.remove('show'), ms);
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
        <p>${esc(message)}</p>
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
