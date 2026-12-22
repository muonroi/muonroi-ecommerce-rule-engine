/* Muonroi Studio — Try-it panels: pricing, generic, automation, campaign.
   Split from the former wwwroot/studio.js; user-facing strings stay Vietnamese. */
import { S } from './state.js';
import { api, apiHeaders, client, currentTenantId } from './api.js';
import { ensureNodesVisible, highlightNode, renderWizard, syncNodeStates } from './workflow-editor.js';
import { cart, entityFields, fieldHtml, optionLabel, selectInput, validateClient } from './workflow-utils.js';
import { icon } from './icons.js';
import { decisionTraceHtml } from './decision-trace.js';
import { switchTab } from './main.js';
import { loadOutbox, loadRuns } from './runs-logs.js';
import { $, confirmDialog, debounce, esc, money, toast } from './util.js';

/* ───────────────────────── Simulation panels ───────────────────────── */
export function cartPayload() {
  return {
    tenantId: cart.tenantId,
    customer: {id:'studio-customer', name: cart.customerName, tier: cart.tier,
      loyaltyYears: Number(cart.loyaltyYears), isFirstOrder:false,
      ordersLastHour:0, failedPayments24h:0, couponUses24h:0},
    items: [{sku:'AO-KHOAC-DA', name:'Áo khoác dạ nữ', category:'fashion',
      unitPrice:Number(cart.unitPrice), quantity:Number(cart.quantity), stock:Number(cart.stock)}],
    couponCode: cart.coupon || null, region: cart.region, country:'VN',
    isCampaignPeriod:false, paymentMethod:'card'
  };
}

export function renderSimPanel() {
  if (S.templateType === 'pricing') renderPricingSim();
  else if (S.templateType === 'campaign') renderCampaignSim();
  else renderGenericSim();
}

export function renderPricingSim() {
  $('simTitle').textContent = 'Giỏ hàng mẫu & kết quả';
  const r = S.simResult?.result, b = S.simResult?.baseline;
  $('simBody').innerHTML = `
    <div class="toolbar-group">
      <button class="chip" data-cart-preset="vip">VIP + nhập coupon WELCOME10</button>
      <button class="chip" data-cart-preset="standard">Khách thường</button>
      <button class="chip" data-cart-preset="stock">Hết hàng</button>
    </div>
    ${couponPresetHint()}
    ${fieldHtml('Shop', selectInput('__tenant', cart.tenantId, [['default','Muonroi Store'],['fashion-shop','Fashion Shop']]))}
    ${fieldHtml('Hạng khách', selectInput('__tier', cart.tier, [['standard','Thường'],['silver','Bạc'],['gold','Vàng'],['vip','VIP']]))}
    ${fieldHtml('Số năm gắn bó của khách mẫu', `<input data-cart="loyaltyYears" type="number" min="0" value="${cart.loyaltyYears}"/>`,
      'Đầu vào của giảm thân thiết: từ 2 năm giảm 2%, từ 5 năm giảm 5%. Mẫu VIP đặt sẵn 6 năm — sửa tại đây nếu muốn xem khách mới.')}
    <div style="display:grid;grid-template-columns:1fr 1fr;gap:10px">
      <div>${fieldHtml('Đơn giá (₫)', `<input data-cart="unitPrice" type="number" value="${cart.unitPrice}"/>`)}</div>
      <div>${fieldHtml('Số lượng', `<input data-cart="quantity" type="number" value="${cart.quantity}"/>`)}</div>
      <div>${fieldHtml('Tồn kho', `<input data-cart="stock" type="number" value="${cart.stock}"/>`)}</div>
      <div>${fieldHtml('Coupon (tuỳ chọn)', `<input data-cart="coupon" value="${esc(cart.coupon)}" placeholder="Để trống = không áp"/>`,
        'Chỉ áp khi bạn nhập mã, ví dụ WELCOME10. Để trống là không áp coupon nào.')}</div>
    </div>
    ${fieldHtml('Khu vực giao', selectInput('__region', cart.region,
      [['VN-HCM','TP.HCM'],['VN-HN','Hà Nội'],['VN-OTHER','Tỉnh khác'],['INTL','Quốc tế']]))}
    <div class="toolbar-group">
      <button class="btn primary" id="simRun">${icon('play', 15)} Chạy thử</button>
      <button class="btn secondary" id="simPdf">${icon('download', 15)} Tải PDF kết quả</button>
    </div>
    <div id="simResult">${r ? pricingResultHtml(r, b) : '<p class="muted">Đang tính…</p>'}</div>`;
  $('simBody').querySelectorAll('[data-cart]').forEach(el =>
    el.addEventListener('input', () => { cart[el.dataset.cart] = el.value; scheduleSimulate(); }));
  $('simBody').querySelectorAll('select[data-config^="__"]').forEach(el =>
    el.addEventListener('change', () => {
      const key = {__tenant:'tenantId', __tier:'tier', __region:'region'}[el.dataset.config];
      cart[key] = el.value; scheduleSimulate();
    }));
  $('simBody').querySelectorAll('[data-cart-preset]').forEach(btn =>
    btn.addEventListener('click', () => {
      if (btn.dataset.cartPreset === 'vip') Object.assign(cart, {tier:'vip', unitPrice:600000, quantity:1, stock:5, coupon:'WELCOME10', loyaltyYears:6});
      if (btn.dataset.cartPreset === 'standard') Object.assign(cart, {tier:'standard', unitPrice:600000, quantity:1, stock:5, coupon:'', loyaltyYears:0});
      if (btn.dataset.cartPreset === 'stock') Object.assign(cart, {tier:'standard', unitPrice:300000, quantity:2, stock:1, coupon:''});
      renderPricingSim(); scheduleSimulate();
    }));
  $('simRun').addEventListener('click', () => runPricingSim(true));
  $('simPdf').addEventListener('click', downloadSimPdf);
}

