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
