/* Muonroi Studio — API access via @muonroi/ui-engine-client + ApiKey field.
   Backend calls go through the typed client SDK (contract, license,
   activation, workflows, runs, logs, PDF templates); api() below is the
   generic escape hatch for endpoints the SDK does not model yet (dynamic
   CRUD, campaigns, pricing simulation, AI builder). User-facing strings
   stay Vietnamese. */
import { createMuonroiClient } from '@muonroi/ui-engine-client';
import { S } from './state.js';
import { $, toast } from './util.js';

/** User session (login) storage: sessionStorage only, cleared on logout. */
export function authToken() {
  return sessionStorage.getItem('muonroi-auth-token') || undefined;
}
export function setAuthSession(token, user) {
  if (token) {
    sessionStorage.setItem('muonroi-auth-token', token);
    sessionStorage.setItem('muonroi-auth-user', JSON.stringify(user || {}));
  } else {
    sessionStorage.removeItem('muonroi-auth-token');
    sessionStorage.removeItem('muonroi-auth-user');
    // ApiKey gõ tay cũng là trạng thái phiên: đăng xuất phải xoá, nếu
    // không lần Dùng thử sau vẫn mang khoá của phiên/shop cũ.
    sessionStorage.removeItem('muonroi-api-key');
    try { localStorage.removeItem('muonroi-api-key'); } catch { /* bị chặn thì bỏ qua */ }
  }
}

/** Fresh client per call so an ApiKey typed into the field applies at once. */
export function client() {
  return createMuonroiClient({
    baseUrl: location.origin,
    authToken: authToken(),
    apiKey: $('apiKey')?.value.trim() || undefined,
    locale: 'vi'
  });
}

/**
 * Generic request helper kept for un-modelled endpoints. Same contract as
 * the old hand-rolled fetch wrapper: resolves with the parsed JSON body,
 * throws an Error carrying .status and .data (the parsed error body).
 * The SDK error exposes the body as .body; mirror it onto .data so the
 * existing validation/trace rendering keeps working unchanged.
 */
export async function api(path, options = {}) {
  try {
    return await client().request({
      method: options.method || 'GET',
      path,
      headers: options.headers,
      body: options.body ? JSON.parse(options.body) : undefined
    });
  } catch (e) {
    if (e && e.data === undefined) e.data = e.body ?? null;
    throw e;
  }
}

/** Tenant của phiên hiện tại: khách dùng thử/demo theo tài khoản của họ;
    host admin và khách chưa đăng nhập xem shop mẫu "default". Máy chủ vẫn
    ép scope theo phiên, đây chỉ để giao diện gửi đúng tenant. */
export function currentTenantId() {
  const tenant = sessionTenantId();
  return !tenant || tenant === 'host' ? 'default' : tenant;
}

function sessionTenantId() {
  try {
    return JSON.parse(sessionStorage.getItem('muonroi-auth-user') || 'null')?.tenantId || undefined;
  } catch { return undefined; }
}

/**
 * Dynamic panel/admin options (decision tables, PDF templates, editions,
 * permissions) from client().uiOptions(tenantId), cached in S.uiOptions.
 * Silent fallback: an older SDK without uiOptions, or a failed request,
 * keeps the previous cache (or null) and the UI uses built-in options.
 */
export async function loadUiOptions(tenantId, {force = false} = {}) {
  const tid = tenantId ?? sessionTenantId();
  if (!force && S.uiOptions && S.uiOptionsTenantId === (tid || null)) return S.uiOptions;
  try {
    const sdk = client();
    if (typeof sdk.uiOptions !== 'function') return S.uiOptions;
    const options = await sdk.uiOptions(tid || undefined);
    if (options) {
      S.uiOptions = options;
      S.uiOptionsTenantId = tid || null;
    }
  } catch { /* keep cache / built-in fallbacks */ }
  return S.uiOptions;
}

/** Headers for the blob downloads that still use fetch directly
 *  (they need response headers such as X-Pdf-Page-Count). */
export function apiHeaders() {
  const headers = {'Content-Type': 'application/json'};
  const key = $('apiKey')?.value.trim();
  if (key) headers['X-Api-Key'] = key;
  const token = authToken();
  if (token) headers['Authorization'] = 'Bearer ' + token;
  return headers;
}