/* Preset VIP nhập mã WELCOME10 chỉ giảm thật khi quy trình chấp nhận
   coupon: graph wizard khuyến mãi (một khoản cộng thêm) vẫn xét mã của
   shop như đơn thật; quy trình tính giá tự dựng chưa có bước Coupon
   thì mã không được áp — nói rõ ngay tại preset, không để kết quả tự
   mâu thuẫn (blind vòng 8). */
function couponPresetHint() {
  const nodes = S.graph?.nodes || [];
  const isWizard = S.graph?.metadata?.source === 'promotion-wizard';
  if (isWizard)
    return `<p class="hint">Đây là graph khuyến mãi của wizard: mã coupon
      khách nhập (vd WELCOME10) vẫn được xét như đơn thật đang chạy,
      cộng thêm khoản khuyến mãi này.</p>`;
  if (!nodes.some(n => n.type === 'coupon'))
    return `<p class="hint">Quy trình hiện tại chưa có bước <b>Coupon</b>
      nên mã WELCOME10 của preset VIP sẽ <b>không được áp</b> trong lượt
      chạy thử này. Thêm bước Coupon (chấp nhận mã WELCOME10) nếu muốn
      quy trình dùng mã giảm giá.</p>`;
  return '';
}

export function pricingResultHtml(r, b) {
  const decisionLabel = {approve:'Duyệt tự động', review:'Cần duyệt tay', reject:'Từ chối'}[r.decision] || r.decision;
  const max = Math.max(r.subtotal, 1);
  const couponLabel = r.couponStatus === 'applied'
    ? `Coupon ${esc(r.couponCode || '')} (bạn đã nhập)` : 'Coupon (không áp)';
  /* Full reconciling breakdown from the API: every stacked discount with
     its amount, coupon opt-in state, shipping, tax base — plus rules that
     did NOT apply, with the reason (e.g. 400.000đ < ngưỡng 500.000đ). */
  const lines = r.breakdown || [];
  const lineRow = l => `<tr class="${l.applied ? '' : 'price-not-applied'}">
      <td>${esc(l.label)}${l.applied ? '' : ' <span class="muted">(không áp dụng)</span>'}
        <div class="hint">${esc(l.note || '')}</div></td>
      <td class="num">${l.applied ? money(l.amount) : '—'}</td></tr>`;
  const appliedLines = lines.filter(l => l.applied);
  const notAppliedLines = lines.filter(l => !l.applied);
  const breakdownHtml = lines.length ? `
    <h3>Vì sao ra số này?</h3>
    <table class="price-breakdown"><tbody>${appliedLines.map(lineRow).join('')}</tbody></table>
    ${notAppliedLines.length ? `<h4>Quy tắc không áp dụng cho đơn này</h4>
    <table class="price-breakdown"><tbody>${notAppliedLines.map(lineRow).join('')}</tbody></table>` : ''}
    ${r.decisionExplanation ? `<p class="decision-note"><strong>${esc(decisionLabel)}:</strong> ${esc(r.decisionExplanation)}</p>` : ''}`
    : `<h3>Vì sao ra số này?</h3>
    <ul>${(S.simResult.explanations || []).map(e => `<li>${esc(e)}</li>`).join('') || '<li>Không có ưu đãi nào được áp dụng.</li>'}</ul>`;
  const bar = (label, value, cls) => `<div class="wf-row"><span>${label}</span>
    <div class="wf-bar"><div class="wf-fill ${cls || ''}" style="width:${Math.min(100, Math.abs(value) / max * 100)}%"></div></div>
    <span class="num">${money(value)}</span></div>`;
  /* Cộng dồn giảm: từ 2 khoản giảm trở lên thì nói rõ đang cộng dồn và
     liệt kê từng khoản ngay trên đầu kết quả, không để người dùng tự
     đoán vì sao tổng giảm lớn hơn khoản họ vừa đặt. */
  const discountLines = lines.filter(l => l.applied && l.amount < 0 &&
    (l.kind === 'discount' || l.kind === 'coupon'));
  const stackingHtml = discountLines.length > 1 ? `
    <div class="promo-warning" role="alert">
      <strong>Đang cộng dồn các khoản giảm khác nhau</strong> — tổng giảm
      <strong>${money(-discountLines.reduce((sum, l) => sum + l.amount, 0))}</strong> gồm:
      <ul>${discountLines.map(l =>
        `<li>${esc(l.label)}: −${money(-l.amount)}</li>`).join('')}</ul>
      Đây là các ưu đãi đang có của shop (hạng khách, bảng quyết định, thân thiết,
      coupon khách đã nhập, giảm tùy chỉnh) cộng lại, không phải một khoản duy nhất.
    </div>` : '';
  return `<div class="result-big decision-${esc(r.decision)}">${decisionLabel}</div>
    ${stackingHtml}
    <p>Tổng cộng <strong>${money(r.grandTotal)}</strong>
    ${b ? `· so với giá gốc của shop trước các bước trên canvas <strong>${S.simResult.deltaVsBaseline <= 0 ? 'giảm' : 'tăng'} ${money(Math.abs(S.simResult.deltaVsBaseline))}</strong>` : ''}</p>
    <div class="waterfall">
      ${bar('Tạm tính', r.subtotal)}
      ${bar('Giảm giá', -r.discountAmount, 'negative')}
      ${bar(couponLabel, -r.couponDiscountAmount, 'negative')}
      ${bar('Vận chuyển', r.shippingFee)}
      ${bar(`Thuế (${Math.round((r.taxRate || 0) * 10000) / 100}%)`, r.taxAmount)}
      ${bar('Tổng cộng', r.grandTotal, 'total')}
    </div>
    ${breakdownHtml}
    ${decisionTraceHtml(r.decisionTrace || S.simResult?.decisionTrace)}`;
}

