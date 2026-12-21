/* Muonroi Studio — Palette, canvas rendering, drag/connect, step list.
   Split from the former wwwroot/studio.js; user-facing strings stay Vietnamese. */
import { S } from './state.js';
import { renderConfig, renderEdgeConfig } from './config-forms.js';
import { icon } from './icons.js';
import { BRANCH_TYPES, LOCKED_TYPES, NODE_DEFS, NODE_W, NO_OUTPUT_TYPES, TRIGGER_TYPES, nodeById, renderSentence, sentenceFor, snapshot, topoOrder, uid, validateClient } from './palette-config.js';
import { scheduleSimulate } from './simulation.js';
import { $, esc, toast } from './util.js';

/* ───────────────────────── Palette ───────────────────────── */
export const GROUP_ORDER = ['Bắt đầu','Kiểm tra & rẽ nhánh','Xử lý dữ liệu','Hành động','Tích hợp','Tính giá','Đầu ra'];
export function renderPalette() {
  const pricing = S.templateType === 'pricing';
  const groups = {};
  const filter = S.paletteFilter.trim().toLowerCase();
  for (const [type, def] of Object.entries(NODE_DEFS)) {
    if (pricing ? !def.pricing && type !== 'pdfOutput' : !def.generic) continue;
    if (filter && !`${def.label} ${def.desc} ${type}`.toLowerCase().includes(filter)) continue;
    (groups[def.group] ||= []).push([type, def]);
  }
  const orderedGroups = Object.entries(groups)
    .sort((a, b) => GROUP_ORDER.indexOf(a[0]) - GROUP_ORDER.indexOf(b[0]));
  if (!orderedGroups.length) {
    $('palette').innerHTML = '<p class="muted">Không tìm thấy bước nào khớp. Thử từ khác, ví dụ “webhook”, “coupon”, “thông báo”.</p>';
    return;
  }
  $('palette').innerHTML = orderedGroups.map(([group, items]) =>
    `<div class="palette-group">${esc(group)}</div>` + items.map(([type, def]) =>
      `<button class="palette-item" draggable="true" data-add-node="${type}"
        title="${esc(def.desc)}. Kéo vào canvas hoặc bấm để thêm.">
        <span aria-hidden="true">${icon(def.icon, 19)}</span>
        <span>${esc(def.label)}<span class="desc">${esc(def.desc)}</span></span>
      </button>`).join('')
  ).join('');
  document.querySelectorAll('[data-add-node]').forEach(el => {
    el.addEventListener('click', () => addNode(el.dataset.addNode));
    el.addEventListener('dragstart', e => e.dataTransfer.setData('text/node-type', el.dataset.addNode));
  });
}

export function defaultConfig(type) {
  const builtIn = {
    trigger:{triggerKind: S.templateType === 'campaign' ? 'schedule' : 'crud', entity:'products', operation:'Create', timing:'Before', schedule:'Chạy thủ công'},
    condition:{field:'tier', operator:'eq', value:'vip'},
    segment:{field:'tier', operator:'eq', value:'vip'},
    validation:{field:'price', operator:'lte', value:'0', message:'Giá phải lớn hơn 0.'},
    setField:{field:'price', formula:'price * 1.05'},
    decisionTable:{tableId:'discount-pricing'},
    coupon:{code:'WELCOME10'}, customDiscount:{mode:'percent', value:10, minSubtotal:0, requiredTier:''},
    shipping:{mode:'threshold', freeShippingThreshold:300, flatFee:0},
    tax:{taxRatePercent:null}, risk:{reviewThreshold:null}, tier:{tierOverride:''},
    discount:{percent:15, assumedBasket:200}, createCoupon:{code:'STUDIO10', percent:10, maxDiscount:100},
    approval:{message:'Đơn cần duyệt'}, notification:{channel:'email', message:'Xin chào {name}!'},
    generatePdf:{documentType:'invoice'}, pdfOutput:{documentType:'invoice'},
    'webhook-trigger':{secret:''},
    'schedule-trigger':{scheduleKind:'daily', time:'09:00', everyMinutes:30, weekday:1,
      cron:'0 9 * * *', timezone:'Asia/Bangkok'},
    'http-request':{method:'GET', url:'https://example.com/', headers:'', body:'',
      timeoutSeconds:15, retry:1, continueOnError:true}
  }[type] || {};
  // Contract defaults (BE NodeCatalog) override the built-ins above;
  // built-in-only keys (trigger.schedule) survive as fallbacks.
  const config = {...builtIn};
  for (const field of Object.values(NODE_DEFS[type]?.configMeta || {}))
    if ('default' in field) config[field.key] = field.default;
  return config;
}

