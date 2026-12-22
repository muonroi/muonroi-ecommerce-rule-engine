/* Muonroi Studio — DecisionTrace explanation tree ("Cây giải thích").
   Renders the backend DecisionTraceView contract: every rule / decision
   table row / workflow step with Đã áp dụng / Không áp dụng / Không chạy,
   the Vietnamese reason, and before → after values. Raw codes/JSON live
   only under the Advanced <details> at the bottom. */
import { icon } from './icons.js';
import { esc } from './util.js';

const OUTCOME = {
  Applied:    { cls: 'applied',    icon: 'checkCircle' },
  NotApplied: { cls: 'not-applied', icon: 'minus' },
  Skipped:    { cls: 'skipped',    icon: 'skip' },
  Failed:     { cls: 'failed',     icon: 'ban' },
  Error:      { cls: 'failed',     icon: 'alert' }
};

function changesHtml(node) {
  const changes = node.changes || [];
  if (!changes.length) return '';
  return `<ul class="dt-changes">${changes.map(c =>
    `<li><span class="dt-change-label">${esc(c.label)}:</span>
      <span class="dt-before">${esc(c.beforeText)}</span>
      <span class="dt-arrow" aria-hidden="true">→</span>
      <strong>${esc(c.afterText)}</strong></li>`).join('')}</ul>`;
}

function nodeHtml(node, depth) {
  const outcome = OUTCOME[node.outcome] || OUTCOME.Applied;
  const children = node.children || [];
  const head = `<div class="dt-head">
      <span class="dt-icon ${outcome.cls}">${icon(outcome.icon, 15)}</span>
      <strong>${esc(node.name)}</strong>
      <span class="dt-badge ${outcome.cls}">${esc(node.outcomeLabel || '')}</span>
      ${node.kindLabel && depth > 0 ? `<span class="muted dt-kind">${esc(node.kindLabel)}</span>` : ''}
    </div>
    ${node.reason ? `<p class="dt-reason">${esc(node.reason)}</p>` : ''}
    ${changesHtml(node)}`;
  if (!children.length)
    return `<li class="dt-node ${outcome.cls}">${head}</li>`;
  /* Groups and the top level stay open so the story reads top-to-bottom;
     decision-table rows/conditions collapse to keep the panel scannable. */
  const open = depth < 2 || node.kind === 'SubFlow' ? ' open' : '';
  return `<li class="dt-node ${outcome.cls}">${head}
    <details class="dt-children"${open}>
      <summary>${children.length} bước con — bấm để ${open ? 'thu gọn' : 'xem chi tiết'}</summary>
      <ul class="dt-tree">${children.map(c => nodeHtml(c, depth + 1)).join('')}</ul>
    </details></li>`;
}

export function decisionTraceHtml(trace) {
  if (!trace?.root) return '';
  const root = trace.root;
  return `<section class="decision-trace" aria-label="Cây giải thích kết quả">
    <h3>Cây giải thích: vì sao ra kết quả này?</h3>
    <p class="muted">Từng quy tắc và từng bước theo thứ tự chạy — bước nào
      <strong>đã áp dụng</strong>, bước nào <strong>không áp dụng</strong> và vì sao,
      kèm giá trị trước → sau. Cộng các dòng “Ảnh hưởng lên tổng tiền” của từng
      bước sẽ ra đúng tổng cộng (bước Tổng kết chỉ chốt số, không cộng thêm).
      Bấm vào “bước con” để xem từng dòng của bảng quyết định.</p>
    ${root.reason ? `<p class="decision-note">${esc(root.reason)}</p>` : ''}
    <ul class="dt-tree">${(root.children || []).map(c => nodeHtml(c, 1)).join('')}</ul>
    ${trace.sourceLabel ? `<p class="muted dt-source">${esc(trace.sourceLabel)}${trace.durationMs ? ` · chạy trong ${Math.round(trace.durationMs)} ms` : ''}</p>` : ''}
    <details class="json-details"><summary>Nâng cao: dữ liệu JSON của cây giải thích</summary>
      <pre class="json-pre">${esc(JSON.stringify(trace, null, 2))}</pre></details>
  </section>`;
}