export async function runPricingSim(animate) {
  if (validateClient().some(i => i.level === 'error')) {
    const el = $('simResult');
    if (el && !S.simResult)
      el.innerHTML = '<p class="muted">Quy trình còn lỗi ở phần kiểm tra phía trên — sửa xong kết quả sẽ hiện tại đây.</p>';
    return;
  }
  try {
    S.simResult = await api('/api/studio/workflows/simulate', {
      method:'POST', body: JSON.stringify({graph: S.graph, request: cartPayload()})});
    syncNodeStates(); renderWizard(); ensureNodesVisible();
    const el = $('simResult');
    if (el) el.innerHTML = pricingResultHtml(S.simResult.result, S.simResult.baseline);
    if (animate) await animateNodes(S.simResult.executionOrder);
  } catch (e) {
    if (e.data?.errors) {
      $('wfValidation').innerHTML = e.data.errors.map(i =>
        `<div class="issue error">${icon('ban', 15)} ${esc(i.message)}</div>`).join('');
    } else {
      toast('Không chạy thử được: ' + e.message);
      const el = $('simResult');
      if (el && !S.simResult) el.innerHTML = '<p class="muted">Chưa tính được kết quả. Hãy thử lại sau ít phút.</p>';
    }
  }
}

export async function animateNodes(order) {
  for (const id of order || []) {
    highlightNode(id);
    await new Promise(r => setTimeout(r, 420));
  }
  highlightNode(null);
  toast('Chạy thử xong — xem giải thích ở cột kết quả.');
}

