/* Muonroi Studio — Kiểm tra tĩnh luật trước khi xuất bản (nhánh A).
   Máy chủ phân tích bảng quyết định/khuyến mãi (xung đột, chồng chéo,
   quy tắc không bao giờ chạy, khoảng trống ngưỡng, trùng lặp) và trả
   lời giải thích tiếng Việt dễ hiểu. Quy ước hiển thị:
   - Xung đột nghiêm trọng: chặn xuất bản, chỉ có nút ở lại sửa.
   - Cảnh báo: hỏi trước, chủ shop vẫn xuất bản được nếu là chủ đích.
   - Ghi chú (cộng dồn): không làm gián đoạn, không hiện hộp thoại.
   Lỗi mạng khi kiểm tra thì không chặn xuất bản (máy chủ vẫn kiểm tra
   lại xung đột nghiêm trọng ở đường lưu). */
import { api, currentTenantId } from './api.js';
import { confirmDialog } from './util.js';

function findingsText(report) {
  return (report.findings || [])
    .filter(f => f.severity !== 'info')
    .map(f => `• [${f.severityLabelVi}] ${f.titleVi} — ${f.locationVi}.\n` +
      `  ${f.messageVi}\n  Cách sửa: ${f.suggestionVi}`)
    .join('\n\n');
}

/** Hỏi trước khi xuất bản quy trình trên canvas. Trả false nếu dừng. */
export async function confirmWorkflowPublish(graph) {
  let report;
  try {
    report = await api('/api/studio/rule-analysis/workflow', {
      method: 'POST',
      body: JSON.stringify({tenantId: currentTenantId(), graph})});
  } catch { return true; }
  return confirmReport(report, 'quy trình');
}

/** Hỏi trước khi xuất bản khuyến mãi trong wizard. Trả false nếu dừng. */
export async function confirmPromotionPublish(values) {
  let report;
  try {
    report = await api('/api/studio/rule-analysis/promotion-wizard', {
      method: 'POST', body: JSON.stringify(values)});
  } catch { return true; }
  return confirmReport(report, 'khuyến mãi');
}

async function confirmReport(report, subject) {
  if (!report?.findings?.some(f => f.severity !== 'info')) return true;
  if (report.hasBlockingConflicts) {
    await confirmDialog({
      title: 'Chưa xuất bản được: có xung đột nghiêm trọng',
      message: `${report.summaryVi}\n\n${findingsText(report)}`,
      confirmLabel: 'Đã hiểu, ở lại sửa',
      cancelLabel: 'Đóng',
      danger: true});
    return false;
  }
  return confirmDialog({
    title: `Kiểm tra trước khi xuất bản ${subject}`,
    message: `${report.summaryVi}\n\n${findingsText(report)}`,
    confirmLabel: 'Vẫn xuất bản',
    cancelLabel: 'Ở lại sửa tiếp'});
}
