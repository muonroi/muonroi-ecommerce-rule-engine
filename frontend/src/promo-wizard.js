/* Muonroi Studio — Wizard "Tạo khuyến mãi" cho chủ shop không biết code
   (P3 nhánh B, SHOP-04/05/06): chọn giảm % hoặc số tiền + đơn tối thiểu
   (+ tuỳ chọn mã coupon / hạng khách), chạy thử ngay với đơn mẫu
   600.000đ và 400.000đ kèm giải thích + cảnh báo giảm chồng, rồi lưu
   thành quy trình tính giá 3 bước thật. Mọi con số do máy chủ tính
   (POST /api/studio/promotion-wizard/preview|save) — giao diện không tự
   tính tiền. */
import { S } from './state.js';
import { api, authToken, currentTenantId } from './api.js';
import { fitToView, refreshWorkflow } from './workflow-editor.js';
import { renderSimPanel } from './simulation.js';
import { switchTab } from './main.js';
import { ensureQuotaForNewWorkflow, loadMyWorkflows, loadSavedWorkflows, openSavedWorkflow } from './workflows.js';
import { $, debounce, esc, idempotencyKeyFor, money, toast } from './util.js';
import { icon } from './icons.js';

const TIERS = [['', 'Mọi hạng khách'], ['standard', 'Thường'], ['silver', 'Bạc'],
  ['gold', 'Vàng'], ['vip', 'VIP']];
/* Mặc định khách Thường (P4-B): thấy đúng khoản giảm của khuyến mãi này
   trước; chọn VIP khi muốn kiểm tra mức giảm chồng tối đa. */
/* Số năm gắn bó của khách mẫu hiện ngay trên lựa chọn (P6-A): đây là đầu
   vào của giảm thân thiết, không phải giả định ẩn. */
const SAMPLE_TIERS = [['standard', 'Thường, gắn bó 0 năm — mặc định, ít ưu đãi nhất'],
  ['silver', 'Bạc, gắn bó 2 năm'], ['gold', 'Vàng, gắn bó 3 năm'],
  ['vip', 'VIP, gắn bó 6 năm — thấy giảm chồng nhiều nhất']];

let previewSeq = 0;
let lastPreview = null;
/* Lượt lưu hiện tại: tăng sau mỗi lần lưu thành công để lần xuất bản
   chủ đích tiếp theo (kể cả cùng nội dung) là khoá chống trùng mới. */
let saveNonce = 0;

function formValues() {
  return {
    tenantId: currentTenantId(),
    name: $('promoName').value.trim() || null,
    mode: document.querySelector('input[name="promoMode"]:checked')?.value || 'percent',
    value: Number($('promoValue').value) || 0,
    minSubtotal: Number($('promoMin').value) || 0,
    couponCode: $('promoCoupon').value.trim() || null,
    requiredTier: $('promoTier').value || null,
    sampleTier: $('promoSampleTier').value || null
  };
}

export async function openPromoWizard() {
  // Đầy hạn mức quy trình thì chặn ngay, không mở wizard rồi chặn lúc lưu.
  if (!await ensureQuotaForNewWorkflow('Tạo khuyến mãi mới')) return;
  $('promoSampleTier').value = 'standard'; // mỗi lần mở lại về khách Thường
  $('promoModal').hidden = false;
  $('promoSaveResult').innerHTML = '';
  loadAutoPromotions();
  loadGoldenPanel();
  runPreview();
  $('promoValue').focus();
}
export function closePromoWizard() { $('promoModal').hidden = true; }

function syncModeUi() {
  const mode = document.querySelector('input[name="promoMode"]:checked')?.value;
  $('promoValueLabel').textContent = mode === 'fixed'
    ? 'Giảm cố định bao nhiêu tiền? (đ)' : 'Giảm bao nhiêu phần trăm? (%)';
  $('promoValue').placeholder = mode === 'fixed' ? 'Ví dụ: 50000' : 'Ví dụ: 10';
  $('promoValueHint').textContent = mode === 'fixed'
    ? 'Mỗi đơn đủ điều kiện được trừ thẳng số tiền này.'
    : 'Phần trăm tính trên tạm tính của đơn (chưa gồm thuế/phí vận chuyển).';
}