export function addNode(type, x, y, afterId) {
  snapshot();
  const def = NODE_DEFS[type];
  const maxOrder = Math.max(0, ...S.graph.nodes.map(n => n.order || 0));
  const node = {id: uid(type), type, label: def.label, order: maxOrder + 10,
    x: x ?? (120 + (S.graph.nodes.length % 5) * 230), y: y ?? (120 + Math.floor(S.graph.nodes.length / 5) * 150),
    config: defaultConfig(type), metadata:{}};
  S.graph.nodes.push(node);
  if (afterId) {
    const nextEdges = S.graph.edges.filter(e => e.from === afterId);
    S.graph.edges = S.graph.edges.filter(e => e.from !== afterId);
    S.graph.edges.push({from: afterId, to: node.id, kind:'dependsOn'});
    for (const e of nextEdges) S.graph.edges.push({from: node.id, to: e.to, kind: e.kind});
  }
  S.selectedNodeId = node.id;
  refreshWorkflow();
  toast(`Đã thêm bước “${def.label}”. Bấm vào bước để cấu hình.`);
  return node;
}

export function deleteNode(id) {
  snapshot();
  S.graph.nodes = S.graph.nodes.filter(n => n.id !== id);
  S.graph.edges = S.graph.edges.filter(e => e.from !== id && e.to !== id);
  if (S.selectedNodeId === id) S.selectedNodeId = null;
  refreshWorkflow();
  toast('Đã xoá bước.');
}

