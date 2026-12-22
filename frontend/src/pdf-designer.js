/* Muonroi Studio — PDF report designer (bands, fields, properties, preview).
   Split from the former wwwroot/studio.js; user-facing strings stay Vietnamese. */
import { S } from './state.js';
import { apiHeaders, client, handleApiKeyError, currentTenantId } from './api.js';
import { cart, fieldHtml, selectInput, uid } from './workflow-utils.js';
import { icon } from './icons.js';
import { $, debounce, esc, toast } from './util.js';

/* ───────────────────────── PDF Designer ───────────────────────── */
export const FIELD_GROUPS = [
  ['Shop', [['shop.name','Tên shop'],['shop.tenantId','Mã shop']]],
  ['Khách hàng', [['customer.name','Tên khách'],['customer.id','Mã khách'],['customer.tier','Hạng khách']]],
  ['Đơn hàng', [['order.subtotal','Tạm tính'],['order.discount','Giảm giá'],['order.coupon','Coupon'],
    ['order.shipping','Vận chuyển'],['order.tax','Thuế'],['order.total','Tổng cộng'],
    ['order.decision','Quyết định'],['order.riskScore','Điểm rủi ro'],['order.couponCode','Mã coupon'],
    ['order.region','Khu vực'],['order.country','Quốc gia'],['order.date','Ngày']]]
];
export const TOOLBOX = [
  ['label','tag','Nhãn chữ','Chữ cố định hoặc kèm biến'],
  ['field','link','Trường dữ liệu','Gắn với dữ liệu đơn hàng'],
  ['heading','type','Tiêu đề','Chữ lớn, đậm'],
  ['brandHeader','store','Tên shop','Tên shop nổi bật'],
  ['imagePlaceholder','image','Logo (khung chờ)','Khung logo/thương hiệu'],
  ['itemsTable','list','Bảng mặt hàng','Danh sách mặt hàng'],
  ['discountLines','percent','Dòng giảm giá','Giảm giá + coupon'],
  ['totals','calculator','Tổng tiền','Tạm tính đến tổng cộng'],
  ['conditionalBadge','star','Nhãn điều kiện','Chỉ hiện khi VIP/cần duyệt/có coupon'],
  ['note','note','Ghi chú','Lời cảm ơn, lưu ý'],
  ['terms','text','Điều khoản','Điều khoản đổi trả…'],
  ['qrPlaceholder','qrCode','Mã QR thanh toán','QR thật, quét được, gắn dữ liệu đơn'],
  ['qrCode','qrCode','Mã QR','QR thật từ nội dung/biến bạn nhập'],
  ['barcode','barcode','Mã vạch Code 128','Mã vạch thật từ mã khách/mã đơn'], 
  ['signature','note','Chữ ký','Dòng ký tên'],
  ['line','minus','Đường kẻ','Đường phân cách'],
  ['spacer','minus','Giãn cách','Giãn cách dọc'],
  ['pageInfo','file','Thông tin trang','Số trang / ngày']
];
export const BAND_LABELS = {reportHeader:'Đầu báo cáo · Report Header', pageHeader:'Đầu trang · Page Header',
  detail:'Chi tiết · Detail', reportFooter:'Cuối báo cáo · Report Footer', pageFooter:'Cuối trang · Page Footer'};

export function allControls() {
  return (S.pdfTemplate?.bands || []).flatMap(b => b.controls.map(c => ({band: b, control: c})));
}
export function findControl(id) { return allControls().find(x => x.control.id === id); }