async function runPreview() {
  const seq = ++previewSeq;
  const body = $('promoPreview');
  body.innerHTML = '<p class="muted">Đang chạy thử với đơn mẫu 600.000đ và 400.000đ…</p>';
  try {
    const result = await api('/api/studio/promotion-wizard/preview',
      {method: 'POST', body: JSON.stringify(formValues())});
    if (seq !== previewSeq) return; // form changed while waiting
    lastPreview = result;
    body.innerHTML = previewHtml(result);
  } catch (e) {
    if (seq !== previewSeq) return;
    lastPreview = null;
    const errors = e.data?.errors || [e.message];
    body.innerHTML = `<div class="promo-error" role="alert">
      <strong>Chưa chạy thử được:</strong>
      <ul>${errors.map(x => `<li>${esc(x)}</li>`).join('')}</ul></div>`;
  }
}
const schedulePreview = debounce(runPreview, 450);

function breakdownHtml(sample) {
  const rows = sample.breakdown.map(line => `
    <tr class="${line.applied ? '' : 'promo-line-off'}">
      <td>${esc(line.label)}<div class="promo-note">${esc(line.note)}</div></td>
      <td class="promo-amount">${line.kind === 'summary' || line.kind === 'total' || line.kind === 'subtotal'
        ? money(line.amount)
        : (line.amount < 0 ? '−' + money(-line.amount)
          : line.amount > 0 ? '+' + money(line.amount) : '0đ')}</td>
    </tr>`).join('');
  return `<table class="promo-table"><tbody>${rows}</tbody></table>`;
}

function sampleHtml(sample) {
  const stacking = sample.stacking?.length ? `
    <div class="promo-warning" role="alert">
      <strong>${icon('alert', 15)} Đang cộng dồn các khoản giảm khác:</strong>
      ngoài khuyến mãi này, đơn mẫu còn được giảm thêm
      <strong>${money(sample.stackingTotal)}</strong> bởi các khoản đang có:
      <ul>${sample.stacking.map(s =>
        `<li>${esc(s.label)}: −${money(s.amount)}</li>`).join('')}</ul>
      Tổng giảm ${money(sample.totalDiscountAmount)} trên tạm tính ${money(sample.subtotal)}.
      Kiểm tra biên lợi nhuận trước khi xuất bản.
    </div>` : '';
  const otherWarnings = (sample.warnings || [])
    .filter(w => !w.startsWith('Cảnh báo giảm chồng'))
    .map(w => `<div class="promo-warning" role="alert">${esc(w)}</div>`).join('');
  return `<section class="promo-sample" aria-label="${esc(sample.label)}">
    <h3>${esc(sample.label)}</h3>
    <p class="promo-headline">${sample.wizardApplied
      ? `Khuyến mãi này giảm <strong>${money(sample.wizardAmount)}</strong> cho đơn này.`
      : '<strong>Khuyến mãi này không giảm đồng nào cho đơn này</strong> (lý do ở bảng dưới).'}
      Khách trả tổng cộng <strong>${money(sample.grandTotal)}</strong>
      (nếu không có khuyến mãi này: ${money(sample.grandTotalWithoutWizard)}).</p>
    ${stacking}${otherWarnings}
    <details class="promo-details">
      <summary>Vì sao ra số này? Xem từng dòng tiền</summary>
      ${breakdownHtml(sample)}
      <p class="muted">${esc(sample.decisionExplanation)}</p>
    </details>
  </section>`;
}

/* Sự thật theo code máy chủ (P5-A, blind vòng 6): đơn thật gồm giảm nền
   của shop (hạng, bảng quyết định, thân thiết) + MỌI khuyến mãi không mã
   đang bật đủ điều kiện (tự áp, cộng dồn từng khoản có dòng giải thích)
   + đúng MỘT mã coupon khách nhập nếu mã đang bật. Quy trình dữ liệu
   (sản phẩm/khách/đơn/khuyến mãi) đã xuất bản cùng thao tác chạy TẤT CẢ,
   nối tiếp nhau, mỗi quy trình lấy bản mới nhất. */
