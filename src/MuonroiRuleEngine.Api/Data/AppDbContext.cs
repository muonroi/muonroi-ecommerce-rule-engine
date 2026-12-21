using Microsoft.EntityFrameworkCore;

namespace MuonroiRuleEngine.Api.Data;

/// <summary>A shop = tenant. Thresholds/branding differ per tenant.</summary>
public sealed class Shop
{
    public string TenantId { get; set; } = string.Empty;
    public string ShopName { get; set; } = string.Empty;
    public string BrandColor { get; set; } = "#0c6b6b";
    public string Currency { get; set; } = "USD";
    public decimal HighValueThreshold { get; set; } = 1000m;
    public decimal MaxDiscountRate { get; set; } = 0.40m;
    public int ReviewRiskScoreThreshold { get; set; } = 60;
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
    }
}
