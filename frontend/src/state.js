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
  undoStack: [],
  simResult: null,
  genericResult: null,
  campaignResult: null,
  schemas: [],
  currentDescription: '',
  lastSavedWorkflow: null,
  sampleFacts: [
    {key: 'name', value: 'Khách mẫu'}, {key: 'email', value: 'khach@example.com'},
    {key: 'total', value: '600000'}, {key: 'tier', value: 'standard'},
    {key: 'items', value: '[100000,200000,300000]'}
  ],
  currentEntity: 'products',
  editingRecordId: null,
  logAutoTimer: null,
  pdfTemplate: null,
  selectedControlId: null,
  pdfBlobUrl: null,
  pdfPreviewAbort: null,
  wizardState: null,
  // GET ui-options cache (decision tables, PDF templates, editions,
  // permissions) shared by the editor panel and the admin tab.
  uiOptions: null,
  uiOptionsTenantId: null,
  // Realtime/focus batch: version of the workflow currently loaded in the
  // editor (optimistic-concurrency guard on save), presence snapshot.
  loadedWorkflowVersion: null,
  // Canvas có thay đổi chưa lưu (P4-B): bật khi sửa graph/tên, tắt khi
  // mở mẫu/quy trình đã lưu hoặc lưu thành công. Dùng cho beforeunload
  // + hộp xác nhận khi chuyển mục/thay graph.
  canvasDirty: false,
  presenceUsers: [],
  realtimeConnected: false
};