const MULTI_WORKFLOW_NOTE = `<div class="promo-note-box" role="note">
  <strong>Nhiều khuyến mãi đã xuất bản thì áp dụng thế nào?</strong>
  Tiền của đơn thật gồm các khoản giảm nền của shop (hạng khách, bảng quyết định,
  thân thiết — cộng dồn với nhau), <b>mọi khuyến mãi không mã đang bật</b> mà đơn
  đủ điều kiện (tự áp dụng, khách không cần nhập mã, từng khoản có dòng giải thích)
  và <b>đúng một mã coupon</b> khách nhập nếu mã đang bật.
  Khuyến mãi không mã xuất bản xong là giảm thật ngay cho đơn tạo trong “Dữ liệu”,
  đơn nhập Excel/CSV và kết quả tính giá; tắt khuyến mãi ở danh sách
  “Khuyến mãi tự động của shop” bên dưới thì đơn mới không giảm nữa.
  Riêng quy trình dữ liệu (khi tạo/sửa/xoá sản phẩm, khách, đơn, khuyến mãi) đã xuất bản
  cùng một thao tác sẽ <b>chạy tất cả, nối tiếp nhau</b> (mỗi quy trình lấy phiên bản mới nhất).
</div>`;

function previewHtml(result) {
  return `<p class="promo-summary">Bạn sắp tạo: <strong>${esc(result.summary)}</strong>.</p>
    <p class="muted">${esc(result.sampleCustomerLabel)}. Hai đơn mẫu dưới đây chạy bằng
      đúng quy tắc tính giá thật của shop (giảm theo hạng, bảng quyết định, thuế, vận chuyển).</p>
    ${result.samples.map(sampleHtml).join('')}
    ${MULTI_WORKFLOW_NOTE}`;
}

async function savePromo(status) {
  const btnDraft = $('promoSaveDraft'), btnPublish = $('promoPublish');
  btnDraft.disabled = btnPublish.disabled = true;
  try {
    const payload = {...formValues(), status};
    const result = await api('/api/studio/promotion-wizard/save', {
      method: 'POST',
      headers: {'Idempotency-Key':
        await idempotencyKeyFor('promo-wizard-save', payload, saveNonce)},
      body: JSON.stringify(payload)
    });
    saveNonce++; // lưu xong: lần bấm sau là thao tác mới, không phải gửi lại
    const wf = result.workflow;
    $('promoSaveResult').innerHTML = `<div class="promo-success" role="status">
      <strong>${icon('check', 15)} Đã lưu “${esc(wf.name)}”</strong>
      (phiên bản ${wf.version}, ${wf.status === 'published' ? 'đã xuất bản' : 'bản nháp'}).
      <p>${esc(result.howToUse)}</p>
      <button class="btn secondary small" id="promoOpenSaved" type="button">
        Mở quy trình này trên canvas</button></div>`;
    $('promoOpenSaved').addEventListener('click', async () => {
      closePromoWizard();
      switchTab('workflow');
      await openSavedWorkflow(wf.id);
      document.querySelector('.studio-grid')
        ?.scrollIntoView({behavior: 'smooth', block: 'start'});
    });
    toast(status === 'published'
      ? (result.autoPromotion
          ? 'Đã xuất bản và đang bật: đơn thật đủ điều kiện sẽ tự được giảm, không cần mã.'
          : 'Đã xuất bản khuyến mãi. Mở “Quy trình của tôi” để xem hoặc sửa tiếp.')
      : 'Đã lưu nháp khuyến mãi.');
    loadSavedWorkflows(); loadMyWorkflows(); loadAutoPromotions(); loadGoldenPanel();
  } catch (e) {
    if (e.status === 401 && !authToken()) {
      toast('Hãy bấm “Dùng thử ngay” hoặc đăng nhập ở góc trên trước khi lưu khuyến mãi.', 8000);
      $('loginBtn')?.click();
    } else {
      const errors = e.data?.errors || [e.message];
      $('promoSaveResult').innerHTML = `<div class="promo-error" role="alert">
        <strong>Chưa lưu được:</strong>
        <ul>${errors.map(x => `<li>${esc(typeof x === 'string' ? x : x.message)}</li>`).join('')}</ul></div>`;
    }
  } finally {
    btnDraft.disabled = btnPublish.disabled = false;
  }
}

/* P5-A: danh sách khuyến mãi tự động (không mã) của shop + bật/tắt.
   Tắt xong đơn tạo mới không giảm nữa; đơn đã tạo giữ nguyên. */
