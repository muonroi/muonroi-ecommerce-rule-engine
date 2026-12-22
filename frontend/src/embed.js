/* Muonroi Studio — island contract với shell Angular (Freya host), hợp nhất
 * P1 từ hai bản: contract giàu (theme/focus/presence/auth-expired/Esc/toast)
 * của worker shell/island + đủ tab billing/credentials của cây tích hợp.
 *
 * Khi Studio chạy trong iframe của shell (/studio.html?embed=1&tab=<tab>):
 * - Shell là nơi DUY NHẤT giữ banner dùng thử, sidebar, topbar và nút
 *   đăng xuất. Island ẩn chrome của chính nó (mu-app-shell focus +
 *   body.embed-mode/html.embed trong studio.css), không tự mở dialog
 *   đăng nhập và không tự đăng xuất.
 * - Shell -> island (postMessage, cùng origin):
 *     {type:'muonroi-nav', tab}          đổi tab legacy
 *     {type:'muonroi:set-theme', dark}   đồng bộ sáng/tối
 *     {type:'muonroi:set-focus', focus}  vào/thoát focus mode
 *     {type:'muonroi:dismiss-toast'}     xoá toast của trang trước
 *     {type:'muonroi:escape'}            phím Esc khi focus ở shell
 * - Island -> shell:
 *     {type:'muonroi-ready', embed:true} island sẵn sàng
 *     {type:'muonroi-nav-ack', tab}      đã chuyển thật theo lệnh shell
 *                                        (sau dirty-confirm, không gửi sớm)
 *     {type:'muonroi:tab-changed', tab}  người dùng tự đổi tab trong island,
 *                                        hoặc sửa route/sidebar shell khi
 *                                        huỷ dirty-confirm của lệnh shell
 *                                        (tab = tab island đang ở thật)
 *     {type:'muonroi:focus-changed', focus}
 *     {type:'muonroi:presence', tab, workflowId, workflowName}
 *     {type:'muonroi:auth-expired'}      /api/auth/me trả 401 thật
 *     {type:'muonroi:plan-changed', planName, planKey}  đổi gói xong
 * Query string lạ (utm_source, ...) bị bỏ qua: chỉ đọc embed/tab/theme,
 * không bao giờ coi là lệnh đăng xuất hay đổi route.
 * Ngoài chế độ nhúng, postMessage điều hướng bị bỏ qua hoàn toàn.
 */
import { S } from './state.js';
import { $, dismissToast } from './util.js';

export const TAB_KEYS = ['dashboard', 'workflow', 'data', 'pdf', 'runs',
  'logs', 'outbox', 'billing', 'credentials', 'admin', 'advanced'];
export const KNOWN_TABS = TAB_KEYS;

const params = new URLSearchParams(location.search);
export const isEmbed = ['1', 'true', 'yes'].includes(
  String(params.get('embed') || '').toLowerCase());
export const embedInitialTab = TAB_KEYS.includes(params.get('tab'))
  ? params.get('tab') : null;

let currentTab = embedInitialTab || 'dashboard';
// Đang áp dụng lệnh điều hướng từ shell: không echo tab-changed ngược lại
// (echo làm shell nhảy route, vd tab admin của "Nâng cao" bị kéo về
// "Người dùng & shop" và sidebar highlight sai trang).
let applyingShellNav = false;

export function getCurrentTab() { return currentTab; }

function postToShell(message) {
  if (!isEmbed || window.parent === window) return;
  window.parent.postMessage(message, location.origin);
}

/** Áp dụng sáng/tối cho island (class app-dark giống hệt shell Angular). */
export function applyTheme(dark) {
  document.documentElement.classList.toggle('app-dark', !!dark);
  document.documentElement.style.colorScheme = dark ? 'dark' : 'light';
}

/** Báo shell focus mode đổi (main.js gọi khi toggle/Esc/fullscreen sync). */
export function notifyFocusChanged(focus) {
  postToShell({type: 'muonroi:focus-changed', focus: !!focus});
}

/**
 * Presence phải đúng workflow ĐANG sửa: luôn gửi kèm id (null khi là mẫu
 * chưa lưu) + tên trên canvas hiện tại và tab hiện tại; mở mẫu/quy trình
 * khác phải gọi notifyPresence ngay để shell đổi tiêu đề, không giữ tên cũ.
 */
export function notifyPresence() {
  const saved = S.lastSavedWorkflow;
  // Tên đang sửa trên canvas là nguồn thật cho tiêu đề shell: mẫu chưa
  // lưu (id null) vẫn gửi tên mẫu, quy trình đã lưu mà đang gõ tên mới
  // thì gửi tên đang gõ — không giữ tên quy trình cũ (P5-C).
  const canvasName = $('wfName')?.value?.trim();
  postToShell({
    type: 'muonroi:presence',
    tab: currentTab,
    workflowId: saved?.id ?? null,
    workflowName: canvasName || saved?.name || null
  });
}

/**
 * Hộp xác nhận rời canvas nháp sắp mở: báo shell quay URL/sidebar về tab
 * hiện tại NGAY, trước khi người dùng quyết định — URL không được đổi
 * sang trang đích trong lúc còn đang hỏi (blind vòng 6). Người dùng
 * đồng ý thì switchTab/ack đưa shell sang tab đích như thường; huỷ thì
 * shell đã ở đúng tab thật sẵn. Shell không echo muonroi-nav cho lệnh
 * sửa route này (đã đặt currentTab trước khi navigate).
 */
