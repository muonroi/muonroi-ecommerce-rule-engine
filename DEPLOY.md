# Deploy / Hosting — free demo on Render

Repo: **muonroi/muonroi-ecommerce-rule-engine**. The app serves its web UI at
`/`, Swagger at `/swagger`, health at `/health`, reads `PORT` from the
environment, is configured via environment variables, and ships a multi-stage
Dockerfile (Node frontend build → .NET publish → ASP.NET runtime) that runs
as non-root. The backend lives in `backend/`, the Studio frontend in
`frontend/`; the Docker build compiles both into one image.

> This document prepares everything for deployment; connecting the
> Render/GitHub accounts and pressing deploy is done by the repo owner. The
> free-tier limits below were checked on **2026-12-21** and may change — see
> the platform pricing pages to be sure.
>
> **npm prerequisite:** the Dockerfile's frontend stage runs `npm install`
> for `@muonroi/ui-engine-contract` and `@muonroi/ui-engine-client` `^0.2.0`.
> Deploys only succeed once those packages are published to npm (see
> `frontend/README.md` for the pre-publish local override used in
> development; it is not part of the Docker build).

## Render Free (recommended for the demo)

Free-tier limits (2026-12-21): **512 MB RAM, 0.1 CPU**, spins down after
**15 minutes** without traffic (the first visit after that waits ~**1 minute**
for wake-up), **750 instance-hours/month**, **ephemeral** filesystem (no
persistent disk), no credit card required for a free web service.

The app is tuned for this profile: workstation GC +
`DOTNET_GCHeapHardLimit=256MB` in the Dockerfile, SQLite in `/tmp`, and
idempotent demo seeding at startup (shops/coupons/decision tables are
recreated after every spin-down/redeploy; execution history and admin edits
reset — acceptable for a demo).

### Deploy steps from GitHub