export function renderFieldList() {
  $('fieldList').innerHTML = FIELD_GROUPS.map(([group, fields]) =>
    `<div class="field-group">${esc(group)}</div>` + fields.map(([name, label]) =>
      `<button class="field-item" draggable="true" data-field-drag="${name}"
        title="Kéo vào một vùng của mẫu, hoặc bấm để thêm vào cuối báo cáo">
        ${esc(label)} <code>{{${esc(name)}}}</code></button>`).join('')
  ).join('');
  $('pdfToolbox').innerHTML = TOOLBOX.map(([type, iconName, label, desc]) =>
    `<button class="palette-item" draggable="true" data-tool-drag="${type}" title="${esc(desc)}">
      <span aria-hidden="true">${icon(iconName, 19)}</span>
      <span>${esc(label)}<span class="desc">${esc(desc)}</span></span></button>`).join('');
  document.querySelectorAll('[data-field-drag]').forEach(el => {
    el.addEventListener('dragstart', e => e.dataTransfer.setData('text/pdf-field', el.dataset.fieldDrag));
    el.addEventListener('click', () => addPdfControl('field', 'reportFooter', `{{${el.dataset.fieldDrag}}}`));
  });
  document.querySelectorAll('[data-tool-drag]').forEach(el => {
    el.addEventListener('dragstart', e => e.dataTransfer.setData('text/pdf-tool', el.dataset.toolDrag));
    el.addEventListener('click', () => addPdfControl(el.dataset.toolDrag,
      el.dataset.toolDrag === 'itemsTable' ? 'detail' : 'reportFooter'));
  });
}

export function defaultControlText(type) {
  return {label:'Nhãn mới', field:'{{order.total}}', heading:'TIÊU ĐỀ', brandHeader:'{{shop.name}}',
    imagePlaceholder:'{{shop.name}}', conditionalBadge:'Ưu đãi dành cho khách VIP',
    note:'Cảm ơn {{customer.name}} đã mua hàng!', terms:'Điều khoản: đổi trả trong 7 ngày.',
    qrPlaceholder:'Quét mã để thanh toán {{order.total}}',
    qrCode:'https://demo.muonroi.com/order/{{customer.id}}',
    barcode:'{{customer.id}}', signature:'Người bán ký tên',
    pageInfo:'Trang counter(page)/counter(pages)'}[type] || '';
}
export function addPdfControl(type, bandType, text) {
  const band = S.pdfTemplate.bands.find(b => b.type === bandType) || S.pdfTemplate.bands[0];
  const control = {id: uid('ctrl'), type, text: text ?? defaultControlText(type),
    condition: type === 'conditionalBadge' ? 'vip' : 'always',
    expression: type === 'field' ? (text || '{{order.total}}') : null,
    format: 'text', widthPercent: 100,
    style: {color:null, align: type === 'conditionalBadge' ? 'center' : 'left',
      fontSize: type === 'heading' ? 16 : type === 'brandHeader' ? 20 : 11,
      bold: ['heading','type','conditionalBadge'].includes(type),
      background: type === 'conditionalBadge' ? '#fff3cd' : null}};
  band.controls.push(control);
  S.selectedControlId = control.id;
  renderBands(); renderPdfProps(); schedulePdfPreview();
  toast('Đã thêm khối vào mẫu PDF.');
}

