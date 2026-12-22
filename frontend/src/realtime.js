/* Muonroi Studio — realtime presence + run progress (SignalR /hubs/studio).
   Tenant-scoped by the server from the session; guest demo sessions each own
   a tenant so they never see each other. User-facing strings stay Vietnamese. */
import * as signalR from '@microsoft/signalr';
import { S } from './state.js';
import { authToken } from './api.js';
import { $, esc, toast } from './util.js';
import { icon } from './icons.js';

let connection = null;
let currentTab = 'dashboard';
const liveNodeStates = {};

function myDisplayName() {
  try {
    return JSON.parse(sessionStorage.getItem('muonroi-auth-user') || 'null')?.displayName || '';
  } catch { return ''; }
}

function renderPresence(users) {
  S.presenceUsers = users || [];
  const bar = $('presenceBar');
  if (bar) {
    bar.users = S.presenceUsers;
    bar.currentWorkflow = $('wfName')?.value.trim() || '';
  }
}

function showConflictBanner(event) {
  const banner = $('rtBanner');
  if (!banner) return;
  banner.innerHTML =
    `<strong>${icon('alert', 15)} Quy trình này vừa được ${esc(event.savedByName || 'người khác')} ` +
    `lưu thành phiên bản ${event.version}.</strong> Bản bạn đang sửa là phiên bản cũ hơn — ` +
    `nếu lưu tiếp, hệ thống sẽ chặn để tránh ghi đè. ` +
    `<button class="btn secondary small" id="rtReload">Tải bản mới nhất (v${event.version})</button> ` +
    `<button class="btn secondary small" id="rtDismiss">Để sau</button>`;
  banner.hidden = false;
  $('rtDismiss').addEventListener('click', () => { banner.hidden = true; });
  $('rtReload').addEventListener('click', async () => {
    const { openSavedWorkflow } = await import('./workflows.js');
    banner.hidden = true;
    await openSavedWorkflow(event.workflowId);
  });
}

function renderRunLive(html) {
  const box = $('runLive');
  if (box) { box.innerHTML = html; box.hidden = false; }
}

export function setPresenceContext(tab) {
  currentTab = tab;
  sendPresence();
}

function sendPresence() {
  if (!connection || connection.state !== signalR.HubConnectionState.Connected) return;
  const name = $('wfName')?.value.trim() || null;
  const mode = currentTab === 'workflow' ? 'editing' : 'viewing';
  connection.invoke('SetPresence', currentTab === 'workflow' ? name : null, mode)
    .catch(() => { /* presence is best-effort */ });
  const bar = $('presenceBar');
  if (bar) bar.currentWorkflow = name || '';
}

export async function initRealtime() {
  if (!authToken() || connection) return;
  connection = new signalR.HubConnectionBuilder()
    .withUrl('/hubs/studio', { accessTokenFactory: () => authToken() || '' })
    .withAutomaticReconnect([0, 2000, 5000, 10000, 30000])
    .configureLogging(signalR.LogLevel.Warning)
    .build();

  connection.on('presenceChanged', event => renderPresence(event.users));
  connection.on('workflowSaved', event => {
    const mine = ($('wfName')?.value.trim() || '') === event.name;
    if (!mine) return;
    if (S.loadedWorkflowVersion != null && event.version > S.loadedWorkflowVersion &&
        event.savedByName && event.savedByName !== myDisplayName())
      showConflictBanner(event);
  });
  connection.on('runStarted', event => {
    for (const k of Object.keys(liveNodeStates)) delete liveNodeStates[k];
    const triggerLabel = {webhook:'webhook từ hệ thống khác', schedule:'theo lịch',
      manual:'chạy tay', campaign:'campaign', crud:'quy tắc dữ liệu',
      'data-create':'đơn/dữ liệu mới trong Dữ liệu (tạo tay)',
      'data-import':'đơn/dữ liệu mới trong Dữ liệu (nhập Excel/CSV)'}[event.triggerType]
      || event.triggerType;
    renderRunLive(`<strong>${icon('play', 14)} Đang chạy “${esc(event.workflowName)}” ` +
      `(${esc(triggerLabel)})…</strong><ul class="run-live-steps"></ul>`);
  });
  connection.on('runProgress', event => {
    liveNodeStates[event.nodeId] = event.status;
    const canvas = $('wfCanvas');
    if (canvas) { canvas.nodeStates = { ...liveNodeStates }; canvas.highlightNode?.(event.nodeId); }
    const list = document.querySelector('#runLive .run-live-steps');
    if (list) {
      const label = event.status === 'error' ? 'lỗi'
        : event.status === 'skipped' ? 'bỏ qua' : 'đã chạy';
      list.insertAdjacentHTML('beforeend',
        `<li><span class="run-badge ${event.status === 'error' ? 'error' : event.status === 'skipped' ? 'skipped' : 'ok'}">${label}</span> ` +
        `${esc(event.label)} <span class="muted">${Math.round(event.durationMs)} ms</span></li>`);
    }
  });
  connection.on('runCompleted', event => {
    const ok = event.status === 'success';
    renderRunLive(
      `<strong>${icon(ok ? 'checkCircle' : 'alert', 14)} “${esc(event.workflowName)}” ` +
      `${ok ? 'chạy xong thành công' : 'chạy xong: ' + esc(event.status)} ` +
      `(${Math.round(event.durationMs)} ms).</strong>` +
      (event.error ? ` <span class="muted">${esc(event.error)}</span>` : '') +
      ` <span class="muted">Xem chi tiết ở mục Lịch sử chạy.</span>`);
    toast(ok ? `Workflow “${event.workflowName}” đã chạy xong thành công.`
             : `Workflow “${event.workflowName}” chạy xong với trạng thái ${event.status}.`);
  });
  connection.onreconnected(() => sendPresence());

  try {
    await connection.start();
    S.realtimeConnected = true;
    sendPresence();
    const snapshot = await connection.invoke('GetPresence').catch(() => null);
    if (snapshot) renderPresence(snapshot.users);
  } catch {
    S.realtimeConnected = false;
    connection = null;
    renderPresence([]);
  }
  $('wfName')?.addEventListener('change', sendPresence);
}