export function notifyDirtyConfirmPending() {
  postToShell({type: 'muonroi:tab-changed', tab: currentTab});
}

/** Gọi từ switchTab sau khi tab đã đổi thật. */
export function onTabChanged(tab) {
  const changed = tab !== currentTab;
  currentTab = tab;
  if (changed) dismissToast(); // toast của trang trước không treo qua trang mới
  if (!applyingShellNav) postToShell({type: 'muonroi:tab-changed', tab});
  notifyPresence();
}

export function notifyAuthExpired() {
  postToShell({type: 'muonroi:auth-expired'});
}

/** Đổi gói xong: shell Angular cập nhật nhãn gói ở header ngay. */
export function notifyPlanChanged(planNameVi, planKey) {
  postToShell({type: 'muonroi:plan-changed', planName: planNameVi, planKey});
  window.dispatchEvent(new CustomEvent('muonroi-plan', {
    detail: {planName: planNameVi, planKey}
  }));
}

/* Lệnh nav từ shell chạy TUẦN TỰ qua hàng đợi: switchTab nay async (hỏi
 * xác nhận khi rời Quy trình mà canvas còn nháp chưa lưu). Lệnh thứ hai
 * tới lúc hộp xác nhận đang mở phải chờ lệnh đầu xong — chạy song song
 * sẽ bỏ qua xác nhận rồi lệnh đầu resolve kéo island về tab cũ. */
let shellNavQueue = Promise.resolve();
let queuedShellNavs = 0; // số lệnh đang chờ sau lệnh đang chạy

async function applyShellNav(switchTab, tab) {
  dismissToast();
  // Giữ applyingShellNav suốt thời gian chờ xác nhận, không reset ngay:
  // onTabChanged chỉ chạy khi chuyển thật và không echo tab-changed.
  applyingShellNav = true;
  try { await switchTab(tab); } catch { /* coi như chưa chuyển */ }
  finally { applyingShellNav = false; }
  if (currentTab === tab) {
    // Chỉ ack khi island đã ở đúng tab shell yêu cầu.
    postToShell({type: 'muonroi-nav-ack', tab});
  } else if (queuedShellNavs === 0) {
    // Người dùng chọn "Ở lại lưu trước" (hoặc chuyển lỗi): island vẫn ở
    // currentTab trong khi route/sidebar shell đã sang tab đích. Gửi
    // tab-changed sửa để shell quay về tab thật; shell đặt currentTab
    // trước khi navigate nên không echo muonroi-nav ngược lại.
    postToShell({type: 'muonroi:tab-changed', tab: currentTab});
  }
  // Còn lệnh nav mới đang chờ: chưa sửa route vội (shell đang ở route
  // của lệnh mới nhất) — lệnh đó sẽ ack/sửa khi nó kết thúc.
  notifyPresence();
}

function enqueueShellNav(switchTab, tab) {
  queuedShellNavs++;
  const run = async () => {
    queuedShellNavs--;
    await applyShellNav(switchTab, tab);
  };
  // run ở cả hai nhánh: một lệnh lỗi không được làm kẹt hàng đợi.
  shellNavQueue = shellNavQueue.then(run, run);
}

/**
 * Khởi tạo phía island. hooks: {setFocus(focus), escape()} từ main.js
 * (focus/Esc thật nằm ở main để dùng chung standalone + island).
 */
export function initEmbed(switchTab, hooks = {}) {
  const theme = params.get('theme');
  if (theme === 'dark' || theme === 'light') applyTheme(theme === 'dark');
  else if (isEmbed) {
    // Shell chưa kịp gửi set-theme thì theo lựa chọn đã lưu của shell.
    try { applyTheme(localStorage.getItem('muonroi-theme') === 'dark'); } catch { /* bỏ qua */ }
  }
  if (!isEmbed) return;
  document.documentElement.classList.add('embed');
  document.body.classList.add('embed-mode');
  // Shell focus attribute hides sidebar + topbar (see studio.css/main.js:
  // studio focus mode is tracked separately so Esc never reveals them).
  const shell = document.getElementById('appShell');
  // Attribute, not the focusMode property: the element may not be upgraded
  // yet, and an own property would shadow the component's accessor.
  if (shell) shell.setAttribute('focus', '');
  window.addEventListener('message', event => {
    if (event.origin !== location.origin) return;
    const data = event.data;
    if (!data || typeof data.type !== 'string') return;
    switch (data.type) {
      case 'muonroi-nav': {
        if (!TAB_KEYS.includes(data.tab)) return;
        enqueueShellNav(switchTab, data.tab);
        break;
      }
      case 'muonroi:set-theme':
        applyTheme(!!data.dark);
        break;
      case 'muonroi:set-focus':
        hooks.setFocus?.(!!data.focus);
        break;
      case 'muonroi:dismiss-toast':
        dismissToast();
        break;
      case 'muonroi:escape':
        hooks.escape?.();
        break;
      default:
        break;
    }
  });
  postToShell({type: 'muonroi-ready', embed: true});
}