export function renderBands() {
  $('bands').innerHTML = S.pdfTemplate.bands.map(band => `
    <div class="band" data-band="${band.type}">
      <div class="band-title">${esc(BAND_LABELS[band.type] || band.label || band.type)}</div>
      ${band.controls.length ? band.controls.map(c => `
        <div class="control ${c.id === S.selectedControlId ? 'selected' : ''}" draggable="true"
          data-control="${c.id}" tabindex="0" role="button"
          aria-label="Khối ${esc(c.type)}: ${esc(c.text || '')}"
          style="width:${Math.min(100, Math.max(20, c.widthPercent || 100))}%">
          <span class="ctrl-text">
            <span class="ctrl-type">${esc(c.type)}${c.condition && c.condition !== 'always' ? ' · chỉ hiện: ' + esc(c.condition) : ''}</span><br/>
            <span style="font-size:${Math.min(22, c.style?.fontSize || 11)}px;${c.style?.bold ? 'font-weight:800;' : ''}
              ${c.style?.color ? 'color:' + esc(c.style.color) + ';' : ''}">${esc(c.text || '(khối dữ liệu)')}</span>
          </span>
          <button class="del" data-del-control="${c.id}" aria-label="Xoá khối">${icon('x', 15)}</button>
        </div>`).join('')
      : '<div class="band-empty">Kéo trường dữ liệu hoặc công cụ vào vùng này</div>'}
    </div>`).join('');
  $('pdfJson').value = JSON.stringify(S.pdfTemplate, null, 2);

  document.querySelectorAll('.band').forEach(bandEl => {
    bandEl.addEventListener('dragover', e => { e.preventDefault(); bandEl.classList.add('drag-over'); });
    bandEl.addEventListener('dragleave', () => bandEl.classList.remove('drag-over'));
    bandEl.addEventListener('drop', e => {
      e.preventDefault(); bandEl.classList.remove('drag-over');
      const field = e.dataTransfer.getData('text/pdf-field');
      const tool = e.dataTransfer.getData('text/pdf-tool');
      const moveId = e.dataTransfer.getData('text/pdf-control');
      if (field) addPdfControl('field', bandEl.dataset.band, `{{${field}}}`);
      else if (tool) addPdfControl(tool, bandEl.dataset.band);
      else if (moveId) moveControl(moveId, bandEl.dataset.band, null);
    });
  });
  document.querySelectorAll('[data-control]').forEach(el => {
    el.addEventListener('click', e => {
      if (e.target.closest('[data-del-control]')) return;
      S.selectedControlId = el.dataset.control;
      renderBands(); renderPdfProps();
    });
    el.addEventListener('dragstart', e => e.dataTransfer.setData('text/pdf-control', el.dataset.control));
    el.addEventListener('dragover', e => e.preventDefault());
    el.addEventListener('drop', e => {
      e.preventDefault(); e.stopPropagation();
      const moveId = e.dataTransfer.getData('text/pdf-control');
      if (moveId && moveId !== el.dataset.control) {
        const target = findControl(el.dataset.control);
        if (target) moveControl(moveId, target.band.type, el.dataset.control);
      }
    });
    el.addEventListener('keydown', e => {
      if (e.key === 'Delete') deleteControl(el.dataset.control);
      if (e.key === 'Enter') { S.selectedControlId = el.dataset.control; renderBands(); renderPdfProps(); }
    });
  });
  document.querySelectorAll('[data-del-control]').forEach(b =>
    b.addEventListener('click', e => { e.stopPropagation(); deleteControl(b.dataset.delControl); }));
}
export function moveControl(id, bandType, beforeId) {
  const found = findControl(id);
  if (!found) return;
  found.band.controls = found.band.controls.filter(c => c.id !== id);
  const targetBand = S.pdfTemplate.bands.find(b => b.type === bandType);
  const idx = beforeId ? targetBand.controls.findIndex(c => c.id === beforeId) : -1;
  if (idx >= 0) targetBand.controls.splice(idx, 0, found.control);
  else targetBand.controls.push(found.control);
  S.selectedControlId = id;
  renderBands(); renderPdfProps(); schedulePdfPreview();
}
export function deleteControl(id) {
  for (const band of S.pdfTemplate.bands)
    band.controls = band.controls.filter(c => c.id !== id);
  if (S.selectedControlId === id) S.selectedControlId = null;
  renderBands(); renderPdfProps(); schedulePdfPreview();
  toast('Đã xoá khối khỏi mẫu.');
}

