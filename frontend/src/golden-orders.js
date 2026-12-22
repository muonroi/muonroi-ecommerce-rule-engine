/* Muonroi Studio — Bộ đơn mẫu (golden set) dùng chung cho wizard
   khuyến mãi và editor quy trình tính giá (P6-B, blind vòng 8).

   Trước đây bộ đơn mẫu chỉ nằm cuối wizard và bắt lưu mốc thủ công
   trước khi sửa mới so được; người sửa khuyến mãi/quy trình không thấy
   nó thành bộ hồi quy. Nay nút chính "So với bản đang chạy thật" chạy
   5 đơn mẫu lưu sẵn hai lượt — tính giá thật đang chạy của shop và bản
   đang sửa (graph wizard/canvas) — báo từng case PASS/ĐỔI kèm delta
   tiền (trước/sau/chênh), không so với "không giảm". Mốc lưu thủ công
   vẫn còn cho ai muốn chốt baseline dài hạn. Mọi con số do máy chủ
   tính (GoldenOrderService + GoldenSetRunner của core). */
import { api, authToken, currentTenantId } from './api.js';
import { esc, money, toast } from './util.js';
import { icon } from './icons.js';

function signedMoney(delta) {
  if (delta == null) return '—';
  if (delta === 0) return '0đ';
  return (delta > 0 ? '+' : '−') + money(Math.abs(delta));
}

function resultHtml(result) {
  const published = result.kind === 'published';
  const expectedLabel = published ? 'Bản đang chạy' : 'Mốc đã lưu';
  const actualLabel = published ? 'Bản đang sửa' : 'Kết quả mới';
  const badge = c => c.status === 'passed'
    ? '<span class="run-badge ok">PASS</span>'
    : c.status === 'changed'
      ? '<span class="run-badge partial">ĐỔI</span>'
      : '<span class="run-badge error">LỖI</span>';
  const rows = result.cases.map(c => `<tr>
      <td><strong>${esc(c.name)}</strong>
        ${c.status === 'changed' && c.diffs?.length
          ? `<ul class="golden-diffs">${c.diffs.map(d =>
              `<li>${esc(d.text)}</li>`).join('')}</ul>` : ''}
        ${c.status === 'error'
          ? `<div class="hint">${esc(c.error || '')}</div>` : ''}</td>
      <td>${badge(c)}<div class="hint">${esc(c.statusLabel || '')}</div></td>
      <td class="num">${c.expectedGrandTotal == null
        ? '—' : money(c.expectedGrandTotal)}</td>
      <td class="num">${c.actualGrandTotal == null
        ? '—' : money(c.actualGrandTotal)}</td>
      <td class="num"><strong>${signedMoney(c.grandDelta)}</strong></td>
    </tr>`).join('');
  return `<div class="${result.passed ? 'promo-success' : 'promo-warning'}"
      role="status">
    <p><strong>${esc(result.summary)}</strong></p>
    <div class="table-wrap"><table>
      <tr><th>Đơn mẫu</th><th>Kết quả</th>
        <th class="num">${expectedLabel}</th>
        <th class="num">${actualLabel}</th>
        <th class="num">Chênh</th></tr>
      ${rows}
    </table></div>
    <p class="hint">Chênh âm = khách trả ít hơn; chênh dương = khách trả
      nhiều hơn. Đơn mẫu VIP nhập mã WELCOME10 như khách thật; khuyến mãi
      mã khác chỉ giảm khi khách nhập đúng mã đó nên không đổi các đơn
      mẫu không nhập mã ấy.</p>
  </div>`;
}

/**
 * Gắn panel bộ đơn mẫu vào một container.
 * getGraph: () => graph đang sửa (wizard preview / canvas) hoặc null.
 * draftLabel: mô tả bản đang sửa cho người dùng, vd "khuyến mãi này".
 */