async function loadAutoPromotions() {
  const box = $('promoAutoList');
  if (!box) return;
  try {
    const list = await api(
      `/api/studio/promotion-wizard/auto-promotions?tenantId=${currentTenantId()}`);
    if (!list.length) {
      box.innerHTML = `<div class="promo-note-box" role="note">
        <strong>Khuyến mãi tự động của shop:</strong> chưa có khuyến mãi không mã nào.
        Tạo một khuyến mãi để trống ô mã coupon rồi bấm “Xuất bản khuyến mãi” —
        đơn thật đủ điều kiện sẽ tự được giảm.</div>`;
      return;
    }
    box.innerHTML = `<div class="promo-note-box" role="note">
      <strong>Khuyến mãi tự động của shop (không cần mã):</strong>
      <ul>${list.map(p => `<li>“${esc(p.name)}” — ${esc(p.summary)} —
        <b>${p.active ? 'đang bật, đơn đủ điều kiện tự được giảm' : 'đang tắt, đơn mới không giảm'}</b>
        <button class="btn secondary small" type="button" data-auto-toggle="${p.id}"
          data-auto-active="${p.active ? 'false' : 'true'}">${p.active ? 'Tắt' : 'Bật'}</button>
      </li>`).join('')}</ul></div>`;
    box.querySelectorAll('[data-auto-toggle]').forEach(btn =>
      btn.addEventListener('click', async () => {
        btn.disabled = true;
        try {
          const result = await api(
            `/api/studio/promotion-wizard/auto-promotions/${btn.dataset.autoToggle}/toggle`,
            {method: 'POST', body: JSON.stringify({
              tenantId: currentTenantId(),
              active: btn.dataset.autoActive === 'true'})});
          toast(result.message, 7000);
          loadAutoPromotions(); runPreview();
        } catch (e) {
          toast(e.status === 401 && !authToken()
            ? 'Hãy bấm “Dùng thử ngay” hoặc đăng nhập trước khi bật/tắt khuyến mãi.'
            : (e.message || 'Chưa bật/tắt được khuyến mãi, hãy thử lại.'), 8000);
          btn.disabled = false;
        }
      }));
  } catch (e) {
    box.innerHTML = `<div class="promo-note-box" role="note">
      Chưa tải được danh sách khuyến mãi tự động của shop (${esc(e.message || 'máy chủ chưa phản hồi')}).
      Đóng wizard rồi mở lại để thử lại.</div>`;
  }
}


/* Bộ đơn mẫu (golden set): lưu mốc kết quả tính giá của các đơn mẫu,
   đổi khuyến mãi/quy tắc xong chạy lại để xem đơn nào đổi tiền và lệch
   bao nhiêu. Mọi con số do máy chủ tính (GoldenSetRunner của core). */
async function loadGoldenPanel() {
  const box = $('promoGolden');
  if (!box) return;
  try {
    const info = await api(
      `/api/studio/golden-orders?tenantId=${currentTenantId()}`);
    box.innerHTML = `<div class="promo-note-box" role="note">
      <strong>Bộ đơn mẫu — kiểm tra tiền không đổi ngoài ý muốn:</strong>
      <p>${esc(info.message)}</p>
      <p class="muted">Đơn mẫu: ${info.caseNames.map(esc).join('; ')}.</p>
      <button class="btn secondary small" type="button" id="goldenCapture">
        Lưu mốc hiện tại</button>
      <button class="btn secondary small" type="button" id="goldenRun"
        ${info.exists ? '' : 'disabled'}>Chạy lại bộ đơn mẫu</button>
      <div id="goldenResult" aria-live="polite"></div>
    </div>`;
    $('goldenCapture').addEventListener('click', () => goldenAction('capture'));
    $('goldenRun').addEventListener('click', () => goldenAction('run'));
  } catch (e) {
    box.innerHTML = `<div class="promo-note-box" role="note">
      Chưa tải được bộ đơn mẫu (${esc(e.message || 'máy chủ chưa phản hồi')}).
      Đóng wizard rồi mở lại để thử lại.</div>`;
  }
}

