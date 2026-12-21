# Webhook security — signed requests, secret hygiene

Scope: `POST /api/hooks/{workflowKey}` (webhook-trigger node) and every
place a workflow secret could leak (DTOs, JSON view/export, clones,
run history, logs).

## Signing (recommended)

Set a secret on the webhook-trigger node (Studio: “Tạo khoá ngẫu nhiên”,
copy it immediately — after saving it is never shown again). For each
delivery, sign the **raw** request body:

```
timestamp = current unix seconds
signature = "sha256=" + hex(HMAC-SHA256(secret, timestamp + "." + rawBody))

POST /api/hooks/{workflowKey}
Content-Type: application/json
X-Muonroi-Timestamp: {timestamp}
X-Muonroi-Signature: {signature}
```

Server rules (`Services/WebhookSignature.cs`):

- Timestamp must be within **±5 minutes** of server time
  (`WebhookSignature.ToleranceSeconds = 300`), else 401 with a
  Vietnamese explanation.
- Each valid signature may be used **once** inside the window; a repeat
  is rejected as replay (401). Retries must re-sign with a fresh
  timestamp. Only signatures that verify enter the replay cache, so
  garbage cannot poison it.
- Comparison is constant-time over digests.
- If a signature header is present it must verify — a bad signature is
  never downgraded to the legacy check.

Replay memory (`WebhookReplayCache`) is per-process, which is correct
for the single-instance demo deployment. A multi-instance deployment
must move it to shared storage (Redis/DB); the interface is one method
(`TryRecord`) for that swap.

## Legacy shared secret

`X-Webhook-Secret: <secret>` is still accepted (constant-time compare)
for senders that cannot sign. It does not authenticate the body and has
no replay protection. The Studio panel and `/api-docs.html` present
HMAC as the recommended path and the header as the legacy fallback.

No secret set = anyone with the (unguessable) URL can trigger the
workflow. The panel warns about this; always set a secret before
sharing the URL.

## Secret hygiene in graphs

`Services/GraphSecretRedactor.cs` is the single gate:

- **DTOs**: `StudioController.WorkflowDto` (Studio + Agent API list /
  get / versions / save / duplicate / rename) returns the graph with
  secret config values and literal sensitive headers
  (Authorization, X-Api-Key, …) masked as `••••••••`. Template
  (`{{env:NAME}}`) header values carry no literal secret and stay
  visible; credential *references* (`credentialId`, …) are ids and are
  not masked.
- **Save round-trip**: `WorkflowSaveService` restores a masked value
  from the latest stored version of the same workflow, so editing an
  unrelated step never wipes or rotates the secret. Typing a new value
  rotates; clearing removes; a mask with no predecessor (new workflow,
  import, AI draft) becomes empty.
- **Clone**: duplicate clears secrets (`secretCleared: true` in the
  response) and issues its own webhook key. The copy must get a fresh
  secret before publishing.
- **JSON view/export**: the Studio JSON textarea masks secrets even if
  just typed in the session; applying edited JSON merges masks back
  instead of overwriting (`maskGraphSecrets` / `mergeMaskedSecrets` in
  `frontend/src/workflow-utils.js`). There is no separate export
  feature; the JSON view is the export path.
- **AI drafts**: an AI-invented secret is masked in the build response,
  so it can never become a real credential by accident.
- **Run history / logs**: input/output snapshots mask secret-like keys
  (`WorkflowRunService.MaskedJson`); webhook payloads are never logged
  (size + source only); the webhook response never echoes the secret.

## Related honesty fixes (same batch)

- Credential test (`POST /api/studio/credentials/{id}/test`) returns
  `checkKind` + `verified`: SMTP = `live-connection`, Slack =
  `live-message`, http-header = `format-only` with `verified: false`
  (nothing is called; a wrong key passes the format check and the UI
  says so).
- ApiKey probe (`GET /api/studio/api-key/status`) returns only
  `{configured, valid}` for the presented `X-Api-Key`, so the Studio
  field can distinguish “server has no ApiKey (not verified)” from
  “key accepted” and “key rejected”. No session is involved, so a
  signed-in browser cannot make a fake key look valid.
- `/swagger` is Development/`Swagger:Enabled=true` only (MSEC004).
  Studio/landing link to `/api-docs.html` instead, and `/api/info`
  advertises `swagger` only when it is actually served.
