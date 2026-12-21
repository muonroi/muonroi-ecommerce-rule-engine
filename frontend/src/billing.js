/* Muonroi Studio — Gói & thanh toán (billing).
   Thanh toán GIẢ LẬP, ghi rõ trên giao diện: chưa thu tiền thật, không
   cần thẻ. Nâng/hạ gói áp dụng ngay để dùng thử hạn mức (quota) quy
   trình / người dùng / lần chạy mỗi tháng. Host admin xem tổng quan
   subscription + doanh thu giả lập. Chuỗi hiển thị tiếng Việt. */
import { api } from './api.js';
import { icon } from './icons.js';
import { $, esc, toast } from './util.js';

let currentUser = null;
window.addEventListener('muonroi-auth', (event) => {
  currentUser = event.detail?.user || null;
});

const fmtLimit = (used, max) => max == null ? `${used} / không giới hạn` : `${used} / ${max}`;
const fmtDate = v => v ? new Date(v).toLocaleDateString('vi-VN') : '—';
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
    <h3>${esc(plan.nameVi)} ${current ? '<span class="edition-badge">Gói hiện tại</span>' : ''}</h3>
    <p class="plan-price">${plan.monthlyPriceUsd > 0
      ? `$${esc(plan.monthlyPriceUsd)}<span class="muted">/tháng</span>`
      : 'Miễn phí'}</p>
    <ul>${(plan.featuresVi || []).map(f => `<li>${esc(f)}</li>`).join('')}</ul>
    ${current
      ? '<button class="btn secondary" type="button" disabled>Đang dùng gói này</button>'
      : `<button class="btn ${plan.key === 'Free' ? 'secondary' : 'primary'}" type="button"
           data-checkout="${esc(plan.key)}" ${canManage ? '' : 'disabled title="Cần quyền billing.manage"'}>${
           plan.key === 'Free' ? 'Chuyển về gói Miễn phí' : `Nâng lên ${esc(plan.nameVi)} (giả lập)`}</button>`}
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
      không cần nhập thẻ. Nâng gói áp dụng ngay; khi nối cổng thanh toán thật (Stripe),
      nút nâng gói sẽ chuyển tới trang thanh toán an toàn của Stripe.</span></div>
    ${me.isDemoSession ? `<p class="muted">Bạn đang ở <strong>phiên dùng thử</strong> — gói và dữ liệu
      của phiên này tự xoá sau khi hết hạn dùng thử (${esc(fmtDate(me.demoExpiresAt))} nếu không hoạt động thêm).</p>` : ''}
    <h3>Gói hiện tại: ${esc(plan.nameVi || sub.plan || 'Free')}
      <span class="muted">· ${esc(statusVi(sub.status))} · kỳ hiện tại tới ${esc(fmtDate(sub.currentPeriodEnd))}${
        sub.cancelAtPeriodEnd ? ' · đã ghi nhận huỷ gia hạn cuối kỳ' : ''}</span></h3>
    <div class="usage-grid">
      <div class="usage-card"><strong>Quy trình</strong>
        <span>${esc(fmtLimit(usage.workflows ?? 0, plan.maxWorkflows))}</span>
        ${usageBar(usage.workflows ?? 0, plan.maxWorkflows)}</div>
      <div class="usage-card"><strong>Người dùng</strong>
        <span>${esc(fmtLimit(usage.users ?? 0, plan.maxUsers))}</span>
        ${usageBar(usage.users ?? 0, plan.maxUsers)}</div>
      <div class="usage-card"><strong>Lần chạy tháng này</strong>
        <span>${esc(fmtLimit(usage.runsThisMonth ?? 0, plan.maxRunsPerMonth))}</span>
        ${usageBar(usage.runsThisMonth ?? 0, plan.maxRunsPerMonth)}</div>
    </div>
    <p class="muted">Khi dùng hết hạn mức, hệ thống sẽ chặn mềm thao tác tạo mới và nhắc nâng gói —
      dữ liệu hiện tại không bị xoá hay khoá.</p>
    <div class="plan-grid">${(catalog.plans || [])
      .map(p => planCard(p, plan.key, me.canManage)).join('')}</div>
    ${me.canManage && sub.plan !== 'Free' && !sub.cancelAtPeriodEnd
      ? '<button class="btn secondary" type="button" id="billingCancel">Huỷ gia hạn cuối kỳ (giả lập)</button>' : ''}
    <h3>Hoá đơn (giả lập)</h3>
    ${(me.invoices || []).length
      ? `<div class="table-wrap"><table class="admin-table">
          <tr><th>Ngày</th><th>Gói</th><th>Số tiền</th><th>Trạng thái</th><th>Mã tham chiếu</th></tr>
          ${me.invoices.map(i => `<tr><td>${esc(fmtDate(i.createdAt))}</td>
            <td>${esc(i.plan)}</td><td>$${esc(i.amount)} ${esc(i.currency)}</td>
            <td>${i.status === 'paid' ? 'Đã thanh toán (giả lập)' : esc(i.status)}</td>
            <td><code>${esc(i.providerRef || '—')}</code></td></tr>`).join('')}
        </table></div>`
      : '<p class="muted">Chưa có hoá đơn nào. Nâng lên gói Pro/Enterprise (giả lập) sẽ tạo hoá đơn tại đây.</p>'}`;
  body.querySelectorAll('[data-checkout]').forEach(btn =>
    btn.addEventListener('click', async () => {
      btn.disabled = true;
      try {
        const result = await api('/api/billing/checkout', {
          method: 'POST', body: JSON.stringify({plan: btn.dataset.checkout})});
        toast(result.message || 'Đã đổi gói (giả lập).', 7000);
        await loadBilling();
      } catch (e) {
        toast(e.message || 'Chưa đổi được gói, hãy thử lại.', 7000);
        btn.disabled = false;
      }
    }));
  $('billingCancel')?.addEventListener('click', async () => {
    if (!confirm('Huỷ gia hạn vào cuối kỳ? Gói hiện tại vẫn dùng tới hết kỳ (giả lập).')) return;
    try {
      const result = await api('/api/billing/cancel', {method: 'POST', body: '{}'});
      toast(result.message || 'Đã ghi nhận huỷ gia hạn (giả lập).', 7000);
      await loadBilling();
    } catch (e) { toast(e.message || 'Chưa huỷ được, hãy thử lại.', 7000); }
  });
}

async function renderHostBilling(body) {
  const data = await api('/api/billing/host/overview');
  body.innerHTML = `
    <div class="billing-note">${icon('alert', 16)}
      <span><strong>Doanh thu giả lập</strong> — chưa nối cổng thanh toán thật.
      MRR giả lập: <strong>$${esc(data.mrrSimulatedUsd)}</strong> ·
      Doanh thu tháng này (giả lập): <strong>$${esc(data.revenueThisMonthSimulatedUsd)}</strong></span></div>
    <h3>Subscription của các shop</h3>
    <div class="table-wrap"><table class="admin-table">
      <tr><th>Shop</th><th>Gói</th><th>Trạng thái</th><th>Giá/tháng (giả lập)</th><th>Kỳ tới</th></tr>
      ${(data.subscriptions || []).map(s => `<tr>
        <td><strong>${esc(s.shopName || s.tenantId)}</strong><br/><code>${esc(s.tenantId)}</code>
          ${s.isDemoSession ? '<span class="edition-badge">Phiên dùng thử</span>' : ''}</td>
        <td>${esc(s.plan)}</td><td>${esc(statusVi(s.status))}</td>
        <td>$${esc(s.monthlyPriceUsd)}</td><td>${esc(fmtDate(s.currentPeriodEnd))}</td></tr>`).join('')}
    </table></div>
    <h3>Hoá đơn gần đây (giả lập)</h3>
    ${(data.recentInvoices || []).length
      ? `<div class="table-wrap"><table class="admin-table">
          <tr><th>Ngày</th><th>Shop</th><th>Gói</th><th>Số tiền</th><th>Trạng thái</th></tr>
          ${data.recentInvoices.map(i => `<tr><td>${esc(fmtDate(i.createdAt))}</td>
            <td><code>${esc(i.tenantId)}</code></td><td>${esc(i.plan)}</td>
            <td>$${esc(i.amount)} ${esc(i.currency)}</td><td>${esc(i.status)}</td></tr>`).join('')}
        </table></div>`
      : '<p class="muted">Chưa có hoá đơn giả lập nào.</p>'}`;
}

export async function loadBilling() {
  const body = $('billingBody');
  if (!body) return;
  if (!currentUser) {
    body.innerHTML = `<div class="locked-panel">
      <strong>Đăng nhập để xem gói &amp; thanh toán</strong>
      <p class="muted">Bấm “Dùng thử ngay” để có shop riêng và thử nâng gói (giả lập),
        hoặc đăng nhập bằng tài khoản demo/host.</p>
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
