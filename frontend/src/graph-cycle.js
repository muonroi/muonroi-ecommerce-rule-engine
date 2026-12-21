/* Muonroi Studio — workflow graph cycle detection (pure, no deps).
   Mirrors the backend WorkflowValidator: an edge back into a loop node
   ends the loop body (body -> loop), it is not an invalid cycle. The
   loop's "each" port drives the body, so loop -each-> body -> loop is
   the intended shape. Any other cycle (including one inside a loop
   body that never returns to the loop node) is still an error. */

/* Adjacency for cycle/order purposes: edges into a loop node are the
   loop-back that closes the body, so they never close a cycle and
   never block topological ordering. */
export function cycleAdjacency(graph) {
  const ids = new Set(graph.nodes.map(n => n.id));
  const loopIds = new Set(graph.nodes.filter(n => n.type === 'loop').map(n => n.id));
  const out = new Map(graph.nodes.map(n => [n.id, []]));
  for (const e of graph.edges || [])
    if (out.has(e.from) && ids.has(e.to) && !loopIds.has(e.to)) out.get(e.from).push(e.to);
  return out;
}

/* Returns the id of a node on an invalid cycle, or null when the graph
   is acyclic once loop-back edges are excluded. */
export function findCycleNode(graph) {
  const out = cycleAdjacency(graph);
  const state = new Map(); // 1 = on DFS stack, 2 = done
  let cycleNode = null;
  const dfs = id => {
    state.set(id, 1);
    for (const to of out.get(id) || []) {
      if (state.get(to) === 1) { cycleNode = to; return true; }
      if (!state.get(to) && dfs(to)) return true;
    }
    state.set(id, 2); return false;
  };
  for (const n of graph.nodes) if (!state.get(n.id) && dfs(n.id)) break;
  return cycleNode;
}
