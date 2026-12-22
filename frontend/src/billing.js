/* Muonroi Studio — Gói & thanh toán (billing).
   Thanh toán GIẢ LẬP, ghi rõ trên giao diện: chưa thu tiền thật, không
   cần thẻ. Nâng/hạ gói áp dụng ngay để dùng thử hạn mức (quota) quy
   trình / người dùng / lượt chạy mỗi tháng. Host admin xem tổng quan
   subscription + doanh thu giả lập. Chuỗi hiển thị tiếng Việt. */
import { api } from './api.js';
import { getCurrentUser, isAuthReady, setCurrentUser } from './auth.js';
import { notifyPlanChanged } from './embed.js';
import { icon } from './icons.js';
import { $, confirmDialog, esc, fmtDate, money, planLabel, planPriceText, planPriceVnd, toast } from './util.js';

let currentUser = null;
window.addEventListener('muonroi-auth', (event) => {
  currentUser = event.detail?.user || null;
  // Phiên khôi phục xong khi đang ở trang Gói: tải lại thay cho skeleton,
  // không kẹt thông điệp mời đăng nhập.
  if (document.querySelector('#tab-billing.active')) loadBilling();
});

const fmtLimit = (used, max) => max == null ? `${used} / không giới hạn` : `${used} / ${max}`;
/* Giá gói VNĐ lấy từ máy chủ (monthlyPriceVnd, currency VND);
   util.PLAN_PRICES_VND chỉ là dự phòng khi API cũ chưa trả field này.
   Hoá đơn VND hiển thị đúng amount của máy chủ; hoá đơn giả lập cũ
   (currency khác VND) quy đổi theo gói để không hiện số tiền sai đơn vị. */
const priceText = (key, apiPriceVnd) => {
  const price = apiPriceVnd ?? planPriceVnd(key);
  return price == null ? 'Liên hệ' : money(price);
};
const invoiceAmountText = i => i.currency === 'VND'
  ? money(i.amount)
  : (planPriceVnd(i.plan) != null ? money(planPriceVnd(i.plan)) : money(i.amount));
const statusVi = s => ({
  active: 'Đang hoạt động', trialing: 'Đang dùng thử',
  'past-due': 'Quá hạn thanh toán', cancelled: 'Đã huỷ'
}[s] || s || '—');

function usageBar(used, max) {
  if (max == null) return '<div class="usage-bar"><span style="width:4%"></span></div>';
  const pct = Math.min(100, Math.round(used * 100 / Math.max(1, max)));
  const cls = pct >= 100 ? 'full' : pct >= 80 ? 'warn' : '';
  return `<div class="usage-bar ${cls}"><span style="width:${pct}%"></span></div>`;
}

function planCard(plan, currentKey, canManage) {
  const current = plan.key === currentKey;
  return `<div class="plan-card${current ? ' current' : ''}">
    <h3>${esc(planLabel(plan.key))} ${current ? '<span class="edition-badge">Gói hiện tại</span>' : ''}</h3>
    <p class="plan-price">${esc(priceText(plan.key, plan.monthlyPriceVnd))}<span class="muted">/tháng</span></p>
    <ul>${(plan.featuresVi || []).map(f => `<li>${esc(f)}</li>`).join('')}</ul>
    ${current
      ? '<button class="btn secondary" type="button" disabled>Đang dùng gói này</button>'
      : `<button class="btn ${plan.key === 'Free' ? 'secondary' : 'primary'}" type="button"
           data-checkout="${esc(plan.key)}" ${canManage ? '' : 'disabled title="Cần quyền quản lý gói & thanh toán"'}>${
           plan.key === 'Free' ? 'Chuyển về gói Miễn phí' : `Nâng lên ${esc(planLabel(plan.key))} — ${esc(priceText(plan.key, plan.monthlyPriceVnd))}/tháng (giả lập)`}</button>`}
  </div>`;
}

