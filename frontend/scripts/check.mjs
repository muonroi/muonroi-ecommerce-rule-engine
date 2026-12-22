#!/usr/bin/env node
/* Syntax-check every frontend source + build script, and enforce the
 * <1000-line module budget that keeps god files from coming back. */
import { execFileSync } from 'node:child_process';
import { readdirSync, readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { findCycleNode } from '../src/graph-cycle.js';

const frontendDir = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const files = [
  ...readdirSync(join(frontendDir, 'src')).filter(f => f.endsWith('.js')).map(f => join('src', f)),
  ...readdirSync(join(frontendDir, 'scripts')).filter(f => f.endsWith('.mjs')).map(f => join('scripts', f))
];
let failed = false;
for (const file of files.sort()) {
  const path = join(frontendDir, file);
  try {
    execFileSync(process.execPath, ['--check', path], { stdio: 'pipe' });
  } catch (e) {
    failed = true;
    console.error(`SYNTAX ${file}\n${e.stderr}`);
  }
  const lines = readFileSync(path, 'utf8').split('\n').length;
  if (lines >= 1000) {
    failed = true;
    console.error(`TOO LONG ${file}: ${lines} lines (budget < 1000)`);
  } else {
    console.log(`ok ${file} (${lines} lines)`);
  }
}
// Regression: every $('id') wired in main.js init must exist in studio.html
// (a missing id throws "Cannot read properties of null (addEventListener)"
// and kills the whole Studio init).
const html = readFileSync(join(frontendDir, 'src', 'studio.html'), 'utf8');
const main = readFileSync(join(frontendDir, 'src', 'main.js'), 'utf8');
for (const m of main.matchAll(/\$\('([A-Za-z0-9]+)'\)(?!\?)/g)) {
  if (!html.includes(`id="${m[1]}"`)) {
    failed = true;
    console.error(`MISSING ID #${m[1]} used in main.js but absent from studio.html`);
  }
}
// Regression: generic run result must not dump raw JSON in the result line
// (it overflowed/cut the panel column); JSON belongs inside the
// "Nâng cao: dữ liệu JSON" <details> only.
const simulation = readFileSync(join(frontendDir, 'src', 'simulation.js'), 'utf8');
const genericFn = simulation.slice(simulation.indexOf('export function genericResultHtml'),
  simulation.indexOf('export function renderCampaignSim'));
const jsonAt = genericFn.indexOf('JSON.stringify(r.record');
if (jsonAt === -1 || jsonAt < genericFn.indexOf('<details')
    || !genericFn.includes('Nâng cao: dữ liệu JSON')) {
  failed = true;
  console.error('GENERIC RESULT: raw record JSON must live inside the <details> block only');
}
// Regression: operator combobox labels are friendly Vietnamese, never the
// raw codes (gte/lte/…); values stay codes.
const utils = readFileSync(join(frontendDir, 'src', 'workflow-utils.js'), 'utf8');
for (const label of ['Bằng', 'Lớn hơn hoặc bằng', 'Nhỏ hơn hoặc bằng', 'Nằm trong danh sách', 'Không trống'])
  if (!utils.includes(`'${label}'`)) {
    failed = true;
    console.error(`OPERATOR LABEL missing friendly Vietnamese label: ${label}`);
  }
if (/\['(eq|ne|gt|gte|lt|lte|contains|in|isEmpty|notEmpty)','\1'\]/.test(utils)) {
  failed = true;
  console.error('OPERATOR LABEL: a raw operator code is used as its own label');
}
// Regression: panel column clamp + horizontal table scroll wrappers.
const css = readFileSync(join(frontendDir, 'src', 'studio.css'), 'utf8');
for (const needle of ['clamp(340px,27vw,430px)', '.table-wrap{overflow-x:auto', '.json-pre{white-space:pre-wrap'])
  if (!css.includes(needle)) {
    failed = true;
    console.error(`CSS missing layout guard: ${needle}`);
  }
// Regression: every backend workflow template key must be reachable from
// the Studio template row (the advanced loop/merge/sub-workflow template
// shipped in the API but had no button, so end users could not open it).
for (const key of ['pricing', 'crud', 'campaign', 'automation', 'schedule', 'advanced', 'blank'])
  if (!html.includes(`data-template="${key}"`)) {
    failed = true;
    console.error(`TEMPLATE BUTTON missing data-template="${key}" in studio.html`);
  }
// Regression: loop-back edge (body -> loop) is valid, not a cycle — the
// advanced template showed a red cycle banner + badge on the loop node
// while simulate succeeded, because the client validator counted the
// body -> loop edge the backend validator excludes. Real cycles (also
// inside a loop body) must still be reported.
const advanced = {
  nodes: [
    {id:'start', type:'trigger'}, {id:'loop', type:'loop'},
    {id:'line', type:'setField'}, {id:'check-a', type:'setField'},
    {id:'check-b', type:'setField'}, {id:'merge', type:'merge'},
    {id:'end', type:'end'}
  ],
  edges: [
    {from:'start', to:'loop'}, {from:'loop', to:'line', kind:'each'},
    {from:'line', to:'loop'}, {from:'loop', to:'check-a', kind:'done'},
    {from:'loop', to:'check-b', kind:'done'}, {from:'check-a', to:'merge'},
    {from:'check-b', to:'merge'}, {from:'merge', to:'end'}
  ]
};
if (findCycleNode(advanced) !== null) {
  failed = true;
  console.error('CYCLE: loop-back edge body -> loop must not be reported as a cycle');
}
const realCycle = {
  nodes: [{id:'a', type:'setField'}, {id:'b', type:'setField'}],
  edges: [{from:'a', to:'b'}, {from:'b', to:'a'}]
};
if (!findCycleNode(realCycle)) {
  failed = true;
  console.error('CYCLE: a real cycle not through a loop must be reported');
}
const bodyCycle = {
  nodes: [
    {id:'loop', type:'loop'}, {id:'x', type:'setField'}, {id:'y', type:'setField'}
  ],
  edges: [
    {from:'loop', to:'x', kind:'each'}, {from:'x', to:'y'},
    {from:'y', to:'x'}, {from:'y', to:'loop'}
  ]
};
if (!findCycleNode(bodyCycle)) {
  failed = true;
  console.error('CYCLE: a cycle inside a loop body must be reported');
}
// Regression (P0 UX): no printed demo/host credentials, embed nav contract,
// readable canvas zoom floor, VND money, no stale Render/sleep wording.
const embed = readFileSync(join(frontendDir, 'src', 'embed.js'), 'utf8');
const util = readFileSync(join(frontendDir, 'src', 'util.js'), 'utf8');
const editor = readFileSync(join(frontendDir, 'src', 'workflow-editor.js'), 'utf8');
const index = readFileSync(join(frontendDir, 'src', 'index.html'), 'utf8');
for (const [name, text] of [['studio.html', html], ['index.html', index]])
  for (const secret of ['Demo@12345', 'Host@12345', 'host@muonroi.com'])
    if (text.includes(secret)) {
      failed = true;
      console.error(`PRINTED CREDENTIAL ${secret} must not appear in ${name}`);
    }
if (!embed.includes("'muonroi-nav'") || !embed.includes('TAB_KEYS')) {
  failed = true;
  console.error('EMBED: postMessage muonroi-nav contract missing from embed.js');
}
// Regression (P4 QA): switchTab is async (dirty-canvas confirm) — the
// muonroi-nav handler must await it through the serial queue and ack only
// after a real switch; acking early / resetting applyingShellNav in a
// sync finally desynced shell sidebar/route when the user cancelled, and
// a second nav during the confirm bypassed it.
if (!embed.includes('await switchTab(tab)') || !embed.includes('enqueueShellNav')
    || !embed.includes("postToShell({type: 'muonroi:tab-changed', tab: currentTab})")) {
  failed = true;
  console.error('EMBED NAV: muonroi-nav must await switchTab via the serial queue and correct the shell route on dirty-confirm cancel');
}
if (!editor.includes('MIN_READABLE_ZOOM = 0.7')) {
  failed = true;
  console.error('CANVAS: readable zoom floor 0.7 missing from workflow-editor.js');
}
if (!util.includes("currency: 'VND'") || !util.includes('Asia/Ho_Chi_Minh')
    || !util.includes('449000') || !util.includes('2490000')) {
  failed = true;
  console.error('FORMAT: VND money / Asia/Ho_Chi_Minh time / plan prices missing from util.js');
}
for (const stale of ['Render →', 'máy chủ ngủ', 'máy chủ đang thức'])
  if (html.includes(stale) || index.includes(stale)) {
    failed = true;
    console.error(`STALE WORDING "${stale}" must not appear in studio/index html`);
  }

// Regression (P1 security/credibility): no dead /swagger link (Swagger is
// Development-only; /api-docs.html is the public docs), no real-looking
// webhook-secret placeholder, JSON view masks secrets, ApiKey probe and
// credential test stay honest (format-only is not "verified").
const apiJs = readFileSync(join(frontendDir, 'src', 'api.js'), 'utf8');
const credentialsJs = readFileSync(join(frontendDir, 'src', 'credentials.js'), 'utf8');
const apiDocs = readFileSync(join(frontendDir, 'src', 'api-docs.html'), 'utf8');
for (const [name, text] of [['studio.html', html], ['index.html', index]])
  if (text.includes('href="/swagger"')) {
    failed = true;
    console.error(`DEAD SWAGGER LINK in ${name}: link /api-docs.html instead`);
  }
if (!html.includes('/api-docs.html') || !index.includes('/api-docs.html')
    || !apiDocs.includes('X-Muonroi-Signature')) {
  failed = true;
  console.error('API DOCS: studio/index must link /api-docs.html with webhook signing docs');
}
for (const file of readdirSync(join(frontendDir, 'src'))) {
  const text = readFileSync(join(frontendDir, 'src', file), 'utf8');
  if (text.includes('whsec_')) {
    failed = true;
    console.error(`REAL-LOOKING SECRET PLACEHOLDER whsec_ in src/${file}`);
  }
}
if (!editor.includes('maskGraphSecrets(S.graph)')
    || !utils.includes('export const SECRET_MASK')
    || !utils.includes('webhookAuthHeaders')) {
  failed = true;
  console.error('SECRET MASKING: JSON view must mask secrets; webhook test must sign HMAC');
}
if (!apiJs.includes('/api/studio/api-key/status')
    || apiJs.includes('Khoá hợp lệ (hoặc')) {
  failed = true;
  console.error('APIKEY PROBE: must use the honest configured/valid probe');
}
if (!credentialsJs.includes('result.verified')
    || !credentialsJs.includes('Chỉ kiểm tra định dạng')) {
  failed = true;
  console.error('CREDENTIAL TEST: format-only result must not read as verified');
}
// Regression (P3 channels): Telegram/Zalo are real channels in the
// notification "Kênh gửi" dropdown (no outbox label), keys are saved only
// at Kết nối & khoá (outbox panel is status-only, no save form), the Zalo
// form carries the refresh trio, Gmail is labelled "Gmail (SMTP)", the
// data table refreshes after Excel/CSV import, and saved/published
// workflow dropdowns refresh after publish.
const dataExchangeJs = readFileSync(join(frontendDir, 'src', 'data-exchange.js'), 'utf8');
const dataJs = readFileSync(join(frontendDir, 'src', 'data.js'), 'utf8');
const workflowsJs = readFileSync(join(frontendDir, 'src', 'workflows.js'), 'utf8');
for (const needle of ["['telegram','Telegram (gửi thật)']",
    "['zalo','Zalo OA (gửi thật)']", "['email','Gmail (SMTP) (gửi thật)']",
    "credentialOptions('telegramCredentials')",
    "credentialOptions('zaloCredentials')"])
  if (!editor.includes(needle)) {
    failed = true;
    console.error(`CHANNEL DROPDOWN missing ${needle} in workflow-editor.js`);
  }
if (editor.includes("['zalo','Zalo (hộp thư đi)']") ||
    utils.includes("'sms','zalo']") ||
    !utils.includes("F('channel','Kênh gửi'")) {
  failed = true;
  console.error('CHANNEL LABEL: Zalo/Telegram must not be labelled outbox; field is "Kênh gửi"');
}
if (/data-nc-(save|delete|send)/.test(dataExchangeJs) ||
    dataExchangeJs.includes('>Lưu khoá<') ||
    !dataExchangeJs.includes('notifyGoCredentials')) {
  failed = true;
  console.error('SINGLE KEY PLACE: outbox panel must be status-only with a link to Kết nối & khoá');
}
for (const needle of ["label: 'Gmail (SMTP)'", 'credZaloRefresh', 'credZaloAppId',
    'credZaloAppSecret', 'credZaloUser', 'data-channel-send'])
  if (!credentialsJs.includes(needle)) {
    failed = true;
    console.error(`CREDENTIALS FORM missing ${needle} in credentials.js`);
  }
if (!dataExchangeJs.includes("muonroi:data-imported") ||
    !dataJs.includes("addEventListener('muonroi:data-imported'")) {
  failed = true;
  console.error('IMPORT REFRESH: data table must reload on muonroi:data-imported');
}
if (!workflowsJs.includes('loadSavedWorkflows(saved.id, saved)') ||
    !workflowsJs.includes('refreshUiOptions(true)')) {
  failed = true;
  console.error('PUBLISH REFRESH: saved/sub-workflow dropdowns must refresh after publish');
}
// Regression (P4-C): gói Free ở Kết nối & khoá không được hiện hướng dẫn
// "dán khoá vào ô…" / ô gửi thử khi form tạo khoá đã khoá theo gói Pro —
// chỉ nói rõ tính năng Pro + nút nâng cấp. Pro vẫn thấy hướng dẫn đầy đủ.
// Đăng xuất phải xoá cả ApiKey gõ tay (muonroi-api-key) khỏi storage.
for (const needle of ['hướng dẫn lấy khoá và ô dán khoá chỉ hiện sau khi nâng Pro',
    'trang này không có ô dán khoá', "querySelectorAll('[data-goto-billing]')"])
  if (!credentialsJs.includes(needle)) {
    failed = true;
    console.error(`FREE CONNECTIONS missing ${needle} in credentials.js`);
  }
if (!apiJs.includes("sessionStorage.removeItem('muonroi-api-key')")) {
  failed = true;
  console.error('LOGOUT CLEANUP: setAuthSession(null) must clear muonroi-api-key');
}
// Regression (P5-C): nhãn trạng thái nhất quán + presence/URL.
// - Dropdown "Đã lưu" gộp bản vừa lưu ngay cả khi list máy chủ chưa kịp
//   gồm nó; badge nháp nói rõ bản đã xuất bản cũ còn đang chạy.
// - Mở mẫu/quy trình phải notifyPresence để tiêu đề shell đổi theo.
// - URL shell quay về tab hiện tại TRƯỚC hộp xác nhận rời nháp.
// - Tổng quan tách đã xuất bản/nháp; Ruleset trống không bảo "xuất bản
//   quy trình trước" (hai thứ khác nhau).
const mainJs = readFileSync(join(frontendDir, 'src', 'main.js'), 'utf8');
const shellJs = readFileSync(join(frontendDir, 'src', 'shell-dashboard.js'), 'utf8');
const ruleDepthJs = readFileSync(join(frontendDir, 'src', 'rule-depth.js'), 'utf8');
for (const needle of ['workflowStatusLabel', 'loadSavedWorkflows(saved.id, saved)',
    'bản v${w.publishedVersion} đã xuất bản đang chạy'])
  if (!workflowsJs.includes(needle)) {
    failed = true;
    console.error(`STATUS LABEL missing ${needle} in workflows.js`);
  }
if ((workflowsJs.match(/notifyPresence\(\);/g) || []).length < 3) {
  failed = true;
  console.error('PRESENCE: loadTemplate/openSavedWorkflow/saveWorkflow must notifyPresence');
}
if (!embed.includes('notifyDirtyConfirmPending')
    || !mainJs.includes('notifyDirtyConfirmPending();')
    || mainJs.indexOf('notifyDirtyConfirmPending();')
       > mainJs.indexOf("title: 'Canvas còn thay đổi chưa lưu'")) {
  failed = true;
  console.error('DIRTY URL: shell route must be corrected before the dirty-confirm dialog opens');
}
if (!shellJs.includes('workflowsPublished') || !shellJs.includes('đã xuất bản ·')) {
  failed = true;
  console.error('DASHBOARD: workflow card must split published/draft counts');
}
if (ruleDepthJs.includes('Xuất bản một quy trình trước')
    || !ruleDepthJs.includes('không tự tạo ruleset tại đây')) {
  failed = true;
  console.error('RULESET EMPTY: must not imply publishing a workflow creates a ruleset');
}
// Regression (P6-B, blind vòng 8):
// - Bộ đơn mẫu là bộ hồi quy so với bản ĐANG CHẠY (compare-published),
//   hiện trong cả wizard lẫn editor, từng case PASS/ĐỔI + chênh tiền.
// - Chặn quota ở giao diện phải báo máy chủ ghi Nhật ký (quota-blocked).
// - Dropdown "Đã lưu" chống race lượt tải cũ + upsert bản vừa lưu ngay,
//   bỏ option phiên bản cũ cùng tên (không còn "v1 · nháp" sau xuất bản v2).
const goldenJs = readFileSync(join(frontendDir, 'src', 'golden-orders.js'), 'utf8');
const promoJs = readFileSync(join(frontendDir, 'src', 'promo-wizard.js'), 'utf8');
for (const needle of ['compare-published', 'So với bản đang chạy thật',
    '>PASS<', '>ĐỔI<', 'grandDelta', 'mountGoldenPanel'])
  if (!goldenJs.includes(needle)) {
    failed = true;
    console.error(`GOLDEN PANEL missing ${needle} in golden-orders.js`);
  }
if (!promoJs.includes('mountGoldenPanel') ||
    !mainJs.includes("mountGoldenPanel($('editorGolden')") ||
    !html.includes('id="editorGolden"')) {
  failed = true;
  console.error('GOLDEN PANEL: must mount in both promo wizard and editor');
}
if (html.indexOf('id="promoGolden"') > html.indexOf('id="promoAutoList"')) {
  failed = true;
  console.error('GOLDEN PANEL: wizard golden section must sit above auto-promotion list, not buried at the bottom');
}
if (!workflowsJs.includes('/api/studio/workflows/quota-blocked')) {
  failed = true;
  console.error('QUOTA AUDIT: client-side quota block must report to server for Nhật ký');
}
for (const needle of ['savedListSeq', 'myListSeq', 'upsertSavedOption(justSaved)',
    'o.dataset.wfName === saved.name'])
  if (!workflowsJs.includes(needle)) {
    failed = true;
    console.error(`PUBLISH LABEL missing ${needle} in workflows.js`);
  }
if (!simulation.includes('chưa có bước <b>Coupon</b>') ||
    !simulation.includes("source === 'promotion-wizard'")) {
  failed = true;
  console.error('COUPON PRESET: VIP+WELCOME10 hint must explain coupon step / wizard graph');
}
process.exit(failed ? 1 : 0);