/* ───────────────────────── Canvas ───────────────────────── */
export function effectFor(nodeId) {
  const list = S.simResult?.nodeEffects || [];
  return list.find(e => e.nodeId === nodeId);
}
export function renderCanvas() {
  const wrap = $('nodes');
  const issues = validateClient();
  const errorIds = new Set(issues.filter(i => i.nodeId).map(i => i.nodeId));
  wrap.innerHTML = S.graph.nodes.map(n => {
    const def = NODE_DEFS[n.type] || {icon:'•'};
    const eff = effectFor(n.id);
    return `<div class="node ${n.id === S.selectedNodeId ? 'selected' : ''} ${n.id === S.connectState?.nodeId ? 'connecting' : ''}
      ${errorIds.has(n.id) ? 'error-node' : ''}" data-node="${n.id}" tabindex="0" role="button"
      aria-label="Bước ${esc(n.label)}" style="left:${n.x}px;top:${n.y}px">
      <div class="node-head">
        <div><div class="node-title">${icon(def.icon)} ${esc(n.label)}</div>
        <div class="node-type">${esc(n.type)}${n.metadata?.ruleCode ? ' · ' + esc(n.metadata.ruleCode) : ''}</div></div>
        ${LOCKED_TYPES.has(n.type) ? `<span class="lock" title="Rule hệ thống, không sửa trực tiếp">${icon('lock', 12)} hệ thống</span>`
          : `<button class="del" data-del-node="${n.id}" aria-label="Xoá bước ${esc(n.label)}">${icon('x', 15)}</button>`}
      </div>
      <div class="node-summary">${esc(sentenceFor(n))}</div>
      ${eff ? `<div class="node-effect">${esc(eff.effectText)}</div>` : ''}
      ${TRIGGER_TYPES.has(n.type) ? '' :
        `<button class="port-in" data-port-in="${n.id}" aria-label="Đầu vào của bước ${esc(n.label)}"
          title="Đầu vào — thả dây vào đây, hoặc kéo ngược từ đây tới bước trước"></button>`}
      ${NO_OUTPUT_TYPES.has(n.type) ? '' : BRANCH_TYPES.has(n.type) ?
        `<button class="port port-true" data-port="${n.id}" data-kind="true"
           aria-label="Nhánh Đúng của bước ${esc(n.label)}"
           title="Nhánh Đúng — kéo tới bước chạy khi điều kiện đúng"><span class="port-label">Đúng</span></button>
         <button class="port port-false" data-port="${n.id}" data-kind="false"
           aria-label="Nhánh Sai của bước ${esc(n.label)}"
           title="Nhánh Sai — kéo tới bước chạy khi điều kiện sai"><span class="port-label">Sai</span></button>` :
        `<button class="port" data-port="${n.id}" data-kind="dependsOn"
           aria-label="Đầu ra của bước ${esc(n.label)}"
           title="Đầu ra — kéo tới bước tiếp theo (hoặc bấm rồi bấm bước đích)"></button>`}
    </div>`;
  }).join('');
  renderEdges();
  $('canvas').style.transform = `translate(${S.panX}px,${S.panY}px) scale(${S.zoom})`;
  $('zoomLabel').textContent = Math.round(S.zoom * 100) + '%';

  wrap.querySelectorAll('.node').forEach(el => {
    el.addEventListener('pointerdown', e => {
      if (e.target.closest('.port,.port-in,.del')) return;
      const id = el.dataset.node;
      if (S.connectState && S.connectState.nodeId !== id) {
        if (S.connectState.mode === 'out')
          finishConnect(S.connectState.nodeId, id, S.connectState.kind);
        else if (BRANCH_TYPES.has(nodeById(id)?.type))
          toast('Bước này có hai cổng Đúng/Sai — hãy bấm đúng cổng ở cạnh phải của nó.');
        else
          finishConnect(id, S.connectState.nodeId, 'dependsOn');
        return;
      }
      selectNode(id, true);
      startNodeDrag(e, el, id);
    });
    el.addEventListener('keydown', e => {
      if (e.key === 'Delete' && !LOCKED_TYPES.has(nodeById(el.dataset.node)?.type)) deleteNode(el.dataset.node);
      if (e.key === 'Enter') selectNode(el.dataset.node);
    });
  });
  wrap.querySelectorAll('[data-del-node]').forEach(b =>
    b.addEventListener('click', e => { e.stopPropagation(); deleteNode(b.dataset.delNode); }));
  wrap.querySelectorAll('[data-port]').forEach(b =>
    b.addEventListener('pointerdown', e => {
      e.stopPropagation(); e.preventDefault();
      if (S.connectState?.mode === 'in' && S.connectState.nodeId !== b.dataset.port) {
        finishConnect(b.dataset.port, S.connectState.nodeId, b.dataset.kind);
        return;
      }
      startConnectDrag(e, {mode: 'out', nodeId: b.dataset.port, kind: b.dataset.kind});
    }));
  wrap.querySelectorAll('[data-port-in]').forEach(b =>
    b.addEventListener('pointerdown', e => {
      e.stopPropagation(); e.preventDefault();
      if (S.connectState?.mode === 'out' && S.connectState.nodeId !== b.dataset.portIn) {
        finishConnect(S.connectState.nodeId, b.dataset.portIn, S.connectState.kind);
        return;
      }
      startConnectDrag(e, {mode: 'in', nodeId: b.dataset.portIn, kind: 'dependsOn'});
    }));
}