async function renderTenantBilling(body) {
  const [me, catalog] = await Promise.all([
    api('/api/billing/me'), api('/api/billing/plans')]);
  const plan = me.plan || {};
  const usage = me.usage || {};
  const sub = me.subscription || {};
  body.innerHTML = `
    <div class="billing-note">${icon('alert', 16)}
      <span><strong>Thanh toán đang ở chế độ giả lập</strong> để dùng thử: chưa thu tiền thật,
      không cần nhập thẻ. Nâng gói áp dụng ngay; khi nối cổng thanh toán thật,
      nút nâng gói sẽ chuyển tới trang thanh toán an toàn.</span></div>
    ${me.isDemoSession ? `<p class="muted">Bạn đang ở <strong>phiên dùng thử</strong> — gói và dữ liệu
      của phiên này tự xoá sau khi hết hạn dùng thử (${esc(fmtDate(me.demoExpiresAt))} nếu không hoạt động thêm).</p>` : ''}
    <h3>Gói hiện tại: ${esc(planLabel(plan.key || sub.plan || 'Free'))}
      <span class="muted">· ${esc(priceText(plan.key || sub.plan || 'Free', plan.monthlyPriceVnd))}/tháng</span>
      <span class="muted">· ${esc(statusVi(sub.status))} · kỳ hiện tại tới ${esc(fmtDate(sub.currentPeriodEnd))}${
        sub.cancelAtPeriodEnd ? ' · đã ghi nhận huỷ gia hạn cuối kỳ' : ''}</span></h3>
    <div class="usage-grid">
      <div class="usage-card"><strong>Quy trình</strong>
        <span>${esc(fmtLimit(usage.workflows ?? 0, plan.maxWorkflows))}</span>
        ${usageBar(usage.workflows ?? 0, plan.maxWorkflows)}</div>
      <div class="usage-card"><strong>Người dùng</strong>
        <span>${esc(fmtLimit(usage.users ?? 0, plan.maxUsers))}</span>
        ${usageBar(usage.users ?? 0, plan.maxUsers)}</div>
      <div class="usage-card"><strong>Lượt chạy tháng này</strong>
        <span>${esc(fmtLimit(usage.runsThisMonth ?? 0, plan.maxRunsPerMonth))}</span>
        ${usageBar(usage.runsThisMonth ?? 0, plan.maxRunsPerMonth)}</div>
    </div>
    <p class="muted">Khi dùng hết hạn mức, hệ thống sẽ chặn mềm thao tác tạo mới và nhắc nâng gói —
      dữ liệu hiện tại không bị xoá hay khoá.${usage.seedWorkflows
        ? ` ${esc(usage.seedWorkflows)} quy trình mẫu sẵn có trong shop không tính vào hạn mức quy trình ở trên.`
        : ''}</p>
    <div class="plan-grid">${(catalog.plans || [])
      .map(p => planCard(p, plan.key, me.canManage)).join('')}</div>
    ${me.canManage && sub.plan !== 'Free' && !sub.cancelAtPeriodEnd
      ? '<button class="btn secondary" type="button" id="billingCancel">Huỷ gia hạn cuối kỳ (giả lập)</button>' : ''}
    <h3>Hoá đơn (giả lập)</h3>
    ${(me.invoices || []).length
      ? `<div class="table-wrap"><table class="admin-table">
          <tr><th>Ngày</th><th>Gói</th><th>Số tiền</th><th>Trạng thái</th><th>Mã tham chiếu</th></tr>
          ${me.invoices.map(i => `<tr><td>${esc(fmtDate(i.createdAt))}</td>
            <td>${esc(planLabel(i.plan))}</td><td>${esc(invoiceAmountText(i))}</td>
            <td>${i.status === 'paid' ? 'Đã thanh toán (giả lập)' : esc(i.status)}</td>
            <td><code>${esc(i.providerRef || '—')}</code></td></tr>`).join('')}
        </table></div>`
      : '<p class="muted">Chưa có hoá đơn nào. Nâng lên gói Pro/Enterprise (giả lập) sẽ tạo hoá đơn tại đây.</p>'}`;
  body.querySelectorAll('[data-checkout]').forEach(btn =>
    btn.addEventListener('click', async () => {
      // Hạ gói: xác nhận trong trang, nêu rõ mất tính năng/hạn mức gì
      // trước khi áp dụng — không hạ lặng lẽ.
      const rank = key => ({Free: 0, Pro: 1, Enterprise: 2}[key] ?? 0);
      const target = (catalog.plans || []).find(p => p.key === btn.dataset.checkout);
      if (target && rank(target.key) < rank(plan.key)) {
        const lost = (plan.featuresVi || [])
          .filter(f => !(target.featuresVi || []).includes(f));
        const shrink = [
          ['quy trình', usage.workflows ?? 0, plan.maxWorkflows, target.maxWorkflows],
          ['người dùng', usage.users ?? 0, plan.maxUsers, target.maxUsers],
          ['lượt chạy/tháng', usage.runsThisMonth ?? 0, plan.maxRunsPerMonth, target.maxRunsPerMonth]
        ].filter(([, , from, to]) => to != null && (from == null || to < from))
          .map(([label, used, from, to]) =>
            `• Hạn mức ${label}: ${from == null ? 'không giới hạn' : from} → ${to}` +
            (used > to ? ` (đang dùng ${used} — dữ liệu hiện tại không bị xoá, nhưng không tạo thêm được cho tới khi dưới hạn mức)` : ''));
        const ok = await confirmDialog({
          title: `Hạ từ gói ${planLabel(plan.key)} xuống ${planLabel(target.key)}?`,
          message: [
            `Giá mới: ${priceText(target.key, target.monthlyPriceVnd)}/tháng (giả lập, chưa thu tiền thật). Áp dụng ngay.`,
            lost.length ? `Tính năng sẽ mất:\n${lost.map(f => '• ' + f).join('\n')}` : '',
            shrink.length ? shrink.join('\n') : '',
            target.key === 'Free'
              ? 'Khoá API/khoá kết nối/phòng ban cũ không bị xoá: khoá chuyển sang tạm ngưng ' +
                '(vẫn xem/thu hồi/xoá được), nâng lại Pro thì dùng lại ngay.'
              : 'Dữ liệu hiện tại không bị xoá.',
            'Bạn vẫn nâng lại được bất cứ lúc nào.'
          ].filter(Boolean).join('\n\n'),
          confirmLabel: `Hạ xuống ${planLabel(target.key)}`,
          cancelLabel: 'Giữ gói hiện tại',
          danger: true});
        if (!ok) return;
      }
      btn.disabled = true;
      try {
        const result = await api('/api/billing/change-plan', {
          method: 'POST', body: JSON.stringify({plan: btn.dataset.checkout})});
        // Đồng bộ mọi nơi đang hiện gói: user trong island + header shell.
        const user = getCurrentUser() || currentUser;
        if (user) setCurrentUser({...user,
          plan: result.plan?.key, edition: result.plan?.key,
          planLabelVi: result.plan?.nameVi});
        notifyPlanChanged(result.plan?.nameVi || planLabel(btn.dataset.checkout),
          result.plan?.key || btn.dataset.checkout);
        toast(`Đã chuyển sang gói ${result.plan?.nameVi || planLabel(btn.dataset.checkout)} ` +
          `(${planPriceText(btn.dataset.checkout)}/tháng, thanh toán giả lập — chưa thu tiền thật). ` +
          'Header và hạn mức đã cập nhật theo gói mới.', 7000);
        await loadBilling();
      } catch (e) {
        toast(e.message || 'Chưa đổi được gói, hãy thử lại.', 7000);
        btn.disabled = false;
      }
    }));
  $('billingCancel')?.addEventListener('click', async () => {
    if (!await confirmDialog({title: 'Huỷ gia hạn cuối kỳ?',
      message: 'Gói hiện tại vẫn dùng tới hết kỳ (thanh toán giả lập).',
      confirmLabel: 'Huỷ gia hạn'})) return;
    try {
      await api('/api/billing/cancel-renewal', {method: 'POST', body: '{}'});
      toast('Đã ghi nhận huỷ gia hạn cuối kỳ (giả lập).', 7000);
      await loadBilling();
    } catch (e) { toast(e.message || 'Chưa huỷ được, hãy thử lại.', 7000); }
  });
}

