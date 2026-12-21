/* Muonroi Studio — chế độ nhúng (?embed=1) cho host bên ngoài (vd Angular
   Freya) bọc khung điều hướng của họ quanh Studio.
   Khi nhúng: ẩn sidebar/topbar của shell, hàng tab, tiêu đề trùng lặp và
   không tự mở hộp đăng nhập; host chuyển mục bằng postMessage
   {type: 'muonroi-nav', tab: '<key>'} với key trong TAB_KEYS bên dưới.
   Studio trả lời {type: 'muonroi-ready', embed: true} khi sẵn sàng và
   {type: 'muonroi-nav-ack', tab} sau mỗi lần chuyển mục thành công.
   Ngoài chế độ nhúng, postMessage điều hướng bị bỏ qua hoàn toàn. */

export const TAB_KEYS = ['dashboard', 'workflow', 'data', 'pdf', 'runs',
  'logs', 'outbox', 'billing', 'credentials', 'admin'];

const params = new URLSearchParams(location.search);
export const isEmbed = ['1', 'true', 'yes'].includes(
  String(params.get('embed') || '').toLowerCase());
export const embedInitialTab = TAB_KEYS.includes(params.get('tab'))
  ? params.get('tab') : null;

export function initEmbed(switchTab) {
  if (!isEmbed) return;
  document.body.classList.add('embed-mode');
  // Shell focus attribute hides sidebar + topbar (see studio.css/main.js:
  // studio focus mode is tracked separately so Esc never reveals them).
  const shell = document.getElementById('appShell');
  // Attribute, not the focusMode property: the element may not be upgraded
  // yet, and an own property would shadow the component's accessor.
  if (shell) shell.setAttribute('focus', '');
  window.addEventListener('message', event => {
    const data = event.data;
    if (!data || data.type !== 'muonroi-nav') return;
    if (!TAB_KEYS.includes(data.tab)) return;
    switchTab(data.tab);
    if (event.origin && event.origin !== 'null')
      event.source?.postMessage(
        {type: 'muonroi-nav-ack', tab: data.tab}, event.origin);
  });
  if (window.parent !== window)
    window.parent.postMessage({type: 'muonroi-ready', embed: true}, '*');
}