// Fit all nodes into the visible canvas (load/template/deep-link + button).
export function fitToView() {
  if (!S.graph?.nodes?.length) { S.zoom = 0.72; S.panX = 0; S.panY = 0; renderCanvas(); return; }
  requestAnimationFrame(() => {
    const wrap = $('canvasWrap');
    const w = wrap?.clientWidth || 0, h = wrap?.clientHeight || 0;
    if (!w || !h) return; // canvas hidden (wizard view); user can press "Fit to view"
    const pad = 36;
    const minX = Math.min(...S.graph.nodes.map(n => n.x)) - 16; // input port
    const minY = Math.min(...S.graph.nodes.map(n => n.y));
    const maxX = Math.max(...S.graph.nodes.map(n => n.x + NODE_W)) + 30; // output port + label
    const maxY = Math.max(...S.graph.nodes.map(n => n.y + nodeHeight(n)));
    const bw = Math.max(1, maxX - minX), bh = Math.max(1, maxY - minY);
    S.zoom = Math.min(1, Math.max(0.4, Math.min((w - pad * 2) / bw, (h - pad * 2) / bh)));
    S.panX = (w - bw * S.zoom) / 2 - minX * S.zoom;
    S.panY = Math.max(pad - minY * S.zoom, (h - bh * S.zoom) / 2 - minY * S.zoom);
    $('canvas').style.transform = `translate(${S.panX}px,${S.panY}px) scale(${S.zoom})`;
    $('zoomLabel').textContent = Math.round(S.zoom * 100) + '%';
  });
}
export function nodeHeight(n) {
  return document.querySelector(`.node[data-node="${n.id}"]`)?.offsetHeight || 90;
}
export function outAnchor(n, kind) {
  const h = nodeHeight(n);
  const frac = kind === 'true' ? 0.32 : kind === 'false' ? 0.68 : 0.5;
  return [n.x + NODE_W, n.y + h * frac];
}
export function inAnchor(n) { return [n.x, n.y + nodeHeight(n) / 2]; }
export function renderEdges() {
  const svg = $('edges');
  svg.innerHTML = S.graph.edges.map((e, i) => {
    const a = nodeById(e.from), b = nodeById(e.to);
    if (!a || !b) return '';
    const [x1, y1] = outAnchor(a, e.kind), [x2, y2] = inAnchor(b);
    const mid = Math.max(50, Math.abs(x2 - x1) / 2);
    const color = e.kind === 'true' ? '#137333' : e.kind === 'false' ? '#b3261e' : '#7d9999';
    const label = e.kind === 'true' ? 'Đúng' : e.kind === 'false' ? 'Sai' : '';
    return `<path d="M ${x1} ${y1} C ${x1 + mid} ${y1}, ${x2 - mid} ${y2}, ${x2} ${y2}"
      fill="none" stroke="${i === S.selectedEdgeIdx ? '#0c6b6b' : color}" stroke-width="${i === S.selectedEdgeIdx ? 4 : 2.5}"
      data-edge="${i}"><title>Đường nối ${esc(a.label)} → ${esc(b.label)}${label ? ' (' + label + ')' : ''}</title></path>
      ${label ? `<text class="edge-label edge-label-${e.kind}" data-edge-label="${i}" x="${(x1 + x2) / 2}" y="${(y1 + y2) / 2 - 6}" text-anchor="middle">${label}</text>` : ''}`;
  }).join('');
  svg.querySelectorAll('[data-edge]').forEach(p =>
    p.addEventListener('click', () => selectEdge(Number(p.dataset.edge))));
}

export function finishConnect(fromId, toId, kind = 'dependsOn') {
  const from = nodeById(fromId), to = nodeById(toId);
  S.connectState = null;
  if (!from || !to) { renderCanvas(); return; }
  if (fromId === toId) {
    renderCanvas();
    toast('Không nối được: một bước không thể tự nối vào chính nó.');
    return;
  }
  if (TRIGGER_TYPES.has(to.type)) {
    renderCanvas();
    toast(`Không nối được: “${to.label}” là bước bắt đầu nên không có đầu vào.`);
    return;
  }
  if (NO_OUTPUT_TYPES.has(from.type)) {
    renderCanvas();
    toast(`Không nối được: “${from.label}” là bước cuối nên không có đầu ra.`);
    return;
  }
  if (S.graph.edges.some(e => e.from === fromId && e.to === toId && e.kind === kind)) {
    renderCanvas();
    toast('Hai bước này đã nối rồi.');
    return;
  }
  snapshot();
  S.graph.edges.push({from: fromId, to: toId, kind});
  refreshWorkflow();
  toast(kind === 'true' ? 'Đã nối nhánh Đúng.'
    : kind === 'false' ? 'Đã nối nhánh Sai.' : 'Đã nối hai bước.');
}