// ApiKey field: applies immediately, kept only for this browser session.
export function initApiKeyField() {
  const input = document.getElementById('apiKey');
  if (!input) return;
  const status = document.getElementById('apiKeyStatus');
  const saved = sessionStorage.getItem('muonroi-api-key');
  if (saved) { input.value = saved; if (status) status.textContent = 'Đã áp dụng khoá cho phiên này.'; }
  input.addEventListener('input', () => {
    const v = input.value.trim();
    if (v) sessionStorage.setItem('muonroi-api-key', v); else sessionStorage.removeItem('muonroi-api-key');
    if (status) status.textContent = v ? 'Đã áp dụng khoá cho phiên này — không cần lưu.' : '';
  });
  // Honest probe: the server answers configured/valid for exactly this
  // key (no login session is sent, so a signed-in browser can never make
  // a fake key look valid, and "server has no ApiKey" is reported as
  // not-verified instead of "valid").
  input.addEventListener('blur', async () => {
    const v = input.value.trim();
    if (!v || !status) return;
    status.textContent = 'Đang kiểm chứng khoá với máy chủ…';
    try {
      const res = await fetch('/api/studio/api-key/status',
        {headers: {'X-Api-Key': v}});
      if (!res.ok) throw new Error('probe ' + res.status);
      const probe = await res.json();
      status.textContent = !probe.configured
        ? 'Máy chủ chưa bật ApiKey nên khoá này không được kiểm chứng và không cần thiết — cứ đăng nhập như bình thường, bạn có thể xoá khoá khỏi ô này.'
        : probe.valid
          ? 'Đã kiểm chứng với máy chủ: khoá ApiKey đúng.'
          : 'Máy chủ từ chối khoá này: đây không phải ApiKey của máy chủ. Hãy dán đúng giá trị biến môi trường ApiKey (không phải AgentApiKey, không phải mật khẩu đăng nhập).';
    } catch {
      status.textContent = 'Chưa kiểm chứng được khoá với máy chủ (mạng/máy chủ chưa phản hồi) — chưa thể nói khoá đúng hay sai.';
    }
  });
}

// 401 guidance: open + highlight the ApiKey field instead of a bare English error.
export function handleApiKeyError(e, action) {
  if (e?.status !== 401) { toast(action + ': ' + e.message); return; }
  if (!authToken()) {
    toast(action + ': bạn cần đăng nhập trước (bấm “Dùng thử ngay” hoặc “Đăng nhập” ở góc trên), rồi thử lại.', 8000);
    document.getElementById('loginBtn')?.click();
    return;
  }
  toast(action + ': phiên đăng nhập đã hết hạn hoặc khoá ApiKey chưa đúng. ' +
    'Hãy đăng nhập lại, hoặc mở mục “Nâng cao: khoá API” ở cột trái để dán ApiKey.', 8000);
  const details = $('apiKeyDetails'), input = $('apiKey'), status = $('apiKeyStatus');
  if (details) { details.open = true; details.classList.add('api-key-highlight');
    setTimeout(() => details.classList.remove('api-key-highlight'), 4000);
    details.scrollIntoView({behavior: 'smooth', block: 'center'}); }
  if (status) status.textContent = 'Khoá chưa đúng: dán giá trị ApiKey trong biến môi trường của máy chủ (không phải AgentApiKey).';
  input?.focus(); input?.select();
}

/* Activation (Phase 3): badge from the SDK activation status; the
   short-lived token is fetched once via the SDK (which caches it until
   shortly before expiry) and kept in memory only (never localStorage) as
   window.__muonroiActivation for future licensed UI components. The raw
   backend payload is stored so the shape matches the pre-SDK code. */
export async function loadUiActivation() {
  const badge = $('licenseBadge');
  try {
    const sdk = client();
    const [status, license] = await Promise.all([
      sdk.activationStatus(),
      sdk.licenseStatus().catch(() => null)
    ]);
    if (license) window.__muonroiLicense = license;
    badge.textContent = status.scope === 'ui-components'
      ? `Bản quyền hệ thống: ${status.tier}`
      : 'Bản quyền hệ thống: Miễn phí';
    badge.title = status.scope === 'ui-components'
      ? 'Bản quyền hệ thống hợp lệ (khác với gói đăng ký của shop)'
      : 'Chưa có bản quyền thương mại — Studio vẫn dùng đầy đủ tính năng cơ bản';
    // Activation token requires login; anonymous visitors only see the badge.
    if (authToken()) {
      window.__muonroiActivation = (await sdk.activationToken()).raw;
    } else {
      window.__muonroiActivation = undefined;
      if (status.scope === 'ui-components')
        badge.title = 'Đăng nhập để kích hoạt bản quyền hệ thống cho shop của bạn';
    }
  } catch { badge.textContent = 'Bản quyền hệ thống: Miễn phí'; }
}
