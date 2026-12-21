/* Muonroi Studio — Rule depth control plane (admin tab card).
   Dynamic rulesets published to the Muonroi Runtime (signed, hot-reload):
   list rulesets, view versions, approve/reject pending versions, activate
   (rollback), start/stop canary, run deterministic proliferation scenarios,
   and shadow-compare AuthZ permissions. All calls go through api() so the
   session token rides along; the server re-checks permissions and answers
   with friendly Vietnamese errors. */
import { api, currentTenantId } from './api.js';
import { $, esc, toast } from './util.js';

let rulesets = [];
let selected = '';
let versions = null;
let busy = false;

function errorText(e) {
  if (e?.status === 401) return 'Bạn cần đăng nhập để dùng mục này (có sẵn tài khoản demo).';
  if (e?.status === 403) return 'Tài khoản của bạn chưa có quyền cho thao tác này. Hãy nhờ quản trị shop thực hiện.';
  return e?.data?.error || e?.message || 'Máy chủ chưa phản hồi. Hãy thử lại sau ít phút.';
}

async function call(path, options) {
  return api(path, options);
}

function statusLabel(v) {
  if (v.isActive) return '<span class="status-badge ok">Đang chạy</span>';
  const map = {
    pending: '<span class="status-badge warn">Chờ duyệt</span>',
    rejected: '<span class="status-badge bad">Đã từ chối</span>',
    approved: '<span class="status-badge">Đã duyệt</span>',
    active: '<span class="status-badge ok">Đang chạy</span>',
    draft: '<span class="status-badge">Bản nháp</span>',
    superseded: '<span class="status-badge">Bản cũ</span>'
  };
  return map[v.controlStatus] || `<span class="status-badge">${esc(v.controlStatus || '')}</span>`;
}

function render() {
  const body = $('ruleDepthBody');
  if (!body) return;
  const versionRows = (versions?.versions || []).map(v => `
    <tr>
      <td>v${esc(v.version)}</td>
      <td>${statusLabel(v)}</td>
      <td>${esc(v.submittedBy || '—')}</td>
      <td>${v.canaryTenantId || v.canaryPercent != null
        ? `Canary: ${esc(v.canaryTenantId || (v.canaryPercent + '% tenant'))}` : '—'}</td>
      <td class="row-actions">
        ${v.controlStatus === 'pending' ? `
          <button class="btn secondary small" data-rd="approve" data-v="${v.version}" ${busy ? 'disabled' : ''}>Duyệt &amp; chạy</button>
          <button class="btn secondary small" data-rd="reject" data-v="${v.version}" ${busy ? 'disabled' : ''}>Từ chối</button>` : ''}
        ${!v.isActive && v.controlStatus !== 'pending' && v.controlStatus !== 'rejected' ? `
          <button class="btn secondary small" data-rd="activate" data-v="${v.version}" ${busy ? 'disabled' : ''}>Kích hoạt / rollback</button>
          <button class="btn secondary small" data-rd="canary" data-v="${v.version}" ${busy ? 'disabled' : ''}>Chạy thử canary</button>` : ''}
        ${v.canaryTenantId || v.canaryPercent != null ? `
          <button class="btn secondary small" data-rd="promote" data-v="${v.version}" ${busy ? 'disabled' : ''}>Promote canary</button>
          <button class="btn secondary small" data-rd="canary-rollback" data-v="${v.version}" ${busy ? 'disabled' : ''}>Huỷ canary</button>` : ''}
      </td>
    </tr>`).join('');
  body.innerHTML = `
    <div class="dash-toolbar">
      <label>Ruleset động
        <select id="rdRuleset" class="inline-select">
          ${rulesets.length
            ? rulesets.map(name =>
              `<option value="${esc(name)}" ${name === selected ? 'selected' : ''}>${esc(name)}</option>`).join('')
            : '<option value="">(chưa có ruleset nào)</option>'}
        </select>
      </label>
      <button class="btn secondary small" id="rdRefresh" type="button" ${busy ? 'disabled' : ''}>Tải lại</button>
      <button class="btn secondary small" id="rdProliferate" type="button" ${busy || !selected ? 'disabled' : ''}>Sinh kịch bản kiểm thử tự động</button>
      <button class="btn secondary small" id="rdAuthz" type="button" ${busy ? 'disabled' : ''}>Đối chiếu phân quyền AuthZ</button>
    </div>
    ${selected
      ? `<table class="data-table"><thead><tr>
           <th>Phiên bản</th><th>Trạng thái</th><th>Người gửi</th><th>Canary</th><th></th>
         </tr></thead><tbody>${versionRows || '<tr><td colspan="5">Chưa có phiên bản.</td></tr>'}</tbody></table>`
      : '<p class="muted">Chưa có ruleset động nào cho shop này. Xuất bản một quy trình qua API ' +
        'POST /api/rule-depth/rulesets/publish (hoặc chạy shadow-run) rồi tải lại.</p>'}
    <div id="rdResult"></div>`;
  $('rdRefresh')?.addEventListener('click', () => loadRuleDepth());
  $('rdRuleset')?.addEventListener('change', e => { selected = e.target.value; loadVersions(); });
  $('rdProliferate')?.addEventListener('click', proliferate);
  $('rdAuthz')?.addEventListener('click', authzCheck);
  body.querySelectorAll('[data-rd]').forEach(btn =>
    btn.addEventListener('click', () => act(btn.dataset.rd, Number(btn.dataset.v))));
}