export function mountGoldenPanel(box, { getGraph, draftLabel }) {
  if (!box) return { refresh: async () => {} };
  box.innerHTML = `<div class="promo-note-box golden-panel" role="note">
    <strong>${icon('checkCircle', 15)} Bộ đơn mẫu — kiểm tra hồi quy
      trước khi xuất bản:</strong>
    <p>Chạy 5 đơn mẫu lưu sẵn so <b>${esc(draftLabel)}</b> với
      <b>bản đang chạy thật</b> của shop: đơn nào đổi tiền, đổi bao nhiêu
      sẽ hiện rõ từng case PASS/ĐỔI kèm chênh lệch — không so với
      “không giảm”.</p>
    <p class="muted" data-golden-info>Đang tải bộ đơn mẫu…</p>
    <div class="toolbar-group">
      <button class="btn primary small" type="button" data-golden-compare>
        So với bản đang chạy thật</button>
      <button class="btn secondary small" type="button" data-golden-capture>
        Lưu mốc hiện tại</button>
      <button class="btn secondary small" type="button" data-golden-run disabled>
        Chạy lại so với mốc đã lưu</button>
    </div>
    <div data-golden-result aria-live="polite"></div>
  </div>`;
  const info = box.querySelector('[data-golden-info]');
  const resultBox = box.querySelector('[data-golden-result]');
  const btnCompare = box.querySelector('[data-golden-compare]');
  const btnCapture = box.querySelector('[data-golden-capture]');
  const btnRun = box.querySelector('[data-golden-run]');
  const buttons = [btnCompare, btnCapture, btnRun];
  let hasBaseline = false;

  async function refresh() {
    try {
      const data = await api(
        `/api/studio/golden-orders?tenantId=${currentTenantId()}`);
      hasBaseline = !!data.exists;
      btnRun.disabled = !hasBaseline;
      info.textContent = `${data.message} Đơn mẫu: ` +
        `${data.caseNames.join('; ')}.`;
    } catch (e) {
      info.textContent = 'Chưa tải được bộ đơn mẫu (' +
        (e.message || 'máy chủ chưa phản hồi') +
        '). Vẫn bấm “So với bản đang chạy thật” để thử lại.';
    }
  }

  async function act(action) {
    buttons.forEach(b => { b.disabled = true; });
    resultBox.innerHTML = `<p class="muted">${{
      compare: 'Đang chạy 5 đơn mẫu: bản đang chạy thật và bản đang sửa…',
      capture: 'Đang tính giá các đơn mẫu để lưu mốc…',
      run: 'Đang chạy lại các đơn mẫu và so với mốc đã lưu…'
    }[action]}</p>`;
    try {
      let result;
      if (action === 'compare') {
        const graph = getGraph?.();
        if (!graph) {
          resultBox.innerHTML = `<div class="promo-warning" role="alert">
            Chưa có bản đang sửa để so sánh — hãy chờ chạy thử khuyến mãi
            hiện kết quả (hoặc mở quy trình tính giá trên canvas) rồi bấm
            lại.</div>`;
          return;
        }
        result = await api('/api/studio/golden-orders/compare-published', {
          method: 'POST',
          body: JSON.stringify({ tenantId: currentTenantId(), graph })});
        resultBox.innerHTML = resultHtml(result);
      } else if (action === 'capture') {
        result = await api('/api/studio/golden-orders/capture', {
          method: 'POST',
          body: JSON.stringify({ tenantId: currentTenantId() })});
        toast(result.message, 7000);
        resultBox.innerHTML = '';
        await refresh();
      } else {
        result = await api('/api/studio/golden-orders/run', {
          method: 'POST',
          body: JSON.stringify({ tenantId: currentTenantId() })});
        resultBox.innerHTML = result.cases?.length
          ? resultHtml(result)
          : `<div class="promo-warning" role="alert">
              ${esc(result.summary)}</div>`;
      }
    } catch (e) {
      resultBox.innerHTML = `<div class="promo-error" role="alert">
        ${e.status === 401 && !authToken()
          ? 'Hãy bấm “Dùng thử ngay” hoặc đăng nhập ở góc trên trước.'
          : esc(e.data?.error || e.message ||
              'Chưa thực hiện được, hãy thử lại.')}</div>`;
    } finally {
      btnCompare.disabled = false;
      btnCapture.disabled = false;
      btnRun.disabled = !hasBaseline;
    }
  }

  // Đăng nhập/đổi shop: mốc + danh sách đơn mẫu theo shop mới.
  window.addEventListener('muonroi-auth', () => refresh());
  btnCompare.addEventListener('click', () => act('compare'));
  btnCapture.addEventListener('click', () => act('capture'));
  btnRun.addEventListener('click', () => act('run'));
  refresh();
  return { refresh };
}
