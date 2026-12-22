using Microsoft.EntityFrameworkCore;

namespace MuonroiRuleEngine.Api.Data;

/// <summary>A shop = tenant. Thresholds/branding differ per tenant.</summary>
public sealed class Shop
{
    public string TenantId { get; set; } = string.Empty;
    public string ShopName { get; set; } = string.Empty;
    public string BrandColor { get; set; } = "#0c6b6b";
    public string Currency { get; set; } = "VND";
    public decimal HighValueThreshold { get; set; } = 500_000m;
    public decimal MaxDiscountRate { get; set; } = 0.40m;
    public int ReviewRiskScoreThreshold { get; set; } = 60;
    /// <summary>SaaS edition for this tenant (seeded from the verified
    /// license tier, e.g. Enterprise; billing/subscription comes later).</summary>
    public string Edition { get; set; } = "Free";
    /// <summary>active | trialing | past-due | cancelled (placeholder until billing).</summary>
    public string SubscriptionStatus { get; set; } = "active";
    public DateTime? SubscriptionEndsAt { get; set; }
    /// <summary>false = tenant suspended by host admin: its users cannot log
    /// in or use existing sessions (host admin is never blocked).</summary>
    public bool IsActive { get; set; } = true;
    /// <summary>true = ephemeral per-visitor demo workspace (guest session):
    /// seeded on creation, auto-deleted after DemoExpiresAt (TTL cleanup job).</summary>
    public bool IsDemoSession { get; set; }
    public DateTime? DemoExpiresAt { get; set; }
    public DateTime? DemoLastSeenAt { get; set; }
}