export function startConnectDrag(e, state) {
  const anchorNode = nodeById(state.nodeId);
  if (!anchorNode) return;
  S.connectState = state;
  document.querySelectorAll('.node').forEach(n => {
    n.classList.toggle('connecting', n.dataset.node === state.nodeId);
    n.classList.toggle('connect-target', n.dataset.node !== state.nodeId);
  });
  const svg = $('edges');
  const NS = 'http://www.w3.org/2000/svg';
  const temp = document.createElementNS(NS, 'path');
  temp.setAttribute('class', 'temp-edge' +
    (state.kind === 'true' ? ' temp-true' : state.kind === 'false' ? ' temp-false' : ''));
  svg.appendChild(temp);
  const startX = e.clientX, startY = e.clientY;
  let moved = false, raf = 0, last = e;
  const hoverAt = ev => {
    const el = document.elementFromPoint(ev.clientX, ev.clientY);
    return {
      nodeEl: el?.closest?.('.node') || null,
      portEl: el?.closest?.('[data-port],[data-port-in]') || null
    };
  };
  const draw = () => {
    raf = 0;
    const rect = $('canvas').getBoundingClientRect();
    const tx = (last.clientX - rect.left) / S.zoom, ty = (last.clientY - rect.top) / S.zoom;
    // Always draw in flow direction: source output -> target input.
    const [x1, y1] = state.mode === 'out' ? outAnchor(anchorNode, state.kind) : [tx, ty];
    const [x2, y2] = state.mode === 'out' ? [tx, ty] : inAnchor(anchorNode);
    const mid = Math.max(50, Math.abs(x2 - x1) / 2);
    temp.setAttribute('d', `M ${x1} ${y1} C ${x1 + mid} ${y1}, ${x2 - mid} ${y2}, ${x2} ${y2}`);
    document.querySelectorAll('.node.drop-hover,.node.drop-invalid')
      .forEach(n => n.classList.remove('drop-hover', 'drop-invalid'));
    document.querySelectorAll('.port-hover').forEach(p => p.classList.remove('port-hover'));
    const {nodeEl, portEl} = hoverAt(last);
    if (portEl && portEl.closest('.node')?.dataset.node !== state.nodeId)
      portEl.classList.add('port-hover');
    if (nodeEl && nodeEl.dataset.node !== state.nodeId) {
      const target = nodeById(nodeEl.dataset.node);
      const invalid = state.mode === 'out'
        ? TRIGGER_TYPES.has(target?.type)
        : NO_OUTPUT_TYPES.has(target?.type);
      nodeEl.classList.add(invalid ? 'drop-invalid' : 'drop-hover');
    }
  };
  const move = ev => {
    last = ev;
    if (Math.abs(ev.clientX - startX) + Math.abs(ev.clientY - startY) > 5) moved = true;
    if (!raf) raf = requestAnimationFrame(draw);
  };
  const cleanup = () => {
    document.removeEventListener('pointermove', move);
    document.removeEventListener('pointerup', up);
    if (raf) cancelAnimationFrame(raf);
    temp.remove();
    document.querySelectorAll('.node')
      .forEach(n => n.classList.remove('connect-target', 'drop-hover', 'drop-invalid'));
    document.querySelectorAll('.port-hover').forEach(p => p.classList.remove('port-hover'));
  };
  const up = ev => {
    cleanup();
    if (!moved) {
      toast(state.mode === 'out'
        ? (state.kind === 'true' ? 'Đang nối nhánh Đúng: hãy bấm vào bước đích.'
          : state.kind === 'false' ? 'Đang nối nhánh Sai: hãy bấm vào bước đích.'
          : 'Đang nối: hãy bấm vào bước đích (hoặc cổng đầu vào của nó).')
        : 'Đang tìm bước trước: hãy bấm vào bước sẽ chạy trước bước này.');
      return;
    }
    const {nodeEl, portEl} = hoverAt(ev);
    if (!nodeEl) {
      S.connectState = null; renderCanvas();
      toast(state.mode === 'out'
        ? 'Chưa nối được: hãy thả chuột ngay trên bước đích hoặc cổng đầu vào của nó.'
        : 'Chưa nối được: hãy thả chuột ngay trên bước trước hoặc cổng đầu ra của nó.');
      return;
    }
    const otherId = nodeEl.dataset.node;
    if (state.mode === 'out') {
      finishConnect(state.nodeId, otherId, state.kind);
    } else if (portEl?.dataset.port && portEl.dataset.port === otherId) {
      finishConnect(otherId, state.nodeId, portEl.dataset.kind);
    } else if (BRANCH_TYPES.has(nodeById(otherId)?.type)) {
      S.connectState = null; renderCanvas();
      toast('Bước này có hai cổng Đúng/Sai — hãy thả dây vào đúng cổng ở cạnh phải của nó.');
    } else {
      finishConnect(otherId, state.nodeId, 'dependsOn');
    }
  };
  document.addEventListener('pointermove', move, {passive: true});
  document.addEventListener('pointerup', up);
}
export function edgePathD(e) {
  const a = nodeById(e.from), b = nodeById(e.to);
  const [x1, y1] = outAnchor(a, e.kind), [x2, y2] = inAnchor(b);
  const mid = Math.max(50, Math.abs(x2 - x1) / 2);
  return `M ${x1} ${y1} C ${x1 + mid} ${y1}, ${x2 - mid} ${y2}, ${x2} ${y2}`;
}
export function updateConnectedEdges(id) {
  const svg = $('edges');
  S.graph.edges.forEach((e, i) => {
    if (e.from !== id && e.to !== id) return;
    const a = nodeById(e.from), b = nodeById(e.to);
    if (!a || !b) return;
    const path = svg.querySelector(`[data-edge="${i}"]`);
    if (path) path.setAttribute('d', edgePathD(e));
    const label = svg.querySelector(`[data-edge-label="${i}"]`);
    if (label) {
      const [x1, y1] = outAnchor(a, e.kind), [x2, y2] = inAnchor(b);
      label.setAttribute('x', (x1 + x2) / 2);
      label.setAttribute('y', (y1 + y2) / 2 - 6);
    }
  });
}
export function startNodeDrag(e, el, id) {
  const node = nodeById(id);
  const startX = e.clientX, startY = e.clientY, origX = node.x, origY = node.y;
  let moved = false, raf = 0, lastEvent = null;
  try { el.setPointerCapture(e.pointerId); } catch { /* older browsers */ }
  const apply = () => {
    raf = 0;
    if (!lastEvent) return;
    const dx = (lastEvent.clientX - startX) / S.zoom, dy = (lastEvent.clientY - startY) / S.zoom;
    if (Math.abs(dx) + Math.abs(dy) > 3 && !moved) {
      snapshot(); moved = true; el.classList.add('dragging');
    }
    if (!moved) return;
    node.x = Math.max(16, origX + dx); node.y = Math.max(0, origY + dy);
    el.style.transform = `translate3d(${node.x - origX}px,${node.y - origY}px,0)`;
    updateConnectedEdges(id);
  };
  const move = ev => {
    lastEvent = ev;
    if (!raf) raf = requestAnimationFrame(apply);
  };
  const up = () => {
    document.removeEventListener('pointermove', move);
    document.removeEventListener('pointerup', up);
    if (raf) cancelAnimationFrame(raf);
    el.classList.remove('dragging');
    el.style.transform = '';
    el.style.left = node.x + 'px'; el.style.top = node.y + 'px';
    if (moved) { renderSentence(); $('wfJson').value = JSON.stringify(S.graph, null, 2); }
  };
  document.addEventListener('pointermove', move, {passive: true});
  document.addEventListener('pointerup', up);
}

