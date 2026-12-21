/* Muonroi Studio — shared mutable state.
   The former single-file studio.js kept these as top-level `let`s; as ES
   modules they live on one object so every module sees the same values.
   Defaults are exactly the old initial values. */
export const S = {
  toastTimer: undefined,
  templates: {},
  graph: null,
  templateType: 'pricing',
  selectedNodeId: null,
  selectedEdgeIdx: -1,
  connectState: null, // pending connection {mode:'out'|'in', nodeId, kind}
  zoom: 0.72,
  panX: 0,
  panY: 0,
  undoStack: [],
  simResult: null,
  genericResult: null,
  campaignResult: null,
  schemas: [],
  currentDescription: '',
  lastSavedWorkflow: null,
  paletteFilter: '',
  sampleFacts: [
    {key: 'name', value: 'Khách mẫu'}, {key: 'email', value: 'khach@example.com'},
    {key: 'total', value: '250'}, {key: 'tier', value: 'vip'}
  ],
  currentEntity: 'products',
  editingRecordId: null,
  logAutoTimer: null,
  pdfTemplate: null,
  selectedControlId: null,
  pdfBlobUrl: null,
  pdfPreviewAbort: null,
  wizardState: null
};