export function renderPdfProps() {
  const found = findControl(S.selectedControlId);
  if (!found) {
    $('pdfProps').innerHTML = '<p class="muted">Bấm vào một khối trong mẫu để sửa tại đây. ' +
      'Kéo trường dữ liệu từ cột trái vào vùng bất kỳ.</p>';
    return;
  }
  const c = found.control;
  c.style ||= {align:'left', fontSize:11, bold:false};
  $('pdfProps').innerHTML = `
    <p><strong>${esc(c.type)}</strong> <span class="muted">trong vùng ${esc(BAND_LABELS[found.band.type] || found.band.type)}</span></p>
    ${fieldHtml('Nội dung / biểu thức',
      `<textarea id="propText" rows="3">${esc(c.text || '')}</textarea>`,
      c.type === 'barcode'
        ? 'Nội dung mã vạch (Code 128): chữ-số ASCII, ví dụ {{customer.id}}. Chèn biến bằng các chip bên dưới.'
        : (c.type === 'qrCode' || c.type === 'qrPlaceholder')
          ? 'Nội dung mã QR thật: chữ, link hoặc biến như {{order.total}}. Quét bằng điện thoại sẽ ra đúng nội dung này.'
          : 'Chèn biến bằng các chip bên dưới, ví dụ {{customer.name}} hoặc {{order.total}}.')}
    <div class="var-chips">${FIELD_GROUPS.flatMap(([, f]) => f).map(([name, label]) =>
      `<button class="var-chip" data-var="${name}" title="Chèn {{${name}}}">${esc(label)}</button>`).join('')}</div>
    ${fieldHtml('Chỉ hiện khi', selectInput('__condition', c.condition || 'always',
      [['always','Luôn hiện'],['vip','Khách VIP'],['requiresReview','Đơn cần duyệt'],
       ['couponApplied','Có coupon'],['approved','Đơn được duyệt'],['review','Đang duyệt tay'],['rejected','Đơn bị từ chối']]))}
    <div style="display:grid;grid-template-columns:1fr 1fr;gap:10px">
      <div>${fieldHtml('Cỡ chữ', `<input id="propFont" type="number" min="8" max="32" value="${c.style.fontSize || 11}"/>`)}</div>
      <div>${fieldHtml('Rộng (%)', `<input id="propWidth" type="number" min="10" max="100" value="${c.widthPercent || 100}"/>`)}</div>
      <div>${fieldHtml('Màu chữ', `<input id="propColor" type="color" value="${c.style.color || '#222222'}"/>`)}</div>
      <div>${fieldHtml('Màu nền', `<input id="propBg" type="color" value="${c.style.background || '#ffffff'}"/>`)}</div>
    </div>
    ${fieldHtml('Căn lề', selectInput('__align', c.style.align || 'left',
      [['left','Trái'],['center','Giữa'],['right','Phải']]))}
    <label class="inline"><input id="propBold" type="checkbox" ${c.style.bold ? 'checked' : ''}/> Chữ đậm</label>
    <div class="toolbar-group" style="margin-top:12px">
      <button class="btn secondary" id="propDelete">${icon('trash', 15)} Xoá khối</button>
    </div>`;
  const update = debounce(() => { renderBands(); schedulePdfPreview(); }, 80);
  $('propText').addEventListener('input', e => { c.text = e.target.value; c.expression = e.target.value; update(); });
  $('pdfProps').querySelectorAll('[data-var]').forEach(chip =>
    chip.addEventListener('click', () => {
      c.text = (c.text || '') + `{{${chip.dataset.var}}}`;
      renderPdfProps(); update();
    }));
  $('pdfProps').querySelector('[data-config="__condition"]').addEventListener('change', e => {
    c.condition = e.target.value; update();
  });
  $('pdfProps').querySelector('[data-config="__align"]').addEventListener('change', e => {
    c.style.align = e.target.value; update();
  });
  $('propFont').addEventListener('input', e => { c.style.fontSize = Number(e.target.value); update(); });
  $('propWidth').addEventListener('input', e => { c.widthPercent = Number(e.target.value); update(); });
  $('propColor').addEventListener('input', e => { c.style.color = e.target.value; update(); });
  $('propBg').addEventListener('input', e => { c.style.background = e.target.value; update(); });
  $('propBold').addEventListener('change', e => { c.style.bold = e.target.checked; update(); });
  $('propDelete').addEventListener('click', () => deleteControl(c.id));
}

