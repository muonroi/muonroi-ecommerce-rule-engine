/* Muonroi Studio — Per-node configuration forms.
   Split from the former wwwroot/studio.js; user-facing strings stay Vietnamese. */
import { S } from './state.js';
import { deleteNode, refreshWorkflow, renderCanvas, renderWizard } from './canvas.js';
import { icon } from './icons.js';
import { LOCKED_TYPES, NODE_DEFS, OPERATORS, WEEKDAYS_VI, cronFromChoices, nextRunPreview, nodeById, renderSentence, snapshot } from './palette-config.js';
import { scheduleSimulate } from './simulation.js';
import { $, debounce, esc, toast } from './util.js';

/* ───────────────────────── Config forms ───────────────────────── */
export function entityFields(entity) {
  const schema = S.schemas.find(s => s.entity === entity);
  return schema ? schema.fields : [];
}
export const COMMON_FACTS = [
  {name:'name',label:'Tên'},{name:'email',label:'Email'},{name:'total',label:'Tổng tiền'},
  {name:'amount',label:'Số tiền'},{name:'status',label:'Trạng thái'},{name:'tier',label:'Hạng khách'},
  {name:'price',label:'Giá'},{name:'httpStatus',label:'Mã HTTP trả về'},
  {name:'scheduledAt',label:'Thời điểm chạy lịch'}];
export function availableFacts() {
  const names = new Map(COMMON_FACTS.map(f => [f.name, f.label]));
  for (const f of S.sampleFacts) if (f.key.trim()) names.set(f.key.trim(), f.key.trim());
  return [...names.entries()].map(([name, label]) => ({name, label}));
}
export function factChips(targetConfigKey, format) {
  return `<div class="fact-chips"><span class="muted">Chèn dữ liệu:</span>` +
    availableFacts().map(f =>
      `<button type="button" class="var-chip" data-insert-fact="${esc(f.name)}"
        data-insert-target="${targetConfigKey}" data-insert-format="${format}"
        title="Bấm để chèn ${esc(f.name)}">${esc(f.label)}</button>`).join('') + '</div>';
}
export function fieldOptions(selected) {
  const trigger = S.graph.nodes.find(n => n.type === 'trigger');
  const entity = trigger?.config?.entity || 'products';
  const fields = S.templateType === 'campaign' ? entityFields('customers')
    : S.templateType === 'crud' ? entityFields(entity)
    : S.templateType === 'pricing'
      ? [{name:'tier',label:'Hạng khách'},{name:'subtotal',label:'Tạm tính'},{name:'region',label:'Khu vực'}]
      : [...availableFacts()];
  const names = new Set(fields.map(f => f.name));
  if (selected && !names.has(selected)) fields.push({name:selected, label:selected});
  return fields.map(f => `<option value="${esc(f.name)}" ${f.name === selected ? 'selected' : ''}>${esc(f.label)} (${esc(f.name)})</option>`).join('');
}
export function fieldHtml(label, inner, hint) {
  return `<div class="field"><label>${esc(label)}</label>${inner}${hint ? `<div class="hint">${esc(hint)}</div>` : ''}</div>`;
}
export function textInput(key, value, type = 'text', step) {
  return `<input data-config="${key}" type="${type}" ${step ? `step="${step}"` : ''} value="${esc(value ?? '')}"/>`;
}
export function selectInput(key, value, options) {
  return `<select data-config="${key}">${options.map(([v, l]) =>
    `<option value="${esc(v)}" ${String(value ?? '') === String(v) ? 'selected' : ''}>${esc(l)}</option>`).join('')}</select>`;
}