async function loadVersions() {
  if (!selected) { versions = null; render(); return; }
  try {
    versions = await call(
      `/api/rule-depth/rulesets/${encodeURIComponent(selected)}/versions?tenantId=${encodeURIComponent(currentTenantId())}`);
  } catch (e) {
    toast(errorText(e));
    versions = null;
  }
  render();
}

export async function loadRuleDepth() {
  const body = $('ruleDepthBody');
  if (!body) return;
  body.innerHTML = '<p class="muted">Đang tải ruleset động từ máy chủ…</p>';
  try {
    const result = await call(
      `/api/rule-depth/rulesets?tenantId=${encodeURIComponent(currentTenantId())}`);
    rulesets = result.rulesets || [];
    if (!rulesets.includes(selected)) selected = rulesets[0] || '';
  } catch (e) {
    body.innerHTML = `<p class="muted">${esc(errorText(e))}</p>`;
    return;
  }
  await loadVersions();
}

async function act(action, version) {
  if (busy || !selected) return;
  busy = true; render();
  const base = `/api/rule-depth/rulesets/${encodeURIComponent(selected)}/versions/${version}`;
  const tenant = `?tenantId=${encodeURIComponent(currentTenantId())}`;
  try {
    if (action === 'approve' || action === 'reject')
      await call(`${base}/decide${tenant}`, {
        method: 'POST',
        body: JSON.stringify({approve: action === 'approve', reason: ''})
      });
    else if (action === 'activate')
      await call(`${base}/activate${tenant}`, {method: 'POST', body: '{}'});
    else if (action === 'canary') {
      const percent = Number(prompt(
        'Chạy thử canary cho bao nhiêu % tenant? (1-100, để trống = chỉ shop hiện tại)', '10'));
      await call(`${base}/canary${tenant}`, {
        method: 'POST',
        body: JSON.stringify(Number.isFinite(percent) && percent > 0
          ? {canaryPercent: Math.min(100, percent)}
          : {canaryTenantId: currentTenantId()})
      });
    } else if (action === 'promote')
      await call(`${base}/canary/promote${tenant}`, {method: 'POST', body: '{}'});
    else if (action === 'canary-rollback')
      await call(`${base}/canary/rollback${tenant}`, {method: 'POST', body: '{}'});
    toast('Đã thực hiện. Bản mới có hiệu lực ngay, không cần khởi động lại.');
  } catch (e) {
    toast(errorText(e));
  } finally {
    busy = false;
    await loadVersions();
  }
}

async function proliferate() {
  if (busy || !selected) return;
  busy = true; render();
  try {
    const result = await call(
      `/api/rule-depth/rulesets/${encodeURIComponent(selected)}/proliferate?tenantId=${encodeURIComponent(currentTenantId())}`,
      {method: 'POST', body: '{}'});
    const el = $('rdResult');
    if (el) el.innerHTML = `
      <p><strong>Kịch bản kiểm thử tự động:</strong> ${esc(result.executedOk)}/${esc(result.total)}
      chạy được qua Runtime thật. ${esc(result.noteVi || '')}</p>
      <ul>${(result.scenarios || []).slice(0, 10).map(s =>
        `<li>${s.executed ? 'Đạt' : 'Lỗi'} — ${esc(s.name)}: ${esc(s.detail || '')}</li>`).join('')}</ul>`;
  } catch (e) {
    toast(errorText(e));
  } finally {
    busy = false;
  }
}

async function authzCheck() {
  if (busy) return;
  busy = true; render();
  try {
    const result = await call('/api/rule-depth/authz/evaluate',
      {method: 'POST', body: '{}'});
    const el = $('rdResult');
    if (el) el.innerHTML = `
      <p><strong>Đối chiếu AuthZ:</strong> ${esc(result.mismatches)} quyền lệch giữa
      cổng phiên đăng nhập và rule AuthZ (${esc(result.mode)}).</p>
      <ul>${(result.permissions || []).map(p =>
        `<li>${esc(p.labelVi)} (${esc(p.permission)}): phiên=${p.sessionAllowed ? 'cho phép' : 'chặn'},
         AuthZ=${p.authzAllowed ? 'cho phép' : 'chặn'}${p.match ? '' : ' — LỆCH'}</li>`).join('')}</ul>`;
  } catch (e) {
    toast(errorText(e));
  } finally {
    busy = false;
  }
}