/// <summary>
/// Dynamic promotion/coupon rule definition, stored + versioned in DB.
/// Editing creates a new row with Version+1; only the latest active version is applied.
/// This is the app-layer dynamic-rules store (see docs/PLAN.md for the Runtime-package path).
/// </summary>
public sealed class PromotionRule
{
    public int Id { get; set; }
    public string TenantId { get; set; } = "default";
    public string Code { get; set; } = string.Empty; // coupon code, upper-case
    /// <summary>coupon (only when the customer enters the code) | auto
    /// (P5-A no-code wizard promotion: applies by itself to every real
    /// order that meets the conditions; Code is then an internal
    /// "@AUTO@…" key, never entered by a customer).</summary>
    public string Kind { get; set; } = "coupon";
    /// <summary>Display name for auto promotions (the wizard name).</summary>
    public string? Name { get; set; }
    public string Description { get; set; } = string.Empty;
    /// <summary>Percent | Fixed | FreeShipping</summary>
    public string DiscountType { get; set; } = "Percent";
    public decimal Value { get; set; }
    public decimal? MaxDiscountAmount { get; set; }
    public decimal MinSubtotal { get; set; }
    public string? RequiredTier { get; set; }
    public string? Category { get; set; }
    public DateTimeOffset? StartsAt { get; set; }
    public DateTimeOffset? EndsAt { get; set; }
    public bool IsActive { get; set; } = true;
    public int Version { get; set; } = 1;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Decision table persisted as JSON (Muonroi DecisionTable model), versioned.</summary>
public sealed class DecisionTableRecord
{
    public int Id { get; set; }
    public string TenantId { get; set; } = "default";
    public string TableId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string TableJson { get; set; } = string.Empty;
    public int Version { get; set; } = 1;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Execution history / audit: full input, output, decision and per-rule trace.</summary>
public sealed class ExecutionRecord
{
    public Guid Id { get; set; }
    public string Kind { get; set; } = "quote";
    public string TenantId { get; set; } = string.Empty;
    public string CustomerId { get; set; } = string.Empty;
    public string Decision { get; set; } = string.Empty;
    public decimal GrandTotal { get; set; }
    public string RequestJson { get; set; } = string.Empty;
    public string ResponseJson { get; set; } = string.Empty;
    public double DurationMs { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Workflow Studio definition: drag-drop graph JSON, versioned like PromotionRule.
/// Saving creates a new row (Version+1); Status is draft|published.
/// GraphJson keeps the UI Engine contract shape (nodes/edges/metadata).
/// </summary>
public sealed class WorkflowDefinition
{
    public int Id { get; set; }
    public string TenantId { get; set; } = "default";
    public string Name { get; set; } = string.Empty;
    public string Status { get; set; } = "draft";
    public string GraphJson { get; set; } = string.Empty;
    public int Version { get; set; } = 1;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    // Phase 3: automation triggers + from-scratch workflow management.
    public string? Description { get; set; }
    /// <summary>Unguessable token for POST /api/hooks/{key}; stable across versions of a name.</summary>
    public string? WebhookKey { get; set; }
    /// <summary>Next schedule fire time (UTC) for published schedule-trigger workflows.</summary>
    public DateTime? NextRunAtUtc { get; set; }
    public DateTime? LastRunAtUtc { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    /// <summary>user | agent (Agent API audit).</summary>
    public string CreatedBy { get; set; } = "user";
    public string? AgentName { get; set; }
}

/// <summary>Phase 3 execution history: one real workflow run (webhook/schedule/
/// manual/campaign/CRUD). Input/output facts are JSON with secrets masked.</summary>
public sealed class WorkflowRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string TenantId { get; set; } = "default";
    public int? WorkflowId { get; set; }
    public string WorkflowName { get; set; } = string.Empty;
    public int WorkflowVersion { get; set; }
    /// <summary>webhook|schedule|manual|campaign|crud|data-create|data-import</summary>
    public string TriggerType { get; set; } = "manual";
    /// <summary>success|failed|partial</summary>
    public string Status { get; set; } = "success";
    public DateTime StartedAt { get; set; } = DateTime.UtcNow;
    public DateTime FinishedAt { get; set; } = DateTime.UtcNow;
    public double DurationMs { get; set; }
    public string InputJson { get; set; } = "{}";
    public string OutputJson { get; set; } = "{}";
    public string? Error { get; set; }
    /// <summary>user | agent | system (schedule/webhook).</summary>
    public string CreatedBy { get; set; } = "user";
    public List<WorkflowStepRun> Steps { get; set; } = [];
}

/// <summary>One step inside a WorkflowRun: ran/skipped/error with timing + output snapshot.</summary>
public sealed class WorkflowStepRun
{
    public int Id { get; set; }
    public Guid RunId { get; set; }
    public int StepIndex { get; set; }
    public string NodeId { get; set; } = string.Empty;
    public string NodeType { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    /// <summary>ran|skipped|error</summary>
    public string Status { get; set; } = "ran";
    public double DurationMs { get; set; }
    public string EffectText { get; set; } = string.Empty;
    public string OutputJson { get; set; } = "{}";
    public string? Error { get; set; }
}

/// <summary>PDF Studio template: block-list JSON per tenant, versioned like PromotionRule.</summary>
public sealed class PdfTemplateDefinition
{
    public int Id { get; set; }
    public string TenantId { get; set; } = "default";
    public string Name { get; set; } = string.Empty;
    public string DocumentType { get; set; } = "invoice";
    public string Status { get; set; } = "draft";
    public string TemplateJson { get; set; } = string.Empty;
    public int Version { get; set; } = 1;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Dynamic CRUD sandbox record: generic entity stored as JSON.
/// Published CRUD workflows run on create/update/delete of these records.</summary>
public sealed class DynamicRecord
{
    public int Id { get; set; }
    public string TenantId { get; set; } = "default";
    public string Entity { get; set; } = string.Empty; // products|customers|orders|promotions
    public string DataJson { get; set; } = "{}";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Outbox log: notifications/approvals/campaign sends are recorded here.
/// No real email/SMS is sent — this is the honest demo boundary.</summary>
public sealed class OutboxEntry
{
    public int Id { get; set; }
    public string TenantId { get; set; } = "default";
    /// <summary>notification|approval|campaign|pdf|coupon</summary>
    public string Kind { get; set; } = "notification";
    public string Recipient { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Studio user account (email/password, PBKDF2 hash), bound to one tenant/shop.</summary>
public sealed class AppUser
{
    public int Id { get; set; }
    /// <summary>Normalized lower-case email; unique.</summary>
    public string Email { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public string TenantId { get; set; } = "default";
    /// <summary>Admin | User within the tenant (see Permissions).</summary>
    public string Role { get; set; } = "User";
    /// <summary>Host-side platform admin (manages tenants), ASP.NET Zero style.
    /// Host admins use the pseudo-tenant "host".</summary>
    public bool IsHostAdmin { get; set; }
    /// <summary>false = account suspended: login blocked and existing
    /// sessions rejected at every fresh permission check.</summary>
    public bool IsActive { get; set; } = true;
    /// <summary>Explicit permission list as JSON array; null = role default
    /// (see Permissions.For). tenants.manage is filtered for non-host.</summary>
    public string? PermissionsJson { get; set; }
    /// <summary>true = one-tap guest account owning an ephemeral demo tenant.</summary>
    public bool IsGuest { get; set; }
    /// <summary>Org unit (phòng ban/nhóm) inside the tenant; its permission
    /// grants (plus ancestors') are unioned into the effective permissions.</summary>
    public int? OrgUnitId { get; set; }
    /// <summary>Session revocation counter (P4-A): every issued token
    /// carries the value at issue time ("sv" claim); logout increments it
    /// so retained Bearer tokens / leftover cookies die server-side
    /// instead of living out their 12h JWT lifetime.</summary>
    public int SessionVersion { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Org unit tree node inside one tenant. PermissionsJson is a JSON
/// array of permission keys granted to members of this unit and (by
/// inheritance) all descendant units.</summary>
public sealed class OrgUnit
{
    public int Id { get; set; }
    public string TenantId { get; set; } = "default";
    public string Name { get; set; } = string.Empty;
    public int? ParentId { get; set; }
    public string? PermissionsJson { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>One subscription per tenant (billing). Plan mirrors Shop.Edition
/// (Free|Pro|Enterprise); Provider is "simulated" until a real chuyển khoản/VNPay/MoMo adapter
/// lands behind Muonroi.Billing.Abstractions.IBillingProvider.</summary>
/// <summary>Tenant API key (Pro plan feature): only the SHA-256 hash is
/// stored; the raw key is shown exactly once at creation.</summary>
public sealed class TenantApiKey
{
    public int Id { get; set; }
    public string TenantId { get; set; } = "default";
    public string Name { get; set; } = string.Empty;
    public string Prefix { get; set; } = string.Empty;
    public string KeyHash { get; set; } = string.Empty;
    public string CreatedByEmail { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? RevokedAt { get; set; }
    /// <summary>Client-supplied Idempotency-Key of the create request:
    /// a double-click / retry with the same key returns the same row
    /// instead of minting a second key. Null for legacy rows.</summary>
    public string? IdempotencyKey { get; set; }
}

public sealed class Subscription
{
    public int Id { get; set; }
    public string TenantId { get; set; } = "default";
    public string Plan { get; set; } = "Free";
    /// <summary>active | trialing | past-due | cancelled</summary>
    public string Status { get; set; } = "active";
    public string Provider { get; set; } = "simulated";
    public string? ProviderCustomerId { get; set; }
    public string? ProviderSubscriptionId { get; set; }
    public DateTime CurrentPeriodStart { get; set; } = DateTime.UtcNow;
    public DateTime CurrentPeriodEnd { get; set; } = DateTime.UtcNow.AddMonths(1);
    public bool CancelAtPeriodEnd { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Simulated (or future chuyển khoản/VNPay/MoMo) invoice. Amount in VND
/// (BillingService.Currency); simulated invoices are clearly labelled
/// and never charge a real card.</summary>
public sealed class BillingInvoice
{
    public int Id { get; set; }
    public string TenantId { get; set; } = "default";
    public string Plan { get; set; } = "Free";
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "VND";
    /// <summary>paid | open | void</summary>
    public string Status { get; set; } = "paid";
    public string Provider { get; set; } = "simulated";
    public string? ProviderRef { get; set; }
    public DateTime PeriodStart { get; set; }
    public DateTime PeriodEnd { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Admin write-operation audit trail (tenant/user management).
/// Details is a human summary; passwords are never recorded.</summary>
public sealed class AuditLog
{
    public int Id { get; set; }
    public int ActorUserId { get; set; }
    public string ActorEmail { get; set; } = string.Empty;
    /// <summary>tenant.create|tenant.update|tenant.suspend|tenant.activate|
    /// user.create|user.update|user.suspend|user.activate|user.reset-password</summary>
    public string Action { get; set; } = string.Empty;
    /// <summary>Tenant | User</summary>
    public string TargetType { get; set; } = string.Empty;
    public string TargetId { get; set; } = string.Empty;
    public string TenantId { get; set; } = string.Empty;
    public string Details { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Durable system-log row (P7-B): the Nhật ký page used to read
/// only a 500-entry in-memory ring buffer that a restart wiped. Every
/// Information+ app log entry (masked, secret-scrubbed, tenant-tagged) is
/// now persisted here by DurableLogWriter; AuditLogs remains the
/// business-action trail. Retention: SystemLogs 90 days, AuditLogs 365
/// days by default (Audit:RetentionDays / Audit:AuditRetentionDays).</summary>
public sealed class SystemLogEntry
{
    public long Id { get; set; }
    /// <summary>Null = untagged system entry (host-admin only in the viewer).</summary>
    public string? TenantId { get; set; }
    public string Level { get; set; } = "Information";
    public string Category { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? CorrelationId { get; set; }
    public string? WorkflowRunId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>PDF file generated by a real generatePdf workflow step, stored
/// for download at GET /api/studio/pdf-files/{id} (tenant-scoped).</summary>
public sealed class GeneratedPdfFile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string TenantId { get; set; } = "default";
    public string FileName { get; set; } = string.Empty;
    public string TemplateName { get; set; } = string.Empty;
    public string DocumentType { get; set; } = "invoice";
    public byte[] Bytes { get; set; } = [];
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Per-tenant vault credential (http-header | smtp | slack-webhook |
/// telegram-bot | zalo-oa).
/// Secret values are AES-256-GCM encrypted JSON (see VaultCrypto); only
/// name/type/last4 metadata is ever returned by the API.</summary>
public sealed class TenantCredential
{
    public int Id { get; set; }
    public string TenantId { get; set; } = "default";
    public string Name { get; set; } = string.Empty;
    /// <summary>http-header | smtp | slack-webhook | telegram-bot | zalo-oa</summary>
    public string Type { get; set; } = "http-header";
    /// <summary>base64(nonce || tag || ciphertext) of the JSON value dictionary.</summary>
    public string EncryptedValues { get; set; } = string.Empty;
    /// <summary>Last 4 characters of the primary secret, for display only.</summary>
    public string Last4 { get; set; } = string.Empty;
    public string CreatedByEmail { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Control-plane state for dynamic rulesets (docs/RULE-ENGINE-DEPTH-PLAN.md
/// §1): approval lifecycle + canary targeting per ruleset version. The
/// ruleset payload itself lives in the building-block IRuleSetStore
/// (signed file store); this table only carries the governance metadata the
/// package keeps in its Postgres RuleEngineDbContext.
/// Status: draft | pending | approved | rejected | active.
/// CanaryTenantId/CanaryPercent: when set on an approved version, that
/// tenant (or that percentage of tenants, deterministic hash) executes this
/// version instead of the active one.
/// </summary>
public sealed class RuleSetControlRecord
{
    public int Id { get; set; }
    public string TenantId { get; set; } = "default";
    public string WorkflowName { get; set; } = string.Empty;
    public int Version { get; set; }
    public string Status { get; set; } = "draft";
    public string SubmittedBy { get; set; } = string.Empty;
    public string DecidedBy { get; set; } = string.Empty;
    public string DecisionReason { get; set; } = string.Empty;
    public string? CanaryTenantId { get; set; }
    public int? CanaryPercent { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Golden-set baseline of sample orders for one tenant: the
/// Muonroi.RuleEngine.Testing GoldenSet JSON captured from real pricing,
/// re-run after rule/promotion changes to report which sample orders
/// changed and by how much money. One row per (tenant, set name);
/// re-capturing bumps Version.</summary>
public sealed class GoldenBaselineRecord
{
    public int Id { get; set; }
    public string TenantId { get; set; } = "default";
    public string Name { get; set; } = string.Empty;
    public int Version { get; set; } = 1;
    public string SetJson { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Shop> Shops => Set<Shop>();
    public DbSet<PromotionRule> Promotions => Set<PromotionRule>();
    public DbSet<DecisionTableRecord> DecisionTables => Set<DecisionTableRecord>();
    public DbSet<ExecutionRecord> Executions => Set<ExecutionRecord>();
    public DbSet<WorkflowDefinition> Workflows => Set<WorkflowDefinition>();
    public DbSet<PdfTemplateDefinition> PdfTemplates => Set<PdfTemplateDefinition>();
    public DbSet<DynamicRecord> DynamicRecords => Set<DynamicRecord>();
    public DbSet<OutboxEntry> Outbox => Set<OutboxEntry>();
    public DbSet<WorkflowRun> WorkflowRuns => Set<WorkflowRun>();
    public DbSet<WorkflowStepRun> WorkflowStepRuns => Set<WorkflowStepRun>();
    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<SystemLogEntry> SystemLogs => Set<SystemLogEntry>();
    public DbSet<GeneratedPdfFile> GeneratedPdfFiles => Set<GeneratedPdfFile>();
    public DbSet<TenantCredential> TenantCredentials => Set<TenantCredential>();
    public DbSet<NotifyDelivery> NotifyDeliveries => Set<NotifyDelivery>();
    public DbSet<OrgUnit> OrgUnits => Set<OrgUnit>();
    public DbSet<Subscription> Subscriptions => Set<Subscription>();
    public DbSet<BillingInvoice> BillingInvoices => Set<BillingInvoice>();
    public DbSet<RuleSetControlRecord> RuleSetControls => Set<RuleSetControlRecord>();
    public DbSet<TenantApiKey> TenantApiKeys => Set<TenantApiKey>();
    public DbSet<GoldenBaselineRecord> GoldenBaselines => Set<GoldenBaselineRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Shop>().HasKey(s => s.TenantId);
        modelBuilder.Entity<PromotionRule>().HasIndex(p => new { p.TenantId, p.Code, p.Version }).IsUnique();
        modelBuilder.Entity<DecisionTableRecord>().HasIndex(t => new { t.TenantId, t.TableId }).IsUnique();
        modelBuilder.Entity<ExecutionRecord>().HasIndex(e => new { e.TenantId, e.CustomerId, e.CreatedAt });
        modelBuilder.Entity<WorkflowDefinition>().HasIndex(w => new { w.TenantId, w.Name, w.Version }).IsUnique();
        modelBuilder.Entity<PdfTemplateDefinition>().HasIndex(t => new { t.TenantId, t.Name, t.Version }).IsUnique();
        modelBuilder.Entity<DynamicRecord>().HasIndex(r => new { r.TenantId, r.Entity });
        modelBuilder.Entity<OutboxEntry>().HasIndex(o => new { o.TenantId, o.CreatedAt });
        modelBuilder.Entity<WorkflowDefinition>().HasIndex(w => w.WebhookKey);
        modelBuilder.Entity<WorkflowRun>().HasIndex(r => new { r.TenantId, r.StartedAt });
        modelBuilder.Entity<WorkflowRun>().HasIndex(r => r.WorkflowId);
        modelBuilder.Entity<WorkflowRun>()
            .HasMany(r => r.Steps).WithOne().HasForeignKey(s => s.RunId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<WorkflowStepRun>().HasIndex(s => new { s.RunId, s.StepIndex });
        modelBuilder.Entity<AppUser>().HasIndex(u => u.Email).IsUnique();
        modelBuilder.Entity<AuditLog>().HasIndex(a => new { a.TenantId, a.CreatedAt });
        modelBuilder.Entity<AuditLog>().HasIndex(a => new { a.TenantId, a.Action, a.CreatedAt });
        modelBuilder.Entity<SystemLogEntry>().HasIndex(l => new { l.TenantId, l.CreatedAt });
        modelBuilder.Entity<SystemLogEntry>().HasIndex(l => l.CreatedAt);
        modelBuilder.Entity<GeneratedPdfFile>().HasIndex(f => new { f.TenantId, f.CreatedAt });
        modelBuilder.Entity<TenantCredential>().HasIndex(c => new { c.TenantId, c.Name }).IsUnique();
        modelBuilder.Entity<TenantCredential>().HasIndex(c => new { c.TenantId, c.Type });
        modelBuilder.Entity<NotifyDelivery>().HasIndex(d => new { d.TenantId, d.CreatedAt });
        modelBuilder.Entity<OrgUnit>().HasIndex(o => new { o.TenantId, o.ParentId });
        modelBuilder.Entity<Subscription>().HasIndex(s => s.TenantId).IsUnique();
        modelBuilder.Entity<TenantApiKey>()
            .HasIndex(k => new { k.TenantId, k.IdempotencyKey }).IsUnique()
            .HasFilter("\"IdempotencyKey\" IS NOT NULL");
        modelBuilder.Entity<BillingInvoice>().HasIndex(i => new { i.TenantId, i.CreatedAt });
        modelBuilder.Entity<RuleSetControlRecord>()
            .HasIndex(r => new { r.TenantId, r.WorkflowName, r.Version }).IsUnique();
        modelBuilder.Entity<GoldenBaselineRecord>()
            .HasIndex(g => new { g.TenantId, g.Name }).IsUnique();
    }
}