1. Sign in to [Render](https://render.com) with GitHub and grant access to
   the `muonroi/muonroi-ecommerce-rule-engine` repo.
2. **New → Blueprint**, pick the repo. Render reads `render.yaml` at the
   root: Docker web service, `free` plan, Singapore region, health check
   `/health`, `autoDeploy: true` (pushing to `main` redeploys).
3. Check the env vars Render pre-creates: `ConnectionStrings__AppDb`
   (SQLite in `/tmp`), `PdfConfigs__Policy__AllowModernLayout=true`,
   `Logging__LogLevel__Default=Warning`, and a generated `ApiKey` (see the
   value in Dashboard → Environment; send it as the `X-Api-Key` header when
   calling admin endpoints).
4. **Apply / Deploy**. The first build takes a few minutes (frontend npm
   install + .NET build inside Docker).
5. Open `https://muonroi-ecommerce-rule-engine.onrender.com` (the name may
   differ if taken): web UI at `/`, Studio at `/studio.html`, Swagger at
   `/swagger`, quick check at `/health`.
6. Note the first open after 15 idle minutes: wait ~1 minute for the
   instance to wake.

### Durable database upgrade (optional)

Set `ConnectionStrings__AppDb` to a Postgres connection string
(`Host=...;Database=...;Username=...;Password=...;SSL Mode=Require`) — the
app switches the EF Core provider to Npgsql automatically and creates +
seeds the schema at startup. Render Postgres free expires after 30 days
(2026-12-21); Neon/Supabase free tiers are common alternatives for a
longer-lived demo.

### What can be slow on 0.1 CPU / 512 MB

- Wake from spin-down + first JIT: the first request is slow (noted above).
- Invoice/report PDF rendering: pure managed engine, sample file ~80 KB /
  1 page; on 0.1 CPU it can take a few seconds. Trace reports with many
  rules/order lines are heavier — avoid bulk PDFs on the free tier.
- First decision-table execute loads the FEEL evaluator: slower than later
  calls.
- Swagger UI assets are a bit heavy on first load; the main API/UI is light.

## Google Cloud Run (alternative)

Request-based free tier (2026-12-21): roughly 180k vCPU-seconds, 360k
GiB-seconds and 2M requests/month; **requires a GCP account with billing**
(a card) even within the free quota. Deploy with the same Dockerfile:

```bash
gcloud run deploy muonroi-rule-engine --source . --region asia-southeast1 \
  --allow-unauthenticated --memory 512Mi --cpu 1 \
  --set-env-vars "PdfConfigs__Policy__AllowModernLayout=true,ApiKey=<secret>"
```

Cloud Run injects `PORT` (the app reads it); the filesystem is ephemeral,
like Render free.

## Fly.io / VPS

- Fly.io: `fly.toml` is included (a `/data` volume for durable SQLite,
  health check). `fly launch --no-deploy && fly volumes create
  rule_engine_data --size 1 && fly deploy`. Check Fly's current free/trial
  policy before relying on it.
- Plain VPS/Docker:

```bash
docker compose up -d --build        # UI: http://<ip>:8080
# or:
docker build -t muonroi-rule-engine .
docker run -d -p 8080:8080 -e ApiKey=<secret> -v rule-engine-data:/data \
  -e ConnectionStrings__AppDb="Data Source=/data/muonroi-rule-engine.db" \
  muonroi-rule-engine
```

Put a reverse proxy (Caddy/Nginx) + HTTPS in front when going public.

## Environment variables

| Variable | Default | Meaning |
|---|---|---|
| `PORT` | 8080 in Docker | Bind port `0.0.0.0:$PORT` (injected by the host) |
| `ConnectionStrings__AppDb` | SQLite `/tmp/...` in Docker | SQLite path or Postgres connection string |
| `PdfConfigs__Policy__AllowModernLayout` | `true` | Enables flexbox for PDF templates |
| `ApiKey` | empty = off (local) | When set: admin/mutation endpoints require a signed-in user session **or** the `X-Api-Key` header |
| `Auth__SigningKey` | falls back to `UiActivation__SigningKey` | HS256 signing key (≥32 chars) for user session JWTs; required in production |
| `Auth__RequireUserForMutations` | `false` | `true`: mutation gate on even without `ApiKey` (login required) |
| `AgentApiKey` | empty = falls back to `ApiKey` | Key for the Agent API (`/api/agent/*`); both empty → Agent API returns 503 |
| `AI_API_KEY` | empty = in-app AI off | Enables the Studio AI builder; see `AI_BASE_URL` / `AI_MODEL` in README |
| `UiActivation__SigningKey` | empty = per-process key | HS256 signing key (≥32 chars) for UI activation tokens; required in production |
| `Vault__Key` | empty = dev fallback key + warning | Base64 of 32 random bytes (`openssl rand -base64 32`); AES-256-GCM key for the credentials vault. Required before storing real SMTP/Slack/API secrets; rotating it makes existing credentials unreadable (re-create them) |
| `Logging__LogLevel__Default` | Information | `Warning` on Render free to keep logs light |
| `MUONROI_LICENSE_JSON` | empty = Free | Full contents of `license.json` pasted in (or base64); never commit it to the repo |
| `MUONROI_LICENSE_PUBLIC_KEY` | empty | Full contents of `public.pem` (PEM text or base64) |
| `MUONROI_ACTIVATION_PROOF_JSON` | empty | Optional: activation proof if issued |
| `MUONROI_ACTIVATION_JWT` | empty | Optional: JWT for commercial UI components |
| `MUONROI_ENABLE_LICENSED_WEB` | `false` | `true` + valid license + `ApiKey`: enables `/api/v1/decision-tables`, `/api/v1/rule-engine/*` |

### Activating the license on Render

1. Render Dashboard → service → **Environment** → Add Environment Variable.
2. `MUONROI_LICENSE_JSON` = paste the full contents of `license.json`.
3. `MUONROI_LICENSE_PUBLIC_KEY` = paste the full contents of `public.pem`.
4. (Optional) `MUONROI_ENABLE_LICENSED_WEB=true` to enable the commercial
   endpoints; they require an `X-Api-Key` header matching the `ApiKey` env
   var.
5. Save → Render redeploys → check `GET /api/license/status` (shows only
   tier/features/expiry, never the signature). Without a license the app
   still runs Free as normal.

Public-demo security: keep `ApiKey` enabled (it also turns on the
login-or-ApiKey mutation gate); pricing/PDF/simulate endpoints stay public
so the demo works anonymously, while saving/publishing/running and
`POST /api/ui/activation-token` require login. A demo account
(`demo@muonroi.com` / `Demo@12345`, tenant `default`) is seeded for
one-click try-out — change/disable it outside the public demo. See README
"Authentication & public/protected boundary". CORS allows all origins for
the demo.