export function renderConfig() {
  const node = nodeById(S.selectedNodeId);
  if (!node) {
    $('configTitle').textContent = 'Cấu hình bước';
    $('configBody').innerHTML = '<p class="muted">Bấm vào một bước trên canvas để sửa tại đây. ' +
      'Kéo bước mới từ cột trái, hoặc bấm ＋ trong chế độ Từng bước.</p>';
    return;
  }
  const c = node.config || {};
  $('configTitle').innerHTML = `${icon((NODE_DEFS[node.type] || {}).icon || 'file', 19)} ${esc(node.label)}`;
  let html = fieldHtml('Tên bước', `<input id="cfgLabel" value="${esc(node.label)}"/>`);
  if (LOCKED_TYPES.has(node.type)) {
    html += `<p class="muted">${icon('lock', 14)} Đây là rule hệ thống chạy thật trong engine
      (${esc(node.metadata?.ruleCode || node.type)}). Bạn có thể di chuyển/nối lại,
      nhưng không sửa logic trực tiếp để tránh phá vỡ tính giá.</p>`;
  }
  switch (node.type) {
    case 'trigger':
      html += fieldHtml('Khi nào chạy?', selectInput('triggerKind', c.triggerKind || 'crud',
        [['crud','Khi dữ liệu thay đổi (CRUD)'],['schedule','Theo lịch / campaign'],['manual','Chạy thủ công'],['webhook','Webhook (mô phỏng)']]));
      html += fieldHtml('Loại dữ liệu', selectInput('entity', c.entity || 'products',
        S.schemas.map(s => [s.entity, s.label])));
      html += fieldHtml('Thao tác', selectInput('operation', c.operation || 'Create',
        [['Create','Tạo mới'],['Update','Cập nhật'],['Delete','Xoá']]));
      html += fieldHtml('Thời điểm', selectInput('timing', c.timing || 'Before',
        [['Before','Trước khi lưu (chặn/sửa được)'],['After','Sau khi lưu (thông báo/duyệt)']]));
      html += fieldHtml('Lịch chạy (campaign)', textInput('schedule', c.schedule),
        'Ví dụ: “9h sáng thứ 2 hằng tuần”. Bản demo chạy khi bạn bấm nút.');
      break;
    case 'condition': case 'segment': case 'validation':
      html += fieldHtml('Trường dữ liệu', `<select data-config="field">${fieldOptions(c.field)}</select>`);
      html += fieldHtml('So sánh', selectInput('operator', c.operator || 'eq', OPERATORS));
      html += fieldHtml('Giá trị', textInput('value', c.value),
        'Ví dụ: vip, 0, 1000. Danh sách cách nhau bằng dấu phẩy khi chọn “thuộc danh sách”.');
      if (node.type === 'validation')
        html += fieldHtml('Thông báo khi chặn', textInput('message', c.message),
          'Người dùng sẽ thấy câu này khi dữ liệu bị chặn.');
      break;
    case 'setField':
      html += fieldHtml('Trường cần đặt', `<select data-config="field">${fieldOptions(c.field)}</select>`);
      html += fieldHtml('Công thức', textInput('formula', c.formula) + factChips('formula', 'plain'),
        'Bấm tên dữ liệu để chèn vào công thức. Ví dụ: price * 1.05, totalSpent + 100, hoặc chữ trong dấu nháy đơn.');
      break;
    case 'decisionTable':
      html += fieldHtml('Bảng quyết định', selectInput('tableId', c.tableId || 'discount-pricing',
        [['discount-pricing','Giảm giá theo hạng & giá trị đơn'],['shipping-pricing','Phí vận chuyển theo khu vực'],['tax-pricing','Thuế theo quốc gia']]));
      break;
    case 'coupon':
      html += fieldHtml('Mã coupon', textInput('code', c.code), 'Ví dụ WELCOME10, SALE20, FREESHIP, VIPONLY.');
      break;
    case 'customDiscount':
      html += fieldHtml('Kiểu giảm', selectInput('mode', c.mode || 'percent',
        [['percent','Theo phần trăm (%)'],['fixed','Số tiền cố định']]));
      html += fieldHtml('Mức giảm', textInput('value', c.value, 'number', '0.01'));
      html += fieldHtml('Đơn tối thiểu', textInput('minSubtotal', c.minSubtotal ?? 0, 'number', '1'));
      html += fieldHtml('Chỉ hạng khách', selectInput('requiredTier', c.requiredTier || '',
        [['','Mọi hạng'],['silver','Silver'],['gold','Gold'],['vip','VIP']]));
      break;
    case 'shipping':
      html += fieldHtml('Cách tính', selectInput('mode', c.mode || 'threshold',
        [['threshold','Miễn phí từ ngưỡng đơn'],['flat','Phí cố định']]));
      html += fieldHtml('Miễn phí khi đơn từ', textInput('freeShippingThreshold', c.freeShippingThreshold ?? 0, 'number', '1'));
      html += fieldHtml('Phí cố định', textInput('flatFee', c.flatFee ?? 0, 'number', '0.01'));
      break;
    case 'tax':
      html += fieldHtml('Thuế suất % (để trống = theo quốc gia)', textInput('taxRatePercent', c.taxRatePercent, 'number', '0.1'));
      break;
    case 'risk':
      html += fieldHtml('Ngưỡng điểm cần duyệt (để trống = của shop)', textInput('reviewThreshold', c.reviewThreshold, 'number', '1'),
        'Điểm rủi ro từ ngưỡng này trở lên sẽ cần duyệt tay.');
      break;
    case 'tier':
      html += fieldHtml('Coi khách như hạng', selectInput('tierOverride', c.tierOverride || '',
        [['','Giữ nguyên hạng thật'],['standard','Standard'],['silver','Silver'],['gold','Gold'],['vip','VIP']]));
      break;
    case 'discount':
      html += fieldHtml('Giảm (%)', textInput('percent', c.percent, 'number', '0.1'));
      html += fieldHtml('Giỏ hàng giả định để ước tính', textInput('assumedBasket', c.assumedBasket ?? 200, 'number', '1'));
      break;
    case 'createCoupon':
      html += fieldHtml('Mã coupon', textInput('code', c.code));
      html += fieldHtml('Giảm (%)', textInput('percent', c.percent, 'number', '0.1'));
      html += fieldHtml('Giảm tối đa', textInput('maxDiscount', c.maxDiscount, 'number', '1'));
      break;
    case 'approval':
      html += fieldHtml('Nội dung yêu cầu duyệt', textInput('message', c.message));
      break;
    case 'notification':
      html += fieldHtml('Kênh', selectInput('channel', c.channel || 'email',
        [['email','Email'],['sms','SMS'],['zalo','Zalo']]));
      html += fieldHtml('Nội dung', `<textarea data-config="message" rows="3">${esc(c.message || '')}</textarea>`,
        'Bấm chip bên dưới để chèn dữ liệu. Demo ghi vào hộp thư đi, không gửi thật.');
      html += factChips('message', 'brace1');
      break;
    case 'generatePdf': case 'pdfOutput':
      html += fieldHtml('Loại PDF', selectInput('documentType', c.documentType || 'invoice',
        [['invoice','Hoá đơn'],['quotation','Báo giá'],['decision-report','Báo cáo quyết định giá']]));
      break;
    case 'webhook-trigger':
      html += `<p class="muted">Hệ thống khác gửi dữ liệu (JSON) tới địa chỉ riêng của workflow này.
        Các trường trong JSON thành dữ liệu để các bước sau dùng (ví dụ <b>total</b>, <b>name</b>).
        Bấm <b>Xuất bản</b> để nhận địa chỉ webhook kèm nút sao chép và gửi thử.</p>`;
      html += fieldHtml('Khoá bí mật (tuỳ chọn)', textInput('secret', c.secret),
        'Nếu đặt, bên gửi phải kèm header X-Webhook-Secret đúng khoá này.');
      if (S.lastSavedWorkflow?.webhookPath)
        html += `<p class="muted">Địa chỉ hiện tại:<br/><code>${esc(location.origin + S.lastSavedWorkflow.webhookPath)}</code></p>`;
      break;
    case 'schedule-trigger':
      html += fieldHtml('Chạy khi nào?', selectInput('scheduleKind', c.scheduleKind || 'daily',
        [['everyMinutes','Mỗi X phút'],['hourly','Mỗi giờ'],['daily','Hằng ngày'],['weekly','Hằng tuần']]));
      if (c.scheduleKind === 'everyMinutes')
        html += fieldHtml('Mỗi bao nhiêu phút?', textInput('everyMinutes', c.everyMinutes ?? 30, 'number', '1'));
      if (c.scheduleKind === 'weekly')
        html += fieldHtml('Vào thứ mấy?', selectInput('weekday', c.weekday ?? 1,
          WEEKDAYS_VI.map((label, i) => [String(i), label])));
      if (c.scheduleKind !== 'everyMinutes')
        html += fieldHtml('Lúc mấy giờ? (giờ Việt Nam)', `<input data-config="time" type="time" value="${esc(c.time || '09:00')}"/>`);
      html += `<p class="muted">${icon('clock', 14)} Lần chạy tới dự kiến: <b>${esc(nextRunPreview(c))}</b> (giờ Việt Nam).
        Bấm <b>Xuất bản</b> để kích hoạt lịch. Lưu ý: bản demo miễn phí chỉ chạy lịch khi máy chủ đang thức —
        muốn chạy đều 24/7 cần gói máy chủ trả phí hoặc dịch vụ ping bên ngoài.</p>`;
      break;
    case 'http-request':
      html += fieldHtml('Cách gọi', selectInput('method', c.method || 'GET',
        [['GET','GET — lấy dữ liệu'],['POST','POST — gửi dữ liệu'],['PUT','PUT — cập nhật'],['DELETE','DELETE — xoá']]));
      html += fieldHtml('Địa chỉ API (URL)', textInput('url', c.url),
        'Địa chỉ công khai http/https. Bấm chip bên dưới để chèn dữ liệu, không cần gõ cú pháp.');
      html += factChips('url', 'brace2');
      html += fieldHtml('Header (mỗi dòng một cái)', `<textarea data-config="headers" rows="2" placeholder="Authorization: Bearer …">${esc(c.headers || '')}</textarea>`,
        'Khoá bí mật nên để trong biến môi trường máy chủ rồi chèn bằng chip env bên dưới — không lưu khoá thật vào workflow.');
      html += `<div class="fact-chips"><button type="button" class="var-chip"
        data-insert-fact="env:API_KEY" data-insert-target="headers" data-insert-format="brace2"
        title="Chèn tham chiếu biến môi trường">${icon('key', 14)} Chèn khoá từ biến môi trường</button></div>`;
      if ((c.method || 'GET') === 'POST' || c.method === 'PUT') {
        html += fieldHtml('Nội dung gửi đi (JSON)', `<textarea data-config="body" rows="4" placeholder='{"text":"Đơn mới"}'>${esc(c.body || '')}</textarea>`,
          'Bấm chip để chèn dữ liệu vào nội dung.');
        html += factChips('body', 'brace2');
      }
      html += fieldHtml('Chờ tối đa (giây)', textInput('timeoutSeconds', c.timeoutSeconds ?? 15, 'number', '1'));
      html += fieldHtml('Thử lại khi lỗi (lần)', textInput('retry', c.retry ?? 1, 'number', '1'),
        'Tối đa 3 lần, chỉ thử lại khi lỗi mạng hoặc máy chủ bên kia trả lỗi 5xx.');
      html += `<label class="inline" style="margin:8px 0"><input data-config="continueOnError" type="checkbox"
        ${c.continueOnError ? 'checked' : ''}/> Tiếp tục chạy các bước sau nếu gọi API lỗi</label>
        <p class="muted">Kết quả gọi API nằm ở dữ liệu <b>httpStatus</b> (mã trả về) và <b>httpBody</b> (nội dung) cho bước sau dùng.
        Địa chỉ nội bộ (localhost, mạng riêng) bị chặn để bảo vệ hệ thống.</p>`;
      break;
  }
  // Contract fields the hand-written form above does not render yet get a
  // generated control (label/options/required/default from the contract),
  // so a BE-only node type is configurable without FE changes.
  const renderedKeys = new Set([...html.matchAll(/data-config="([^"]+)"/g)].map(m => m[1]));
  // Built-in-managed keys: cron/timezone are derived from the schedule
  // choices, http body only applies to POST/PUT — never generate these.
  const managedKeys = {'schedule-trigger': ['cron', 'timezone'], 'http-request': ['body']}[node.type] || [];
  for (const field of Object.values(NODE_DEFS[node.type]?.configMeta || {})) {
    if (renderedKeys.has(field.key) || managedKeys.includes(field.key) ||
        LOCKED_TYPES.has(node.type)) continue;
    const value = c[field.key] ?? field.default ?? '';
    const control = field.options?.length
      ? selectInput(field.key, value, field.options.map(o => [o, o]))
      : field.type === 'boolean'
        ? `<input data-config="${field.key}" type="checkbox" ${value ? 'checked' : ''}/>`
        : textInput(field.key, value, field.type === 'number' ? 'number' : 'text');
    html += fieldHtml((field.label?.vi || field.key) + (field.required ? ' *' : ''),
      control, field.description?.vi);
  }
  if (!LOCKED_TYPES.has(node.type))
    html += `<button class="btn secondary" id="cfgDelete">${icon('trash', 15)} Xoá bước này</button>`;
  $('configBody').innerHTML = html;
  // Annotate hand-written controls with contract metadata: description as
  // tooltip, required marker, and any contract options the form omitted
  // (built-in friendly option labels/order are kept).
  for (const el of $('configBody').querySelectorAll('[data-config]')) {
    const field = NODE_DEFS[node.type]?.configMeta?.[el.dataset.config];
    if (!field) continue;
    if (field.description?.vi) el.title = field.description.vi;
    if (field.required) {
      el.required = true;
      const label = el.closest('.field')?.querySelector('label');
      if (label && !label.textContent.trimEnd().endsWith('*')) label.textContent += ' *';
    }
    if (el.tagName === 'SELECT' && field.options?.length) {
      const existing = new Set([...el.options].map(o => o.value));
      for (const option of field.options)
        if (!existing.has(String(option))) el.add(new Option(String(option), String(option)));
    }
  }

  const rerenderSoon = debounce(() => { renderCanvas(); renderWizard(); renderSentence(); }, 120);
  $('cfgLabel').addEventListener('input', e => {
    node.label = e.target.value;
    rerenderSoon();
  });
  $('configBody').querySelectorAll('[data-config]').forEach(el => {
    el.addEventListener('input', () => {
      node.config ||= {};
      const raw = el.value;
      node.config[el.dataset.config] = el.type === 'checkbox' ? el.checked
        : el.type === 'number' ? (raw === '' ? null : Number(raw)) : raw;
      if (node.type === 'schedule-trigger') {
        node.config.cron = cronFromChoices(node.config);
        node.config.timezone = 'Asia/Bangkok';
      }
      rerenderSoon();
      scheduleSimulate();
    });
    el.addEventListener('change', () => { renderConfig(); });
  });
  $('configBody').querySelectorAll('[data-insert-fact]').forEach(chip =>
    chip.addEventListener('click', () => {
      const target = $('configBody').querySelector(`[data-config="${chip.dataset.insertTarget}"]`);
      if (!target) return;
      const text = chip.dataset.insertFormat === 'plain' ? chip.dataset.insertFact
        : chip.dataset.insertFormat === 'brace1'
        ? `{${chip.dataset.insertFact}}` : `{{${chip.dataset.insertFact}}}`;
      const start = target.selectionStart ?? target.value.length;
      target.value = target.value.slice(0, start) + text + target.value.slice(target.selectionEnd ?? start);
      target.dispatchEvent(new Event('input', {bubbles: true}));
      target.focus();
    }));
  $('cfgDelete')?.addEventListener('click', () => deleteNode(node.id));
}

export function renderEdgeConfig() {
  const edge = S.graph.edges[S.selectedEdgeIdx];
  if (!edge) return;
  $('configTitle').textContent = 'Đường nối';
  $('configBody').innerHTML =
    `<p><strong>${esc(nodeById(edge.from)?.label)}</strong> → <strong>${esc(nodeById(edge.to)?.label)}</strong></p>
     <div class="field"><label>Loại đường nối</label>
       <select id="edgeKind">
         <option value="dependsOn" ${edge.kind === 'dependsOn' ? 'selected' : ''}>Thường (chạy tiếp)</option>
         <option value="true" ${edge.kind === 'true' ? 'selected' : ''}>Nhánh Đúng</option>
         <option value="false" ${edge.kind === 'false' ? 'selected' : ''}>Nhánh Sai</option>
       </select>
       <div class="hint">Nhánh Đúng/Sai dùng sau bước Điều kiện.</div></div>
     <button class="btn secondary" id="edgeDelete">${icon('trash', 15)} Xoá đường nối</button>`;
  $('edgeKind').addEventListener('change', e => {
    snapshot(); edge.kind = e.target.value; refreshWorkflow();
  });
  $('edgeDelete').addEventListener('click', () => {
    snapshot(); S.graph.edges.splice(S.selectedEdgeIdx, 1); S.selectedEdgeIdx = -1; refreshWorkflow();
    toast('Đã xoá đường nối.');
  });
}