async function goldenAction(action) {
  const resultBox = $('goldenResult');
  const btnCapture = $('goldenCapture'), btnRun = $('goldenRun');
  btnCapture.disabled = btnRun.disabled = true;
  resultBox.innerHTML = `<p class="muted">${action === 'capture'
    ? 'Đang tính giá các đơn mẫu để lưu mốc…'
    : 'Đang chạy lại các đơn mẫu và so với mốc…'}</p>`;
  try {
    const result = await api(`/api/studio/golden-orders/${action}`, {
      method: 'POST',
      body: JSON.stringify({tenantId: currentTenantId()})});
    if (action === 'capture') {
      toast(result.message, 7000);
      await loadGoldenPanel();
      return;
    }
    const cases = result.cases.map(c => {
      if (c.status === 'passed')
        return `<li>“${esc(c.name)}” — <b>giữ nguyên</b>, tiền không đổi.</li>`;
      if (c.status === 'error')
        return `<li>“${esc(c.name)}” — <b>chạy lỗi</b>: ${esc(c.error || '')}</li>`;
      return `<li>“${esc(c.name)}” — <b>đã đổi</b>:<ul>${
        c.diffs.map(d => `<li>${esc(d.text)}</li>`).join('')}</ul></li>`;
    }).join('');
    resultBox.innerHTML = `<div class="${result.passed
        ? 'promo-success' : 'promo-warning'}" role="status">
      <p><strong>${esc(result.summary)}</strong></p>
      <ul>${cases}</ul></div>`;
  } catch (e) {
    resultBox.innerHTML = `<div class="promo-error" role="alert">
      ${e.status === 401 && !authToken()
        ? 'Hãy bấm “Dùng thử ngay” hoặc đăng nhập ở góc trên trước.'
        : esc(e.message || 'Chưa thực hiện được, hãy thử lại.')}</div>`;
  } finally {
    if (btnCapture) btnCapture.disabled = false;
    if (btnRun) btnRun.disabled = false;
  }
}

/** Open the saved wizard graph directly on the canvas (preview graph). */
export function openPreviewGraphOnCanvas() {
  if (!lastPreview?.graph) return;
  closePromoWizard();
  switchTab('workflow');
  S.graph = lastPreview.graph;
  S.templateType = 'pricing';
  S.currentDescription = 'Tạo bằng wizard khuyến mãi: ' + lastPreview.summary + '.';
  S.lastSavedWorkflow = null;
  S.selectedNodeId = 'promo'; S.selectedEdgeIdx = -1;
  S.simResult = null; S.undoStack = [];
  S.canvasDirty = true; // nháp khuyến mãi trên canvas, chưa lưu
  $('wfName').value = lastPreview.name;
  $('publishInfo').hidden = true;
  renderSimPanel(); refreshWorkflow(); fitToView();
  toast('Đây là quy trình 3 bước của khuyến mãi. Chạy thử ở cột phải, rồi Lưu nháp/Xuất bản.');
}

export function initPromoWizard() {
  $('promoTier').innerHTML = TIERS.map(([v, label]) =>
    `<option value="${v}">${label}</option>`).join('');
  $('promoSampleTier').innerHTML = SAMPLE_TIERS.map(([v, label]) =>
    `<option value="${v}">${label}</option>`).join('');
  document.querySelectorAll('input[name="promoMode"]').forEach(r =>
    r.addEventListener('change', () => { syncModeUi(); schedulePreview(); }));
  ['promoName', 'promoValue', 'promoMin', 'promoCoupon', 'promoTier', 'promoSampleTier']
    .forEach(id => $(id).addEventListener('input', schedulePreview));
  // Khuyến mãi chỉ cho một hạng thì khách mẫu tự theo hạng đó, tránh
  // chạy thử ra "không giảm" chỉ vì khách mẫu Thường không thuộc hạng.
  $('promoTier').addEventListener('change', () => {
    if ($('promoTier').value) $('promoSampleTier').value = $('promoTier').value;
    schedulePreview();
  });
  $('promoClose').addEventListener('click', closePromoWizard);
  $('promoPreviewBtn').addEventListener('click', runPreview);
  $('promoSaveDraft').addEventListener('click', () => savePromo('draft'));
  $('promoPublish').addEventListener('click', () => savePromo('published'));
  $('promoOpenCanvas').addEventListener('click', openPreviewGraphOnCanvas);
  syncModeUi();
}