async function renderHostBilling(body) {
  const data = await api('/api/billing/host/overview');
  const mrrVnd = data.mrrSimulatedVnd ?? (data.subscriptions || [])
    .reduce((sum, sub) => sum + (sub.monthlyPriceVnd ?? planPriceVnd(sub.plan) ?? 0), 0);
  body.innerHTML = `
    <div class="billing-note">${icon('alert', 16)}
      <span><strong>Doanh thu giả lập</strong> — chưa nối cổng thanh toán thật.
      Doanh thu định kỳ mỗi tháng (giả lập): <strong>${esc(money(mrrVnd))}</strong>${
        data.revenueThisMonthSimulatedVnd != null
          ? ` · Doanh thu tháng này (giả lập): <strong>${esc(money(data.revenueThisMonthSimulatedVnd))}</strong>` : ''}</span></div>
    <h3>Gói đăng ký của các shop</h3>
    <div class="table-wrap"><table class="admin-table">
      <tr><th>Shop</th><th>Gói</th><th>Trạng thái</th><th>Giá/tháng (giả lập)</th><th>Kỳ tới</th></tr>
      ${(data.subscriptions || []).map(s => `<tr>
        <td><strong>${esc(s.shopName || s.tenantId)}</strong><br/><span class="muted">Mã shop: ${esc(s.tenantId)}</span>
          ${s.isDemoSession ? '<span class="edition-badge">Phiên dùng thử</span>' : ''}</td>
        <td>${esc(planLabel(s.plan))}</td><td>${esc(statusVi(s.status))}</td>
        <td>${esc(priceText(s.plan, s.monthlyPriceVnd))}</td><td>${esc(fmtDate(s.currentPeriodEnd))}</td></tr>`).join('')}
    </table></div>
    <h3>Hoá đơn gần đây (giả lập)</h3>
    ${(data.recentInvoices || []).length
      ? `<div class="table-wrap"><table class="admin-table">
          <tr><th>Ngày</th><th>Shop</th><th>Gói</th><th>Số tiền</th><th>Trạng thái</th></tr>
          ${data.recentInvoices.map(i => `<tr><td>${esc(fmtDate(i.createdAt))}</td>
            <td>${esc(i.shopName || 'Shop')}</td><td>${esc(planLabel(i.plan))}</td>
            <td>${esc(invoiceAmountText(i))}</td>
            <td>${i.status === 'paid' ? 'Đã thanh toán (giả lập)' : esc(i.status)}</td></tr>`).join('')}
        </table></div>`
      : '<p class="muted">Chưa có hoá đơn giả lập nào.</p>'}`;
}