export function pdfSampleRequest() {
  const mode = $('pdfSampleTier').value;
  return {
    tenantId: currentTenantId(),
    customer:{id:'studio-customer', name: cart.customerName,
      tier: mode === 'vip' ? 'vip' : 'standard', loyaltyYears: mode === 'vip' ? 6 : 0,
      isFirstOrder:false, ordersLastHour: mode === 'review' ? 12 : 0,
      failedPayments24h: mode === 'review' ? 4 : 0, couponUses24h: mode === 'review' ? 9 : 0},
    items:[{sku:'AO-KHOAC-DA', name:'Áo khoác dạ nữ', category:'fashion', unitPrice:600000, quantity:1, stock:5},
           {sku:'TUI-DA-NU', name:'Túi xách da nữ', category:'fashion', unitPrice:250000, quantity:2, stock:20}],
    couponCode: mode === 'vip' ? 'WELCOME10' : null,
    region:'VN-HCM', country:'VN', isCampaignPeriod:false, paymentMethod:'card'
  };
}
export function syncPdfPageSettings() {
  S.pdfTemplate.name = $('pdfName').value;
  S.pdfTemplate.page = {size: $('pdfPageSize').value, orientation: $('pdfOrientation').value,
    marginMm: Number($('pdfMargin').value) || 15};
}

export async function renderPdfPreview() {
  if (!S.pdfTemplate) return;
  syncPdfPageSettings();
  $('pdfPreviewStatus').textContent = 'Đang tạo PDF thật…';
  S.pdfPreviewAbort?.abort();
  S.pdfPreviewAbort = new AbortController();
  try {
    const res = await fetch('/api/studio/pdf-templates/preview', {method:'POST',
      signal: S.pdfPreviewAbort.signal,
      headers: apiHeaders(), body: JSON.stringify({template: S.pdfTemplate, request: pdfSampleRequest()})});
    if (!res.ok) throw new Error('Máy chủ trả lỗi ' + res.status);
    const blob = await res.blob();
    if (S.pdfBlobUrl) URL.revokeObjectURL(S.pdfBlobUrl);
    S.pdfBlobUrl = URL.createObjectURL(blob);
    $('pdfPreview').src = S.pdfBlobUrl;
    $('pdfPreviewStatus').textContent =
      `PDF thật từ Muonroi PDF Engine · ${res.headers.get('X-Pdf-Page-Count') || '?'} trang · ${Math.round(blob.size / 1024)} KB`;
  } catch (e) {
    if (e.name === 'AbortError') return;
    $('pdfPreviewStatus').textContent = 'Không tạo được PDF: ' + e.message;
  }
}
export const schedulePdfPreview = debounce(renderPdfPreview, 700);

/* Cùng chống race nhãn cũ như dropdown quy trình (P6-B): bản mẫu PDF
   vừa lưu/xuất bản hiện ngay, lượt tải cũ hơn không ghi đè nhãn mới. */