export async function downloadSimPdf() {
  const type = S.simResult?.pdfDocumentType || 'invoice';
  const path = {invoice:'/api/pdf/invoice', quotation:'/api/pdf/quotation',
    'decision-report':'/api/pdf/decision-report'}[type] || '/api/pdf/invoice';
  const res = await fetch(path, {method:'POST', headers: apiHeaders(), body: JSON.stringify(cartPayload())});
  if (!res.ok) { toast('Không tạo được PDF.'); return; }
  const blob = await res.blob();
  const a = document.createElement('a');
  a.href = URL.createObjectURL(blob); a.download = type + '.pdf'; a.click();
  URL.revokeObjectURL(a.href);
  toast('Đã tải PDF kết quả.');
}

export function triggerConfig() {
  return S.graph.nodes.find(n => n.type === 'trigger')?.config || {};
}
export function factsFromRows() {
  const record = {};
  for (const row of S.sampleFacts) {
    const key = row.key.trim();
    if (!key) continue;
    const raw = String(row.value ?? '').trim();
    record[key] = raw !== '' && !Number.isNaN(Number(raw)) ? Number(raw)
      : raw === 'true' ? true : raw === 'false' ? false : row.value;
  }
  return record;
}
export function factsFormHtml() {
  return `<p class="muted">Dữ liệu mẫu để chạy thử — mỗi dòng một thông tin (tên + giá trị),
    không cần viết JSON. Đây cũng là dữ liệu webhook/schedule sẽ nhận khi chạy thật.</p>
    ${S.sampleFacts.map((row, i) => `<div class="fact-row">
      <input data-fact-key="${i}" value="${esc(row.key)}" placeholder="Tên (vd total)" aria-label="Tên dữ liệu"/>
      <input data-fact-value="${i}" value="${esc(row.value)}" placeholder="Giá trị (vd 250)" aria-label="Giá trị"/>
      <button class="btn secondary small" data-fact-del="${i}" aria-label="Xoá dòng">${icon('x', 15)}</button>
    </div>`).join('')}
    <button class="btn secondary small" id="factAdd">＋ Thêm dòng dữ liệu</button>`;
}
export function wireFactsForm() {
  $('simBody').querySelectorAll('[data-fact-key]').forEach(el =>
    el.addEventListener('input', () => { S.sampleFacts[Number(el.dataset.factKey)].key = el.value; }));
  $('simBody').querySelectorAll('[data-fact-value]').forEach(el =>
    el.addEventListener('input', () => { S.sampleFacts[Number(el.dataset.factValue)].value = el.value; }));
  $('simBody').querySelectorAll('[data-fact-del]').forEach(el =>
    el.addEventListener('click', () => {
      S.sampleFacts.splice(Number(el.dataset.factDel), 1);
      renderSimPanel();
    }));
  $('factAdd')?.addEventListener('click', () => {
    S.sampleFacts.push({key:'', value:''});
    renderSimPanel();
  });
}
export async function runManualReal() {
  if (!await confirmDialog({title: 'Chạy thật ngay với dữ liệu mẫu?',
    message: 'Các bước hành động (gọi API, tạo coupon, thông báo) sẽ thực thi thật và được ghi vào Lịch sử chạy.',
    confirmLabel: 'Chạy thật'})) return;
  try {
    const result = await client().runManual({
      tenantId: currentTenantId(), name: $('wfName').value.trim() || 'Quy trình của tôi',
      workflowId: S.lastSavedWorkflow?.id ?? null, graph: S.graph, record: factsFromRows()});
    S.genericResult = {rejected: result.rejected, rejectMessage: result.rejectMessage,
      record: result.record, trace: result.trace};
    const el = $('genericResult');
    if (el) el.innerHTML = genericResultHtml();
    toast(result.status === 'success' ? 'Chạy thật xong. Xem chi tiết ở Lịch sử chạy.'
      : result.status === 'partial' ? 'Chạy xong nhưng có bước lỗi — xem Lịch sử chạy.'
      : 'Chạy thật bị lỗi/chặn — xem Lịch sử chạy để biết bước nào.');
    await animateNodes((result.trace || []).filter(t => t.status !== 'skipped').map(t => t.nodeId));
    switchTab('runs', {skipDirtyConfirm: true});
    await loadRuns(result.runId);
  } catch (e) { toast('Không chạy thật được: ' + e.message); }
}
export function renderGenericSim() {
  if (S.templateType !== 'crud') return renderAutomationSim();
  $('simTitle').textContent = 'Chạy thử quy tắc';
  const t = triggerConfig();
  const entity = t.entity || 'products';
  const fields = entityFields(entity);
  const sample = {products:{name:'Áo thun nữ', sku:'AO-THUN-NU', price:180000, stock:10, category:'fashion'},
    customers:{name:'Khách mẫu', email:'khach@example.com', tier:'standard', totalSpent:240000, lastOrderDays:5},
    orders:{customerName:'Khách mẫu', total:600000, quantity:1, status:'new'},
    promotions:{code:'MOI10', discountPercent:10, active:true}}[entity] || {};
  $('simBody').innerHTML = `
    <p class="muted">Nhập dữ liệu mẫu rồi bấm chạy thử. Đây là chạy khô — chưa lưu gì cả.
    Khi bạn <b>Xuất bản</b>, quy tắc sẽ áp dụng thật ở mục Dữ liệu của tôi.</p>
    ${fields.map(f => fieldHtml(f.label,
      f.type === 'select'
        ? `<select data-sample="${f.name}">${(f.options || []).map(o =>
            `<option value="${esc(o)}" ${String(sample[f.name]) === o ? 'selected' : ''}>${esc(optionLabel(o))}</option>`).join('')}</select>`
        : f.type === 'bool'
          ? `<select data-sample="${f.name}"><option value="true" ${sample[f.name] ? 'selected' : ''}>Đang bật</option><option value="false" ${sample[f.name] ? '' : 'selected'}>Đang tắt</option></select>`
          : `<input data-sample="${f.name}" type="${f.type === 'number' ? 'number' : 'text'}" value="${esc(sample[f.name] ?? '')}"/>`
    )).join('')}
    <button class="btn primary" id="genericRun">${icon('play', 15)} Chạy thử quy tắc</button>
    <div id="genericResult">${S.genericResult ? genericResultHtml() : ''}</div>`;
  $('genericRun').addEventListener('click', async () => {
    const record = {};
    $('simBody').querySelectorAll('[data-sample]').forEach(el => {
      record[el.dataset.sample] = el.type === 'number' ? Number(el.value)
        : el.value === 'true' ? true : el.value === 'false' && el.tagName === 'SELECT' ? false : el.value;
    });
    try {
      S.genericResult = await client().simulate(
        {graph: S.graph, tenantId: currentTenantId(), entity, operation: t.operation || 'Create', record});
      $('genericResult').innerHTML = genericResultHtml(); ensureNodesVisible();
      await animateNodes(S.genericResult.trace.map(x => x.nodeId));
    } catch (e) { toast('Không chạy thử được: ' + e.message); }
  });
}
export function renderAutomationSim() {
  $('simTitle').textContent = 'Chạy thử & chạy thật';
  $('simBody').innerHTML = `
    ${factsFormHtml()}
    <div class="toolbar-group" style="margin-top:12px">
      <button class="btn primary" id="genericRun">${icon('play', 15)} Chạy thử (khô)</button>
      <button class="btn" id="manualRunBtn">${icon('send', 15)} Chạy thật ngay</button>
    </div>
    <p class="muted">Chạy thử không gọi API thật và không lưu gì. Chạy thật thực thi mọi bước
      và ghi lại ở mục <b>Lịch sử chạy</b>.</p>
    <div id="genericResult">${S.genericResult ? genericResultHtml() : ''}</div>`;
  wireFactsForm();
  $('genericRun').addEventListener('click', async () => {
    try {
      S.genericResult = await client().simulate(
        {graph: S.graph, tenantId: currentTenantId(), entity:'automation',
          operation:'Simulate', record: factsFromRows()});
      $('genericResult').innerHTML = genericResultHtml(); ensureNodesVisible();
      await animateNodes(S.genericResult.trace.filter(t => t.status !== 'skipped').map(t => t.nodeId));
    } catch (e) { toast('Không chạy thử được: ' + e.message); }
  });
  $('manualRunBtn').addEventListener('click', runManualReal);
}
function factValueHtml(value, key) {
  if (value === null || value === undefined || value === '') return '<span class="muted">(trống)</span>';
  if (typeof value === 'boolean')
    return key === 'active' ? (value ? 'Đang bật' : 'Đang tắt') : (value ? 'Đúng' : 'Sai');
  if (typeof value === 'string' && ['status', 'tier', 'category'].includes(key))
    return esc(optionLabel(value));
  if (typeof value === 'number') return esc(value.toLocaleString('vi-VN'));
  if (typeof value === 'object') return esc(JSON.stringify(value));
  return esc(value);
}
export function genericResultHtml() {
  const r = S.genericResult;
  const record = r.record || {};
  const pdfUrl = record.pdfDownloadUrl
    || (r.trace || []).map(t => t.output?.pdfDownloadUrl).find(Boolean);
  const entries = Object.entries(record);
  return `${r.rejected
      ? `<div class="issue error" style="background:#fde8e8;border-radius:10px;padding:11px">${icon('ban', 15)} <strong>Bị chặn:</strong> ${esc(r.rejectMessage)}</div>`
      : `<div class="issue" style="background:#e9f7ee;border-radius:10px;padding:11px">${icon('checkCircle', 15)} <strong>Được lưu.</strong> Dữ liệu sau quy tắc ở bảng bên dưới.</div>`}
    ${pdfUrl ? `<p><a class="btn primary" href="${esc(pdfUrl)}" download>${icon('download', 15)} Tải PDF đã tạo</a></p>` : ''}
    ${entries.length ? `<h3>Dữ liệu sau quy tắc</h3>
      <dl class="result-kv">${entries.map(([key, value]) =>
        `<div class="result-kv-row"><dt>${esc(key)}</dt><dd>${key === 'pdfDownloadUrl' && value
          ? `<a href="${esc(value)}" download>Tải file PDF</a>` : factValueHtml(value, key)}</dd></div>`).join('')}</dl>` : ''}
    <ul class="trace">${(r.trace || []).map(t =>
      `<li class="${t.status === 'skipped' ? 'skipped' : t.status === 'error' || !t.isSuccess ? 'bad' : 'ok'}">
        <strong>${icon(t.status === 'skipped' ? 'skip' : t.status === 'error' ? 'ban' : 'checkCircle', 15)} ${esc(t.label)}:</strong>
        ${esc(t.effectText)}${t.durationMs ? ` <span class="muted">(${Math.round(t.durationMs)} ms)</span>` : ''}</li>`).join('')}</ul>
    <details class="json-details"><summary>Nâng cao: dữ liệu JSON</summary>
      <pre class="json-pre">${esc(JSON.stringify(r.record, null, 2))}</pre></details>`;
}