export async function loadBilling() {
  const body = $('billingBody');
  if (!body) return;
  if (!currentUser && !isAuthReady()) {
    body.innerHTML = '<p class="muted" aria-busy="true">Đang tải thông tin gói…</p>';
    return;
  }
  if (!currentUser) {
    body.innerHTML = `<div class="locked-panel">
      <strong>Đăng nhập để xem gói &amp; thanh toán</strong>
      <p class="muted">Bấm “Dùng thử ngay” để có shop riêng và thử nâng gói (giả lập),
        hoặc vào tài khoản demo chung.</p>
      <button class="btn primary" type="button" id="billingGuest">Dùng thử ngay — shop riêng của bạn</button>
    </div>`;
    $('billingGuest')?.addEventListener('click', () =>
      document.querySelector('[data-guest-login]')?.click());
    return;
  }
  body.innerHTML = '<p class="muted">Đang tải thông tin gói…</p>';
  try {
    if (currentUser.isHostAdmin) await renderHostBilling(body);
    else await renderTenantBilling(body);
  } catch (e) {
    body.innerHTML = `<div class="locked-panel"><strong>Chưa tải được thông tin gói.</strong>
      <p class="muted">${esc(e.message || 'Máy chủ chưa phản hồi. Hãy thử lại sau ít phút.')}</p></div>`;
  }
}