let pdfListSeq = 0;
export async function loadSavedPdfTemplates(justSaved = null) {
  const seq = ++pdfListSeq;
  const label = t => `${t.name} · v${t.version} · ${t.status === 'published' ? 'đã xuất bản' : 'nháp'}`;
  if (justSaved) {
    const select = $('pdfSaved');
    [...select.options]
      .filter(o => o.dataset.pdfName === justSaved.name &&
        String(o.value) !== String(justSaved.id))
      .forEach(o => o.remove());
    let option = [...select.options]
      .find(o => String(o.value) === String(justSaved.id));
    if (!option) {
      option = document.createElement('option');
      option.value = String(justSaved.id);
      select.appendChild(option);
    }
    option.dataset.pdfName = justSaved.name;
    option.textContent = label(justSaved);
    select.value = String(justSaved.id);
  }
  try {
    let list = await client().pdfTemplates.list();
    if (seq !== pdfListSeq) return;
    if (justSaved && !list.some(t => String(t.id) === String(justSaved.id) &&
        t.version === justSaved.version && t.status === justSaved.status))
      list = [justSaved, ...list.filter(t => t.name !== justSaved.name)];
    $('pdfSaved').innerHTML = '<option value="">— chọn để mở —</option>' +
      list.map(t => `<option value="${t.id}" data-pdf-name="${esc(t.name)}">${esc(label(t))}</option>`).join('');
    if (justSaved) $('pdfSaved').value = String(justSaved.id);
  } catch { /* optional */ }
}
export async function savePdfTemplate(status) {
  syncPdfPageSettings();
  try {
    const saved = await client().pdfTemplates.save({
      tenantId: currentTenantId(), name: $('pdfName').value.trim() || S.pdfTemplate.name, status, template: S.pdfTemplate});
    toast(status === 'published'
      ? `Đã xuất bản mẫu “${saved.name}” (phiên bản ${saved.version}).`
      : `Đã lưu nháp mẫu “${saved.name}” (phiên bản ${saved.version}).`);
    loadSavedPdfTemplates(saved);
  } catch (e) { handleApiKeyError(e, 'Không lưu được mẫu'); }
}

/* ── Hoá đơn master-detail / phiếu điền được / xuất Excel-Word ──────────
   Cùng một đơn mẫu nhiều nhóm hàng cho cả 4 nút, để tổng phụ từng nhóm
   (thời trang / điện tử / làm đẹp) hiện rõ trong mọi định dạng. */
export function orderDocumentRequest() {
  const req = pdfSampleRequest();
  req.items = [
    ...req.items,
    {sku:'TAI-NGHE-BT', name:'Tai nghe Bluetooth', category:'electronics', unitPrice:450000, quantity:1, stock:30},
    {sku:'SON-MOI-DO', name:'Son môi đỏ lì', category:'beauty', unitPrice:180000, quantity:2, stock:50}
  ];
  return req;
}

const ORDER_DOCUMENTS = {
  invoice: {path:'/api/studio/pdf-documents/invoice', fallback:'hoa-don.pdf',
    done:'Đã tải hoá đơn PDF (nhóm hàng + tổng phụ + tổng cuối).'},
  form: {path:'/api/studio/pdf-documents/form', fallback:'phieu-xac-nhan.pdf',
    done:'Đã tải phiếu xác nhận — mở file PDF và bấm vào ô trống để điền.'},
  excel: {path:'/api/studio/pdf-documents/invoice/excel', fallback:'hoa-don.xlsx',
    done:'Đã xuất hoá đơn ra Excel (.xlsx).'},
  word: {path:'/api/studio/pdf-documents/invoice/word', fallback:'hoa-don.docx',
    done:'Đã xuất hoá đơn ra Word (.docx).'}
};

export async function downloadOrderDocument(kind) {
  const doc = ORDER_DOCUMENTS[kind];
  if (!doc) return;
  try {
    const res = await fetch(doc.path, {method:'POST', headers: apiHeaders(),
      body: JSON.stringify(orderDocumentRequest())});
    if (!res.ok) {
      const err = await res.json().catch(() => ({}));
      throw new Error(err.error || ('Máy chủ trả lỗi ' + res.status));
    }
    const blob = await res.blob();
    const disposition = res.headers.get('Content-Disposition') || '';
    const name = /filename\*?=(?:UTF-8'')?"?([^";]+)"?/i.exec(disposition)?.[1];
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = name ? decodeURIComponent(name) : doc.fallback;
    a.click();
    URL.revokeObjectURL(url);
    toast(doc.done);
  } catch (e) {
    toast('Không tải được file: ' + e.message, 8000);
  }
}