export function renderCampaignSim() {
  $('simTitle').textContent = 'Campaign: chạy thử & chạy thật';
  const r = S.campaignResult;
  $('simBody').innerHTML = `
    <p class="muted">Chạy thử sẽ đếm khách khớp nhóm, ước tính chi phí và xem trước coupon.
    Chạy thật sẽ tạo coupon và gửi thông báo: shop đã có khoá Gmail (SMTP) ở mục
    <b>Kết nối &amp; khoá</b> thì <b>gửi email thật</b> cho từng khách khớp, chưa có khoá
    thì ghi vào <b>Hộp thư đi</b>.</p>
    <div class="toolbar-group">
      <button class="btn primary" id="campaignSimBtn">${icon('play', 15)} Chạy thử campaign</button>
      <button class="btn" id="campaignRunBtn">${icon('send', 15)} Chạy campaign</button>
    </div>
    <div id="campaignResult">${r ? campaignResultHtml() : '<p class="muted">Chưa chạy thử.</p>'}</div>`;
  $('campaignSimBtn').addEventListener('click', async () => {
    try {
      S.campaignResult = await api('/api/studio/campaigns/simulate', {method:'POST',
        body: JSON.stringify({graph: S.graph, tenantId: currentTenantId()})});
      $('campaignResult').innerHTML = campaignResultHtml();
      toast(`Có ${S.campaignResult.matchedCount} khách khớp nhóm.`);
    } catch (e) { toast('Không chạy thử được: ' + e.message); }
  });
  $('campaignRunBtn').addEventListener('click', async () => {
    if (!await confirmDialog({title: 'Chạy campaign thật?',
        message: 'Coupon sẽ được tạo; nếu shop đã có khoá kênh thông báo ở Kết nối & khoá, thông báo sẽ GỬI THẬT ' +
          'cho từng khách khớp nhóm. Chưa có khoá thì chỉ ghi vào hộp thư đi.',
        confirmLabel: 'Chạy campaign'})) return;
    try {
      S.campaignResult = await api('/api/studio/campaigns/run', {method:'POST',
        body: JSON.stringify({graph: S.graph, tenantId: currentTenantId()})});
      $('campaignResult').innerHTML = campaignResultHtml();
      toast(`Campaign xong: ${S.campaignResult.matchedCount} khách, coupon ${S.campaignResult.couponCode}` +
        `${S.campaignResult.sentReal ? `, đã gửi thật ${S.campaignResult.sentReal} thông báo` : ', thông báo ghi hộp thư đi'}. Xem ở Lịch sử chạy.`, 6000);
      loadOutbox();
      if (S.campaignResult.runId) { switchTab('runs', {skipDirtyConfirm: true}); loadRuns(S.campaignResult.runId); }
    } catch (e) { toast('Không chạy được campaign: ' + e.message); }
  });
}
export function campaignResultHtml() {
  const r = S.campaignResult;
  return `<div class="result-big">${r.matchedCount} khách khớp nhóm</div>
    <p>Coupon <strong>${esc(r.couponCodePreview || r.couponCode)}</strong> giảm ${r.discountPercent}% ·
    chi phí ước tính <strong>${money(r.estimatedCost)}</strong>
    ${r.sentReal ? `· đã gửi thật ${r.sentReal} thông báo` : ''}
    ${r.outboxCreated != null ? `· ${r.outboxCreated} bản ghi ở hộp thư đi` : ''}</p>
    ${r.matched ? `<div class="table-wrap"><table><tr><th>Khách</th><th>Hạng</th><th class="num">Đã chi</th></tr>
      ${r.matched.map(m => `<tr><td>${esc(m.name)}<br/><span class="muted">${esc(m.email)}</span></td>
        <td>${esc(optionLabel(m.tier))}</td><td class="num">${money(m.totalSpent)}</td></tr>`).join('')}</table></div>` : ''}
    <p class="muted">${esc(r.note || '')}</p>
    ${r.trace ? `<ul class="trace">${r.trace.map(t =>
      `<li class="${t.isSuccess ? 'ok' : 'bad'}"><strong>${esc(t.label)}:</strong> ${esc(t.effectText)}</li>`).join('')}</ul>` : ''}`;
}

export const scheduleSimulate = debounce(() => {
  if (S.templateType === 'pricing') runPricingSim(false);
}, 450);