/* ───────────────────────── Wizard ───────────────────────── */
export function renderWizard() {
  const ordered = topoOrder(S.graph);
  const paletteTypes = Object.entries(NODE_DEFS)
    .filter(([, d]) => S.templateType === 'pricing' ? d.pricing : d.generic);
  $('wizard').innerHTML =
    `<div class="toolbar-group" style="justify-content:center;margin-bottom:12px">
       <label class="inline">Thêm bước
         <select id="wizardAddType">${paletteTypes.map(([t, d]) =>
           `<option value="${t}">${esc(d.label)}</option>`).join('')}</select></label>
       <span class="muted">Kéo để đổi thứ tự · bấm ＋ để chèn bước</span>
     </div>` +
    ordered.map((n, i) => `
      ${i > 0 ? `<div class="wizard-arrow">↓</div>
        <button class="wizard-add" data-insert-after="${ordered[i - 1].id}" aria-label="Chèn bước tại đây">＋</button>` : ''}
      <div class="wizard-step ${n.id === S.selectedNodeId ? 'selected' : ''}" draggable="true"
        data-wizard-node="${n.id}" tabindex="0" role="button" aria-label="Bước ${i + 1}: ${esc(n.label)}">
        <div class="wizard-num">${i + 1}</div>
        <div style="flex:1"><strong>${icon((NODE_DEFS[n.type] || {}).icon || 'file')} ${esc(n.label)}</strong>
          <div>${esc(sentenceFor(n))}</div>
          ${effectFor(n.id) ? `<div class="muted">${esc(effectFor(n.id).effectText)}</div>` : ''}</div>
        ${LOCKED_TYPES.has(n.type) ? `<span class="lock">${icon('lock', 12)} hệ thống</span>`
          : `<button class="del" data-del-node="${n.id}" aria-label="Xoá bước">${icon('x', 15)}</button>`}
      </div>`).join('') +
    `<div class="wizard-arrow">↓</div>
     <button class="wizard-add" data-insert-after="${ordered[ordered.length - 1]?.id || ''}" aria-label="Thêm bước cuối">＋</button>`;

  $('wizard').querySelectorAll('[data-wizard-node]').forEach(el => {
    el.addEventListener('click', e => {
      if (e.target.closest('[data-del-node]')) return;
      selectNode(el.dataset.wizardNode);
    });
    el.addEventListener('dragstart', e => e.dataTransfer.setData('text/wizard-node', el.dataset.wizardNode));
    el.addEventListener('dragover', e => e.preventDefault());
    el.addEventListener('drop', e => {
      e.preventDefault();
      const draggedId = e.dataTransfer.getData('text/wizard-node');
      if (!draggedId || draggedId === el.dataset.wizardNode) return;
      snapshot();
      const list = topoOrder(S.graph);
      const from = list.findIndex(n => n.id === draggedId);
      const to = list.findIndex(n => n.id === el.dataset.wizardNode);
      const [moved] = list.splice(from, 1); list.splice(to, 0, moved);
      list.forEach((n, i) => { n.order = (i + 1) * 10; n.y = 60 + i * 130; });
      refreshWorkflow();
      toast('Đã đổi thứ tự bước.');
    });
  });
  $('wizard').querySelectorAll('[data-insert-after]').forEach(b =>
    b.addEventListener('click', () => addNode($('wizardAddType').value, undefined, undefined, b.dataset.insertAfter || undefined)));
  $('wizard').querySelectorAll('[data-del-node]').forEach(b =>
    b.addEventListener('click', e => { e.stopPropagation(); deleteNode(b.dataset.delNode); }));
}

export function selectNode(id, skipCanvas) {
  S.selectedNodeId = id; S.selectedEdgeIdx = -1;
  if (skipCanvas) {
    document.querySelectorAll('.node').forEach(n =>
      n.classList.toggle('selected', n.dataset.node === id));
  } else renderCanvas();
  renderWizard(); renderConfig();
}
export function selectEdge(idx) {
  S.selectedEdgeIdx = idx; S.selectedNodeId = null;
  renderCanvas(); renderEdgeConfig();
}
export function refreshWorkflow() {
  renderPalette(); renderCanvas(); renderWizard(); renderSentence(); renderConfig();
  scheduleSimulate();
}
