using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Muonroi.RuleEngine.DecisionTable.Models;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Data;

/// <summary>Zero-setup demo data: 2 tenants, promotions, 3 decision tables.</summary>
public static class SeedData
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>One consistent fashion-shop sample catalog, shared by the
    /// public demo seed and every guest workspace seed (P3 nhánh B): no
    /// laptop/mouse leftovers, no QA/XSS test products. Prices on VND
    /// scale; the 600.000đ coat crosses the manual-review threshold.</summary>
    public static readonly (string Name, string Sku, int Price, int Stock)[]
        FashionSampleProducts =
        [
            ("Áo khoác dạ nữ", "AO-KHOAC-DA", 600_000, 5),
            ("Váy mùa hè", "VAY-MUA-HE", 180_000, 10),
            ("Túi xách da nữ", "TUI-DA-NU", 250_000, 20)
        ];

    /// <summary>Markers of QA/security-test payloads that must never sit in
    /// the public demo seed a shop owner sees first.</summary>
    private static readonly string[] QaPayloadMarkers =
        ["<script", "onerror", "javascript:", "xss", "qa-", "\"qa"];

    /// <summary>Legacy pre-fashion seed electronics (PROMO-05): the old
    /// catalog seeded Laptop Pro 14 / SKU1 and Chuột không dây (Wireless
    /// Mouse) / SKU7 into the shared demo tenant, and a live DB seeded
    /// back then still carries them because the fashion seed only runs
    /// on an empty DynamicRecords table. Matched by exact legacy
    /// name/SKU so a shop owner's own electronics product survives.</summary>
    private static readonly string[] LegacyElectronicsSkus = ["SKU1", "SKU7"];
    private static readonly string[] LegacyElectronicsNames =
        ["Laptop Pro 14", "Chuột không dây", "Wireless Mouse"];

    private static bool IsLegacyElectronicsSeed(DynamicRecord record)
    {
        if (!string.Equals(record.Entity, "products", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(record.DataJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            string? Get(string name) =>
                root.TryGetProperty(name, out JsonElement value) &&
                value.ValueKind == JsonValueKind.String
                    ? value.GetString() : null;
            string? category = Get("category");
            if (!string.Equals(category, "electronics", StringComparison.OrdinalIgnoreCase))
                return false;
            string? sku = Get("sku");
            string? name = Get("name");
            return (sku is not null && LegacyElectronicsSkus.Contains(
                        sku, StringComparer.OrdinalIgnoreCase)) ||
                   (name is not null && LegacyElectronicsNames.Contains(
                        name, StringComparer.OrdinalIgnoreCase));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Demo-owned tenants: the shared public demo
    /// (default / fashion-shop) plus ephemeral guest workspaces
    /// (demo-xxxxxxxx, TTL-deleted). Real shops are never demo tenants.</summary>
    private static bool IsDemoTenant(string tenantId) =>
        tenantId is "default" or "fashion-shop" ||
        tenantId.StartsWith("demo-", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Demo tenants accumulate records from earlier QA sessions (XSS
    /// payload products, "QA quota 5" workflows and the like) and guest
    /// workspaces created before the fashion catalog still carry the
    /// legacy electronics seed (Laptop Pro 14 / Chuột không dây) —
    /// a shared browser profile can keep one such guest shop alive
    /// across many visitors. Sweep QA payloads, legacy electronics and
    /// QA workflows from every demo tenant at startup, normalise the
    /// legacy dress row (DRS1 / "Summer Dress") and top the catalog
    /// back up to the fashion seed, so any visitor — shared demo or
    /// returning guest — sees the clean fashion shop. Real shops are
    /// never touched. Idempotent.
    /// </summary>
    internal static async Task CleanupQaPayloadRecordsAsync(
        AppDbContext db, CancellationToken ct)
    {
        var candidates = await db.DynamicRecords
            .Where(r => r.TenantId == "default" || r.TenantId == "fashion-shop" ||
                        r.TenantId.StartsWith("demo-"))
            .ToListAsync(ct);
        var payloads = candidates.Where(r =>
            QaPayloadMarkers.Any(m =>
                r.DataJson.Contains(m, StringComparison.OrdinalIgnoreCase)) ||
            IsLegacyElectronicsSeed(r)).ToList();
        db.DynamicRecords.RemoveRange(payloads);
        var survivors = candidates.Except(payloads).ToList();

        // QA/test workflows left in demo tenants ("QA quota 5",
        // "RT smoke …") eat the Free quota and confuse shop owners.
        var qaWorkflows = (await db.Workflows
                .Where(w => w.TenantId == "default" || w.TenantId == "fashion-shop" ||
                            w.TenantId.StartsWith("demo-"))
                .ToListAsync(ct))
            .Where(w => w.Name.StartsWith("QA ", StringComparison.OrdinalIgnoreCase) ||
                        w.Name.StartsWith("QA-", StringComparison.OrdinalIgnoreCase) ||
                        w.Name.StartsWith("RT smoke", StringComparison.OrdinalIgnoreCase))
            .ToList();
        db.Workflows.RemoveRange(qaWorkflows);

        // Normalise the legacy dress seed and top every demo tenant
        // that has sample data back up to the fashion catalog.
        foreach (string tenantId in survivors.Select(r => r.TenantId).Distinct())
        {
            var products = survivors
                .Where(r => r.TenantId == tenantId &&
                            string.Equals(r.Entity, "products",
                                StringComparison.OrdinalIgnoreCase))
                .ToList();
            var skus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DynamicRecord product in products)
            {
                try
                {
                    var node = System.Text.Json.Nodes.JsonNode.Parse(product.DataJson)
                        as System.Text.Json.Nodes.JsonObject;
                    if (node is null) continue;
                    string? sku = node["sku"]?.GetValue<string>();
                    // Fashion sample rows seeded/imported earlier can carry
                    // category=electronics (áo/váy/túi hiện "Điện tử", P4-B):
                    // canonical sample SKU/name always means Thời trang.
                    (string Name, string Sku, int Price, int Stock) sample =
                        FashionSampleProducts.FirstOrDefault(s =>
                            string.Equals(s.Sku, sku, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(s.Name, node["name"]?.GetValue<string>(),
                                StringComparison.OrdinalIgnoreCase));
                    if (sample.Sku is not null &&
                        !string.Equals(node["category"]?.GetValue<string>(), "fashion",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        node["category"] = "fashion";
                        product.DataJson = node.ToJsonString();
                        product.UpdatedAt = DateTime.UtcNow;
                    }
                    if (string.Equals(sku, "DRS1", StringComparison.OrdinalIgnoreCase))
                    {
                        node["name"] = "Váy mùa hè";
                        node["sku"] = "VAY-MUA-HE";
                        node["price"] = 180_000;
                        node["currency"] = "VND";
                        node["category"] = "fashion";
                        product.DataJson = node.ToJsonString();
                        product.UpdatedAt = DateTime.UtcNow;
                        sku = "VAY-MUA-HE";
                    }
                    if (sku is not null) skus.Add(sku);
                }
                catch (JsonException) { /* leave malformed rows alone */ }
            }
            foreach ((string name, string sku, int price, int stock) in FashionSampleProducts)
            {
                if (skus.Contains(sku)) continue;
                db.DynamicRecords.Add(new DynamicRecord
                {
                    TenantId = tenantId, Entity = "products",
                    DataJson = JsonSerializer.Serialize(
                        new { name, sku, price, currency = "VND", stock, category = "fashion" },
                        JsonOptions)
                });
            }
        }
        await CleanupDemoSeedQuotaAsync(db, ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// P6-C (blind vòng 8): guest/demo shops created before seed workflows
    /// were marked could sit at 5/5 Free quota (2 seed + 3 user) and block
    /// the very first promotion, and a Free trial could show a simulated
    /// Pro invoice left over from an earlier session. Re-mark untouched
    /// seed workflows (seed name, single version) in demo/guest tenants
    /// only, and drop simulated non-Free invoices from demo-session shops
    /// currently on Free. Real tenants are never touched; a seed workflow
    /// the user already edited (extra version) keeps counting to quota.
    /// Idempotent.
    /// </summary>
    internal static async Task CleanupDemoSeedQuotaAsync(
        AppDbContext db, CancellationToken ct)
    {
        var seedRows = await db.Workflows
            .Where(w => (w.TenantId == "default" || w.TenantId == "fashion-shop" ||
                         w.TenantId.StartsWith("demo-")) &&
                        Services.StudioDefaults.SeedWorkflowNames.Contains(w.Name) &&
                        w.CreatedBy != Services.StudioDefaults.SeedCreatedBy)
            .ToListAsync(ct);
        foreach (var group in seedRows.GroupBy(w => (w.TenantId, w.Name)))
        {
            int versions = await db.Workflows.CountAsync(
                w => w.TenantId == group.Key.TenantId && w.Name == group.Key.Name, ct);
            if (versions != 1) continue;
            foreach (WorkflowDefinition row in group)
                row.CreatedBy = Services.StudioDefaults.SeedCreatedBy;
        }

        var freeDemoTenants = await db.Shops.AsNoTracking()
            .Where(s => s.IsDemoSession && s.Edition == "Free")
            .Select(s => s.TenantId).ToListAsync(ct);
        if (freeDemoTenants.Count > 0)
        {
            var strayInvoices = await db.BillingInvoices
                .Where(i => freeDemoTenants.Contains(i.TenantId) &&
                            i.Provider == "simulated" && i.Plan != "Free")
                .ToListAsync(ct);
            db.BillingInvoices.RemoveRange(strayInvoices);
        }
    }

    public static async Task SeedAsync(AppDbContext db, CancellationToken ct = default)
    {
        await db.Database.EnsureCreatedAsync(ct);
        await EnsureStudioTablesAsync(db, ct);
        if (!await db.Shops.AnyAsync(ct))
        {
            await SeedShopsAsync(db, ct);
        }
        await SeedStudioDefaultsAsync(db, ct);
        await CleanupQaPayloadRecordsAsync(db, ct);
        await SeedHitPolicyTablesAsync(db, ct);
        await NormalizeVndAsync(db, ct);
        await SeedDemoUserAsync(db, ct);
    }

    /// <summary>
    /// EnsureCreated does not add tables to an existing database, so create the
    /// phase-2 Studio tables explicitly (idempotent) for upgraded local DBs.
    /// A fresh database starts empty, but local Docker volumes persist.
    /// </summary>
    private static async Task EnsureStudioTablesAsync(AppDbContext db, CancellationToken ct)
    {
        bool postgres = db.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true;
        string id = postgres ? "\"Id\" SERIAL PRIMARY KEY" : "\"Id\" INTEGER PRIMARY KEY AUTOINCREMENT";
        string dt = postgres ? "TIMESTAMP" : "TEXT";
        string boolean = postgres ? "BOOLEAN" : "INTEGER";
        string falseValue = postgres ? "FALSE" : "0";
        // Interpolated fragments are internal constants (provider-specific DDL), never user input.
#pragma warning disable EF1002
        await db.Database.ExecuteSqlRawAsync($"""
            CREATE TABLE IF NOT EXISTS "Workflows" (
                {id}, "TenantId" TEXT NOT NULL, "Name" TEXT NOT NULL, "Status" TEXT NOT NULL,
                "GraphJson" TEXT NOT NULL, "Version" INTEGER NOT NULL, "CreatedAt" {dt} NOT NULL);
            CREATE TABLE IF NOT EXISTS "PdfTemplates" (
                {id}, "TenantId" TEXT NOT NULL, "Name" TEXT NOT NULL, "DocumentType" TEXT NOT NULL,
                "Status" TEXT NOT NULL, "TemplateJson" TEXT NOT NULL, "Version" INTEGER NOT NULL,
                "CreatedAt" {dt} NOT NULL);
            CREATE TABLE IF NOT EXISTS "DynamicRecords" (
                {id}, "TenantId" TEXT NOT NULL, "Entity" TEXT NOT NULL, "DataJson" TEXT NOT NULL,
                "CreatedAt" {dt} NOT NULL, "UpdatedAt" {dt} NOT NULL);
            CREATE TABLE IF NOT EXISTS "Outbox" (
                {id}, "TenantId" TEXT NOT NULL, "Kind" TEXT NOT NULL, "Recipient" TEXT NOT NULL,
                "Subject" TEXT NOT NULL, "Body" TEXT NOT NULL, "CreatedAt" {dt} NOT NULL);
            CREATE TABLE IF NOT EXISTS "Users" (
                {id}, "Email" TEXT NOT NULL, "DisplayName" TEXT NOT NULL,
                "PasswordHash" TEXT NOT NULL, "TenantId" TEXT NOT NULL, "CreatedAt" {dt} NOT NULL,
                "Role" TEXT NOT NULL DEFAULT 'User', "IsHostAdmin" {boolean} NOT NULL DEFAULT {falseValue});
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_Users_Email" ON "Users" ("Email");
            """, ct);
#pragma warning restore EF1002
        await EnsurePhase3SchemaAsync(db, postgres, id, dt, ct);
        await EnsureAuthSchemaAsync(db, postgres, dt, ct);
        await EnsureRoadmapSchemaAsync(db, postgres, id, dt, ct);
        await EnsureVaultSchemaAsync(db, id, dt, ct);
        await EnsureSaasSchemaAsync(db, postgres, id, dt, ct);
        await EnsureRuleDepthSchemaAsync(db, id, dt, ct);
        await EnsureAutoPromotionSchemaAsync(db, postgres, ct);
        await EnsureGoldenSchemaAsync(db, id, dt, ct);
        await EnsureDurableLogSchemaAsync(db, postgres, dt, ct);
    }

    /// <summary>P7-B durable audit: SystemLogs table (persisted system log,
    /// replaces the restart-wiped in-memory ring buffer as the Nhật ký
    /// source) + audit indexes. Idempotent for live Postgres/SQLite.</summary>
    private static async Task EnsureDurableLogSchemaAsync(
        AppDbContext db, bool postgres, string dt, CancellationToken ct)
    {
        string bigId = postgres ? "\"Id\" BIGSERIAL PRIMARY KEY"
            : "\"Id\" INTEGER PRIMARY KEY AUTOINCREMENT";
#pragma warning disable EF1002
        await db.Database.ExecuteSqlRawAsync($"""
            CREATE TABLE IF NOT EXISTS "SystemLogs" (
                {bigId}, "TenantId" TEXT NULL, "Level" TEXT NOT NULL,
                "Category" TEXT NOT NULL, "Message" TEXT NOT NULL,
                "CorrelationId" TEXT NULL, "WorkflowRunId" TEXT NULL,
                "CreatedAt" {dt} NOT NULL);
            CREATE INDEX IF NOT EXISTS "IX_SystemLogs_Tenant_Created"
                ON "SystemLogs" ("TenantId", "CreatedAt");
            CREATE INDEX IF NOT EXISTS "IX_SystemLogs_Created"
                ON "SystemLogs" ("CreatedAt");
            CREATE INDEX IF NOT EXISTS "IX_AuditLogs_Tenant_Created"
                ON "AuditLogs" ("TenantId", "CreatedAt");
            CREATE INDEX IF NOT EXISTS "IX_AuditLogs_Tenant_Action_Created"
                ON "AuditLogs" ("TenantId", "Action", "CreatedAt");
            """, ct);
#pragma warning restore EF1002
    }

    /// <summary>P5-A additive schema: PromotionRule.Kind/Name so a no-code
    /// wizard promotion (Kind="auto") discounts real orders by itself.
    /// Existing rows are coupons, hence the 'coupon' default; idempotent
    /// ALTER IF NOT EXISTS (Postgres) / PRAGMA check (SQLite).</summary>
    private static async Task EnsureAutoPromotionSchemaAsync(
        AppDbContext db, bool postgres, CancellationToken ct)
    {
        (string Name, string Type)[] columns =
        [
            ("Kind", "TEXT NOT NULL DEFAULT 'coupon'"),
            ("Name", "TEXT NULL")
        ];
#pragma warning disable EF1002
        if (postgres)
        {
            foreach ((string name, string type) in columns)
                await db.Database.ExecuteSqlRawAsync(
                    $"ALTER TABLE \"Promotions\" ADD COLUMN IF NOT EXISTS \"{name}\" {type}", ct);
        }
        else
        {
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = "PRAGMA table_info(\"Promotions\")";
            if (cmd.Connection!.State != System.Data.ConnectionState.Open)
                await cmd.Connection.OpenAsync(ct);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) existing.Add(reader.GetString(1));
            foreach ((string name, string type) in columns)
                if (!existing.Contains(name))
                    await db.Database.ExecuteSqlRawAsync(
                        $"ALTER TABLE \"Promotions\" ADD COLUMN \"{name}\" {type}", ct);
        }
#pragma warning restore EF1002
    }

    /// <summary>Roadmap additive schema: admin write ops (suspend flags,
    /// explicit permissions, audit trail) + generated PDF files. Idempotent
    /// CREATE/ALTER IF NOT EXISTS so the live Postgres upgrades in place.</summary>
    private static async Task EnsureRoadmapSchemaAsync(
        AppDbContext db, bool postgres, string id, string dt, CancellationToken ct)
    {
        string guid = postgres ? "UUID" : "TEXT";
        string blob = postgres ? "BYTEA" : "BLOB";
#pragma warning disable EF1002
        await db.Database.ExecuteSqlRawAsync($"""
            CREATE TABLE IF NOT EXISTS "AuditLogs" (
                {id}, "ActorUserId" INTEGER NOT NULL, "ActorEmail" TEXT NOT NULL,
                "Action" TEXT NOT NULL, "TargetType" TEXT NOT NULL,
                "TargetId" TEXT NOT NULL, "TenantId" TEXT NOT NULL,
                "Details" TEXT NOT NULL, "CreatedAt" {dt} NOT NULL);
            CREATE TABLE IF NOT EXISTS "GeneratedPdfFiles" (
                "Id" {guid} PRIMARY KEY, "TenantId" TEXT NOT NULL,
                "FileName" TEXT NOT NULL, "TemplateName" TEXT NOT NULL,
                "DocumentType" TEXT NOT NULL, "Bytes" {blob} NOT NULL,
                "CreatedAt" {dt} NOT NULL);
            """, ct);
#pragma warning restore EF1002
    }

    /// <summary>Credentials vault additive schema (per-tenant encrypted
    /// credentials). Idempotent CREATE IF NOT EXISTS for live Postgres.</summary>
    private static async Task EnsureVaultSchemaAsync(
        AppDbContext db, string id, string dt, CancellationToken ct)
    {
#pragma warning disable EF1002
        await db.Database.ExecuteSqlRawAsync($"""
            CREATE TABLE IF NOT EXISTS "TenantCredentials" (
                {id}, "TenantId" TEXT NOT NULL, "Name" TEXT NOT NULL,
                "Type" TEXT NOT NULL, "EncryptedValues" TEXT NOT NULL,
                "Last4" TEXT NOT NULL, "CreatedByEmail" TEXT NOT NULL,
                "CreatedAt" {dt} NOT NULL);
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_TenantCredentials_TenantId_Name"
                ON "TenantCredentials" ("TenantId", "Name");
            CREATE INDEX IF NOT EXISTS "IX_TenantCredentials_TenantId_Type"
                ON "TenantCredentials" ("TenantId", "Type");
            CREATE TABLE IF NOT EXISTS "NotifyDeliveries" (
                {id}, "TenantId" TEXT NOT NULL, "Channel" TEXT NOT NULL,
                "Status" TEXT NOT NULL, "TargetId" TEXT NOT NULL,
                "Message" TEXT NOT NULL, "Detail" TEXT NULL, "CreatedAt" {dt} NOT NULL);
            CREATE INDEX IF NOT EXISTS "IX_NotifyDeliveries_Tenant_Created"
                ON "NotifyDeliveries" ("TenantId", "CreatedAt");
            """, ct);
#pragma warning restore EF1002
    }

    /// <summary>SaaS batch additive schema: demo-session flags, guest/org
    /// columns, org units, subscriptions, billing invoices. Idempotent
    /// CREATE/ALTER IF NOT EXISTS so live Postgres upgrades in place.</summary>
    private static async Task EnsureSaasSchemaAsync(
        AppDbContext db, bool postgres, string id, string dt, CancellationToken ct)
    {
        string boolean = postgres ? "BOOLEAN" : "INTEGER";
        string falseValue = postgres ? "FALSE" : "0";
        string money = postgres ? "NUMERIC" : "TEXT";
#pragma warning disable EF1002
        await db.Database.ExecuteSqlRawAsync($"""
            CREATE TABLE IF NOT EXISTS "OrgUnits" (
                {id}, "TenantId" TEXT NOT NULL, "Name" TEXT NOT NULL,
                "ParentId" INTEGER NULL, "PermissionsJson" TEXT NULL,
                "CreatedAt" {dt} NOT NULL);
            CREATE TABLE IF NOT EXISTS "Subscriptions" (
                {id}, "TenantId" TEXT NOT NULL, "Plan" TEXT NOT NULL,
                "Status" TEXT NOT NULL, "Provider" TEXT NOT NULL,
                "ProviderCustomerId" TEXT NULL, "ProviderSubscriptionId" TEXT NULL,
                "CurrentPeriodStart" {dt} NOT NULL, "CurrentPeriodEnd" {dt} NOT NULL,
                "CancelAtPeriodEnd" {boolean} NOT NULL DEFAULT {falseValue},
                "CreatedAt" {dt} NOT NULL, "UpdatedAt" {dt} NOT NULL);
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_Subscriptions_TenantId"
                ON "Subscriptions" ("TenantId");
            CREATE TABLE IF NOT EXISTS "TenantApiKeys" (
                {id}, "TenantId" TEXT NOT NULL, "Name" TEXT NOT NULL,
                "Prefix" TEXT NOT NULL, "KeyHash" TEXT NOT NULL,
                "CreatedByEmail" TEXT NOT NULL, "CreatedAt" {dt} NOT NULL,
                "RevokedAt" {dt} NULL);
            CREATE INDEX IF NOT EXISTS "IX_TenantApiKeys_TenantId"
                ON "TenantApiKeys" ("TenantId");
            CREATE TABLE IF NOT EXISTS "BillingInvoices" (
                {id}, "TenantId" TEXT NOT NULL, "Plan" TEXT NOT NULL,
                "Amount" {money} NOT NULL, "Currency" TEXT NOT NULL,
                "Status" TEXT NOT NULL, "Provider" TEXT NOT NULL,
                "ProviderRef" TEXT NULL, "PeriodStart" {dt} NOT NULL,
                "PeriodEnd" {dt} NOT NULL, "CreatedAt" {dt} NOT NULL);
            """, ct);
        (string Table, string Name, string Type)[] columns =
        [
            ("Shops", "IsDemoSession", $"{boolean} NOT NULL DEFAULT {falseValue}"),
            ("Shops", "DemoExpiresAt", $"{dt} NULL"),
            ("Shops", "DemoLastSeenAt", $"{dt} NULL"),
            ("Users", "IsGuest", $"{boolean} NOT NULL DEFAULT {falseValue}"),
            ("Users", "OrgUnitId", "INTEGER NULL"),
            // P3-A: chống bấm đúp tạo khoá API (idempotency phía máy chủ).
            ("TenantApiKeys", "IdempotencyKey", "TEXT NULL")
        ];
        if (postgres)
        {
            foreach ((string table, string name, string type) in columns)
                await db.Database.ExecuteSqlRawAsync(
                    $"ALTER TABLE \"{table}\" ADD COLUMN IF NOT EXISTS \"{name}\" {type}", ct);
        }
        else
        {
            foreach (string table in columns.Select(c => c.Table).Distinct())
            {
                var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                await using var cmd = db.Database.GetDbConnection().CreateCommand();
                cmd.CommandText = $"PRAGMA table_info(\"{table}\")";
                if (cmd.Connection!.State != System.Data.ConnectionState.Open)
                    await cmd.Connection.OpenAsync(ct);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) existing.Add(reader.GetString(1));
                foreach ((string t, string name, string type) in columns.Where(c => c.Table == table))
                    if (!existing.Contains(name))
                        await db.Database.ExecuteSqlRawAsync(
                            $"ALTER TABLE \"{t}\" ADD COLUMN \"{name}\" {type}", ct);
            }
        }
        // Unique partial index: một Idempotency-Key chỉ tạo đúng một khoá
        // API trong một shop (NULL = hàng cũ, không bị ràng buộc).
        await db.Database.ExecuteSqlRawAsync("""
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_TenantApiKeys_TenantId_IdempotencyKey"
                ON "TenantApiKeys" ("TenantId", "IdempotencyKey")
                WHERE "IdempotencyKey" IS NOT NULL;
            """, ct);
#pragma warning restore EF1002
    }

    /// <summary>Phase 3 additive schema: webhook/schedule columns on Workflows +
    /// run-history tables. Safe on existing local DBs (checks before ALTER).</summary>
    private static async Task EnsurePhase3SchemaAsync(
        AppDbContext db, bool postgres, string id, string dt, CancellationToken ct)
    {
        string guid = postgres ? "UUID" : "TEXT";
        string real = postgres ? "DOUBLE PRECISION" : "REAL";
#pragma warning disable EF1002
        await db.Database.ExecuteSqlRawAsync($"""
            CREATE TABLE IF NOT EXISTS "WorkflowRuns" (
                "Id" {guid} PRIMARY KEY, "TenantId" TEXT NOT NULL, "WorkflowId" INTEGER NULL,
                "WorkflowName" TEXT NOT NULL, "WorkflowVersion" INTEGER NOT NULL,
                "TriggerType" TEXT NOT NULL, "Status" TEXT NOT NULL,
                "StartedAt" {dt} NOT NULL, "FinishedAt" {dt} NOT NULL, "DurationMs" {real} NOT NULL,
                "InputJson" TEXT NOT NULL, "OutputJson" TEXT NOT NULL, "Error" TEXT NULL,
                "CreatedBy" TEXT NOT NULL DEFAULT 'user');
            CREATE TABLE IF NOT EXISTS "WorkflowStepRuns" (
                {id}, "RunId" {guid} NOT NULL, "StepIndex" INTEGER NOT NULL,
                "NodeId" TEXT NOT NULL, "NodeType" TEXT NOT NULL, "Label" TEXT NOT NULL,
                "Status" TEXT NOT NULL, "DurationMs" {real} NOT NULL,
                "EffectText" TEXT NOT NULL, "OutputJson" TEXT NOT NULL, "Error" TEXT NULL);
            """, ct);
        (string Name, string Type)[] columns =
        [
            ("Description", "TEXT NULL"), ("WebhookKey", "TEXT NULL"),
            ("NextRunAtUtc", $"{dt} NULL"), ("LastRunAtUtc", $"{dt} NULL"),
            ("UpdatedAt", $"{dt} NULL"),
            ("CreatedBy", "TEXT NOT NULL DEFAULT 'user'"), ("AgentName", "TEXT NULL")
        ];
        if (postgres)
        {
            foreach ((string name, string type) in columns)
                await db.Database.ExecuteSqlRawAsync(
                    $"ALTER TABLE \"Workflows\" ADD COLUMN IF NOT EXISTS \"{name}\" {type}", ct);
        }
        else
        {
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = "PRAGMA table_info(\"Workflows\")";
            if (cmd.Connection!.State != System.Data.ConnectionState.Open)
                await cmd.Connection.OpenAsync(ct);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) existing.Add(reader.GetString(1));
            foreach ((string name, string type) in columns)
                if (!existing.Contains(name))
                    await db.Database.ExecuteSqlRawAsync(
                        $"ALTER TABLE \"Workflows\" ADD COLUMN \"{name}\" {type}", ct);
        }
        await db.Database.ExecuteSqlRawAsync(
            "UPDATE \"Workflows\" SET \"UpdatedAt\" = \"CreatedAt\" WHERE \"UpdatedAt\" IS NULL", ct);
        if (postgres)
        {
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"WorkflowRuns\" ADD COLUMN IF NOT EXISTS \"CreatedBy\" TEXT NOT NULL DEFAULT 'user'", ct);
        }
        else
        {
            var runColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using var cmd2 = db.Database.GetDbConnection().CreateCommand();
            cmd2.CommandText = "PRAGMA table_info(\"WorkflowRuns\")";
            if (cmd2.Connection!.State != System.Data.ConnectionState.Open)
                await cmd2.Connection.OpenAsync(ct);
            await using var reader2 = await cmd2.ExecuteReaderAsync(ct);
            while (await reader2.ReadAsync(ct)) runColumns.Add(reader2.GetString(1));
            if (!runColumns.Contains("CreatedBy"))
                await db.Database.ExecuteSqlRawAsync(
                    "ALTER TABLE \"WorkflowRuns\" ADD COLUMN \"CreatedBy\" TEXT NOT NULL DEFAULT 'user'", ct);
        }
#pragma warning restore EF1002
    }

    /// <summary>Additive auth/SaaS columns on existing DBs (Users role/host,
    /// Shops edition/subscription). Idempotent on SQLite + Postgres.</summary>
    private static async Task EnsureAuthSchemaAsync(
        AppDbContext db, bool postgres, string dt, CancellationToken ct)
    {
        (string Table, string Name, string Type)[] columns =
        [
            ("Users", "Role", "TEXT NOT NULL DEFAULT 'User'"),
            ("Users", "IsHostAdmin",
                postgres ? "BOOLEAN NOT NULL DEFAULT FALSE" : "INTEGER NOT NULL DEFAULT 0"),
            ("Shops", "Edition", "TEXT NOT NULL DEFAULT 'Free'"),
            ("Shops", "SubscriptionStatus", "TEXT NOT NULL DEFAULT 'active'"),
            ("Shops", "SubscriptionEndsAt", $"{dt} NULL"),
            // Roadmap admin write ops: suspend flags + explicit permissions.
            ("Shops", "IsActive",
                postgres ? "BOOLEAN NOT NULL DEFAULT TRUE" : "INTEGER NOT NULL DEFAULT 1"),
            ("Users", "IsActive",
                postgres ? "BOOLEAN NOT NULL DEFAULT TRUE" : "INTEGER NOT NULL DEFAULT 1"),
            ("Users", "PermissionsJson", "TEXT NULL"),
            // P4-A logout revocation counter (see AppUser.SessionVersion).
            ("Users", "SessionVersion", "INTEGER NOT NULL DEFAULT 0")
        ];
#pragma warning disable EF1002
        if (postgres)
        {
            foreach ((string table, string name, string type) in columns)
                await db.Database.ExecuteSqlRawAsync(
                    $"ALTER TABLE \"{table}\" ADD COLUMN IF NOT EXISTS \"{name}\" {type}", ct);
        }
        else
        {
            foreach (string table in columns.Select(c => c.Table).Distinct())
            {
                var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                await using var cmd = db.Database.GetDbConnection().CreateCommand();
                cmd.CommandText = $"PRAGMA table_info(\"{table}\")";
                if (cmd.Connection!.State != System.Data.ConnectionState.Open)
                    await cmd.Connection.OpenAsync(ct);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) existing.Add(reader.GetString(1));
                foreach ((string t, string name, string type) in columns.Where(c => c.Table == table))
                    if (!existing.Contains(name))
                        await db.Database.ExecuteSqlRawAsync(
                            $"ALTER TABLE \"{t}\" ADD COLUMN \"{name}\" {type}", ct);
            }
        }
#pragma warning restore EF1002
    }

    internal static async Task SeedStudioDefaultsAsync(AppDbContext db, CancellationToken ct)
    {
        if (!await db.Workflows.AnyAsync(ct))
        {
            var graph = Services.StudioDefaults.DefaultWorkflow();
            db.Workflows.Add(new WorkflowDefinition
            {
                TenantId = "default", Name = Services.StudioDefaults.DefaultPricingWorkflowName,
                Status = "published", CreatedBy = Services.StudioDefaults.SeedCreatedBy,
                GraphJson = JsonSerializer.Serialize(graph, JsonOptions), Version = 1
            });
        }
        if (!await db.Workflows.AnyAsync(w =>
                w.TenantId == "default" &&
                w.Name == Services.StudioDefaults.PackingFeeWorkflowName, ct))
        {
            db.Workflows.Add(new WorkflowDefinition
            {
                TenantId = "default",
                Name = Services.StudioDefaults.PackingFeeWorkflowName,
                Status = "published", CreatedBy = Services.StudioDefaults.SeedCreatedBy,
                GraphJson = JsonSerializer.Serialize(
                    Services.StudioDefaults.PackingFeeTemplate(), JsonOptions),
                Version = 1
            });
        }
        if (!await db.PdfTemplates.AnyAsync(ct))
        {
            var template = Services.StudioDefaults.DefaultPdfTemplate();
            db.PdfTemplates.Add(new PdfTemplateDefinition
            {
                TenantId = "default", Name = template.Name, DocumentType = template.DocumentType,
                Status = "published",
                TemplateJson = JsonSerializer.Serialize(template, JsonOptions), Version = 1
            });
        }
        if (!await db.DynamicRecords.AnyAsync(ct))
        {
            void Add(string entity, object data) => db.DynamicRecords.Add(new DynamicRecord
            {
                TenantId = "default", Entity = entity,
                DataJson = JsonSerializer.Serialize(data, JsonOptions)
            });
            // Sample data on VND scale, one consistent fashion shop: the
            // 600.000đ coat order crosses the 500.000đ manual-review
            // threshold on the first try.
            foreach ((string name, string sku, int price, int stock) in FashionSampleProducts)
                Add("products", new { name, sku, price, currency = "VND", stock, category = "fashion" });
            Add("customers", new { name = "An Nguyễn", email = "an@example.com", tier = "vip", totalSpent = 5200000, currency = "VND", lastOrderDays = 3 });
            Add("customers", new { name = "Bình Trần", email = "binh@example.com", tier = "standard", totalSpent = 240000, currency = "VND", lastOrderDays = 45 });
            Add("customers", new { name = "Chi Lê", email = "chi@example.com", tier = "gold", totalSpent = 1800000, currency = "VND", lastOrderDays = 10 });
            Add("customers", new { name = "Dũng Phạm", email = "dung@example.com", tier = "vip", totalSpent = 9100000, currency = "VND", lastOrderDays = 90 });
            Add("customers", new { name = "Em Hoàng", email = "em@example.com", tier = "silver", totalSpent = 640000, currency = "VND", lastOrderDays = 20 });
            Add("orders", new { customerName = "An Nguyễn", total = 600000, currency = "VND", quantity = 1, status = "new" });
            Add("orders", new { customerName = "Chi Lê", total = 360000, currency = "VND", quantity = 2, status = "paid" });
            Add("promotions", new { code = "WELCOME10", discountPercent = 10, maxDiscount = 50000, currency = "VND", active = true });
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Intentionally public demo account so anyone can try the
    /// Studio (documented in README + login screen). Real auth mechanism,
    /// demo-grade credential: change/disable outside the public demo.</summary>
    public const string DemoEmail = "demo@muonroi.com";
    public const string DemoPassword = "Demo@12345";
    public const string HostAdminEmail = "host@muonroi.com";
    public const string HostAdminPassword = "Host@12345";

    internal static async Task SeedDemoUserAsync(AppDbContext db, CancellationToken ct)
    {
        // Demo user = Admin of the demo tenant so every Studio feature is tryable.
        AppUser? demo = await db.Users.FirstOrDefaultAsync(u => u.Email == DemoEmail, ct);
        if (demo is null)
        {
            db.Users.Add(new AppUser
            {
                Email = DemoEmail,
                DisplayName = "Tài khoản demo",
                PasswordHash = Services.PasswordHasher.Hash(DemoPassword),
                TenantId = "default",
                Role = Services.Permissions.RoleAdmin
            });
        }
        else if (demo.Role != Services.Permissions.RoleAdmin)
        {
            demo.Role = Services.Permissions.RoleAdmin;
        }
        // Host admin = platform side, manages tenants (pseudo-tenant "host").
        if (!await db.Users.AnyAsync(u => u.Email == HostAdminEmail, ct))
        {
            db.Users.Add(new AppUser
            {
                Email = HostAdminEmail,
                DisplayName = "Quản trị hệ thống (host)",
                PasswordHash = Services.PasswordHasher.Hash(HostAdminPassword),
                TenantId = "host",
                Role = Services.Permissions.RoleAdmin,
                IsHostAdmin = true
            });
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// VND unification for databases seeded before the switch: shops still
    /// on USD, coupon caps/minimums on dollar scale (&lt; 1.000), decision
    /// tables with legacy thresholds/fees, and the seeded sample records
    /// are moved to đồng scale in place. Idempotent: rows already on VND
    /// scale are untouched, so tenant-customised VND values survive.
    /// </summary>
    internal static async Task NormalizeVndAsync(AppDbContext db, CancellationToken ct)
    {
        foreach (Shop shop in await db.Shops.Where(s => s.Currency == "USD").ToListAsync(ct))
        {
            shop.Currency = "VND";
            shop.HighValueThreshold = VndMoney.HighValueThreshold;
        }

        var descriptions = new Dictionary<string, string>
        {
            ["WELCOME10"] = "Giảm 10%, tối đa 50.000đ",
            ["SALE20"] = "Giảm 20% cho đơn từ 200.000đ, tối đa 100.000đ",
            ["FREESHIP"] = "Miễn phí vận chuyển",
            ["VIPONLY"] = "Chỉ hạng VIP: giảm 15%, tối đa 200.000đ",
            ["FASHION15"] = "Giảm 15% danh mục Thời trang, tối đa 75.000đ"
        };
        foreach (PromotionRule promo in await db.Promotions
                     .Where(p => (p.MaxDiscountAmount != null && p.MaxDiscountAmount < 1000m)
                                 || (p.MinSubtotal > 0 && p.MinSubtotal < 1000m)
                                 || p.Description.Contains("off"))
                     .ToListAsync(ct))
        {
            if (promo.MaxDiscountAmount is { } cap && cap < 1000m)
                promo.MaxDiscountAmount = cap * 1000m;
            if (promo.MinSubtotal is > 0 and < 1000m)
                promo.MinSubtotal *= 1000m;
            if (descriptions.TryGetValue(promo.Code, out string? description))
                promo.Description = description;
        }

        // Legacy decision tables carry dollar thresholds/fees (">= 500",
        // "2.99"); replace those seeded tables with the VND versions.
        var fresh = BuildTables().Concat(BuildHitPolicyTables())
            .ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);
        foreach (DecisionTableRecord record in await db.DecisionTables.ToListAsync(ct))
        {
            // Expressions serialize with escaped '>' (\\u003E= 500), so
            // match on the closing quote: "= 500\"" is legacy, while
            // "= 500000\"" (VND) does not contain it.
            bool legacy = record.TableJson.Contains("= 500\"") ||
                          record.TableJson.Contains("= 1000\"") ||
                          record.TableJson.Contains("2.99") ||
                          record.TableJson.Contains("4.99");
            if (!legacy || !fresh.TryGetValue(record.TableId, out DecisionTable? table))
                continue;
            record.Name = table.Name;
            record.TableJson = JsonSerializer.Serialize(table, JsonOptions);
            record.Version++;
            record.UpdatedAt = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
    }

    internal static async Task SeedShopsAsync(AppDbContext db, CancellationToken ct)
    {

        db.Shops.AddRange(
            new Shop { TenantId = "default", ShopName = "Muonroi Store", BrandColor = "#0c6b6b", Currency = "VND", HighValueThreshold = VndMoney.HighValueThreshold, MaxDiscountRate = 0.40m, ReviewRiskScoreThreshold = 60, Edition = "Enterprise" },
            new Shop { TenantId = "fashion-shop", ShopName = "Fashion Shop", BrandColor = "#7c3aed", Currency = "VND", HighValueThreshold = VndMoney.HighValueThreshold, MaxDiscountRate = 0.30m, ReviewRiskScoreThreshold = 50, Edition = "Enterprise" });

        db.Promotions.AddRange(
            new PromotionRule { TenantId = "default", Code = "WELCOME10", Description = "Giảm 10%, tối đa 50.000đ", DiscountType = "Percent", Value = 0.10m, MaxDiscountAmount = 50_000m },
            new PromotionRule { TenantId = "default", Code = "SALE20", Description = "Giảm 20% cho đơn từ 200.000đ, tối đa 100.000đ", DiscountType = "Percent", Value = 0.20m, MaxDiscountAmount = 100_000m, MinSubtotal = 200_000m },
            new PromotionRule { TenantId = "default", Code = "FREESHIP", Description = "Miễn phí vận chuyển", DiscountType = "FreeShipping", Value = 0m },
            new PromotionRule { TenantId = "default", Code = "VIPONLY", Description = "Chỉ hạng VIP: giảm 15%, tối đa 200.000đ", DiscountType = "Percent", Value = 0.15m, MaxDiscountAmount = 200_000m, RequiredTier = "vip" },
            new PromotionRule { TenantId = "fashion-shop", Code = "FASHION15", Description = "Giảm 15% danh mục Thời trang, tối đa 75.000đ", DiscountType = "Percent", Value = 0.15m, MaxDiscountAmount = 75_000m, Category = "fashion" });

        foreach (DecisionTable table in BuildTables())
        {
            db.DecisionTables.Add(new DecisionTableRecord
            {
                TenantId = "default",
                TableId = table.Id,
                Name = table.Name,
                TableJson = JsonSerializer.Serialize(table, JsonOptions),
                Version = table.Version
            });
        }
        await db.SaveChangesAsync(ct);
    }

    private static DecisionTableColumn Col(string id, string type) =>
        new() { Id = id, Name = id, Label = id, DataType = type };

    private static DecisionTableRow Row(string id, int order, string[] inputs, string[] outputs,
        IReadOnlyList<DecisionTableColumn> inCols, IReadOnlyList<DecisionTableColumn> outCols) => new()
    {
        Id = id,
        Order = order,
        // NOTE: Muonroi executor matches cells positionally by index, so cell order
        // must exactly follow column order.
        InputCells = inputs.Select((e, i) => new DecisionTableCell { ColumnId = inCols[i].Id, Expression = e }).ToList(),
        OutputCells = outputs.Select((e, i) => new DecisionTableCell { ColumnId = outCols[i].Id, Expression = e }).ToList()
    };

    /// <summary>Rule-depth additive schema: ruleset control-plane state
    /// (approval + canary). Idempotent CREATE IF NOT EXISTS for live Postgres.</summary>
    private static async Task EnsureRuleDepthSchemaAsync(
        AppDbContext db, string id, string dt, CancellationToken ct)
    {
#pragma warning disable EF1002
        await db.Database.ExecuteSqlRawAsync($"""
            CREATE TABLE IF NOT EXISTS "RuleSetControls" (
                {id}, "TenantId" TEXT NOT NULL, "WorkflowName" TEXT NOT NULL,
                "Version" INTEGER NOT NULL, "Status" TEXT NOT NULL,
                "SubmittedBy" TEXT NOT NULL, "DecidedBy" TEXT NOT NULL,
                "DecisionReason" TEXT NOT NULL, "CanaryTenantId" TEXT NULL,
                "CanaryPercent" INTEGER NULL,
                "CreatedAt" {dt} NOT NULL, "UpdatedAt" {dt} NOT NULL);
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_RuleSetControls_Tenant_Workflow_Version"
                ON "RuleSetControls" ("TenantId", "WorkflowName", "Version");
            """, ct);
#pragma warning restore EF1002
    }

    /// <summary>Golden-set sample-order baselines (core GoldenSet JSON per
    /// tenant). Idempotent CREATE IF NOT EXISTS for existing DBs.</summary>
    private static async Task EnsureGoldenSchemaAsync(
        AppDbContext db, string id, string dt, CancellationToken ct)
    {
#pragma warning disable EF1002
        await db.Database.ExecuteSqlRawAsync($"""
            CREATE TABLE IF NOT EXISTS "GoldenBaselines" (
                {id}, "TenantId" TEXT NOT NULL, "Name" TEXT NOT NULL,
                "Version" INTEGER NOT NULL, "SetJson" TEXT NOT NULL,
                "CreatedAt" {dt} NOT NULL, "UpdatedAt" {dt} NOT NULL);
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_GoldenBaselines_Tenant_Name"
                ON "GoldenBaselines" ("TenantId", "Name");
            """, ct);
#pragma warning restore EF1002
    }

    /// <summary>Hit-policy demo tables (docs/RULE-ENGINE-DEPTH-PLAN.md §2),
    /// seeded idempotently into the default tenant on every startup so an
    /// existing live DB gains them without a reseed. Existing rows (possibly
    /// edited by an admin) are never overwritten.</summary>
    internal static async Task SeedHitPolicyTablesAsync(AppDbContext db, CancellationToken ct)
    {
        foreach (DecisionTable table in BuildHitPolicyTables())
        {
            bool exists = await db.DecisionTables.AnyAsync(
                t => t.TenantId == "default" && t.TableId == table.Id, ct);
            if (exists) continue;
            db.DecisionTables.Add(new DecisionTableRecord
            {
                TenantId = "default",
                TableId = table.Id,
                Name = table.Name,
                TableJson = JsonSerializer.Serialize(table, JsonOptions),
                Version = table.Version
            });
        }
        await db.SaveChangesAsync(ct);
    }

    public static IReadOnlyList<DecisionTable> BuildHitPolicyTables()
    {
        // CollectSum: stack every applicable promotion discount.
        var pIn = new[] { Col("tier", "string"), Col("subtotal", "number"), Col("couponCount", "number") };
        var pOut = new[] { Col("stackedDiscountRate", "number") };
        var stacking = new DecisionTable
        {
            Id = "promotion-stacking", Name = "Promotion stacking (CollectSum)",
            Description = "Cộng dồn mọi mức giảm khớp: hạng khách + đơn lớn + nhiều coupon",
            HitPolicy = HitPolicy.CollectSum,
            InputColumns = [.. pIn], OutputColumns = [.. pOut],
            Rows =
            [
                Row("vip", 1, ["\"vip\"", "-", "-"], ["0.10"], pIn, pOut),
                Row("gold", 2, ["\"gold\"", "-", "-"], ["0.05"], pIn, pOut),
                Row("big-order", 3, ["-", ">= 500000", "-"], ["0.03"], pIn, pOut),
                Row("multi-coupon", 4, ["-", "-", ">= 2"], ["0.02"], pIn, pOut)
            ]
        };

        // Collect: every risk flag that applies.
        var rIn = new[] { Col("subtotal", "number"), Col("couponCount", "number"), Col("ordersLastHour", "number") };
        var rOut = new[] { Col("riskFlag", "string"), Col("riskPoints", "number") };
        var riskFlags = new DecisionTable
        {
            Id = "risk-flags", Name = "Risk flags (Collect)",
            Description = "Gom mọi cờ rủi ro khớp để duyệt tay",
            HitPolicy = HitPolicy.Collect,
            InputColumns = [.. rIn], OutputColumns = [.. rOut],
            Rows =
            [
                Row("high-value", 1, [">= 500000", "-", "-"], ["\"high-value\"", "40"], rIn, rOut),
                Row("coupon-heavy", 2, ["-", ">= 3", "-"], ["\"coupon-heavy\"", "30"], rIn, rOut),
                Row("order-burst", 3, ["-", "-", ">= 8"], ["\"order-burst\"", "50"], rIn, rOut)
            ]
        };

        // Priority: lowest Order wins (package semantics) — express carrier
        // preference by row order.
        var sIn = new[] { Col("region", "string"), Col("subtotal", "number") };
        var sOut = new[] { Col("carrier", "string"), Col("shippingFee", "number") };
        var shippingPriority = new DecisionTable
        {
            Id = "shipping-priority", Name = "Carrier priority (Priority)",
            Description = "Ưu tiên hãng vận chuyển theo thứ tự dòng (dòng trên thắng)",
            HitPolicy = HitPolicy.Priority,
            InputColumns = [.. sIn], OutputColumns = [.. sOut],
            Rows =
            [
                Row("express-hcm", 1, ["\"VN-HCM\"", ">= 200000"], ["\"express\"", "0"], sIn, sOut),
                Row("standard-hcm", 2, ["\"VN-HCM\"", "-"], ["\"standard\"", "30000"], sIn, sOut),
                Row("standard-any", 3, ["-", "-"], ["\"standard\"", "49000"], sIn, sOut)
            ]
        };

        // Unique: exactly one coupon class may match; overlapping rows are a
        // data error the engine must surface.
        var cIn = new[] { Col("couponType", "string") };
        var cOut = new[] { Col("couponDiscountRate", "number") };
        var couponUnique = new DecisionTable
        {
            Id = "coupon-unique", Name = "Coupon class (Unique)",
            Description = "Mỗi loại coupon khớp đúng một dòng",
            HitPolicy = HitPolicy.Unique,
            InputColumns = [.. cIn], OutputColumns = [.. cOut],
            Rows =
            [
                Row("welcome", 1, ["\"welcome\""], ["0.10"], cIn, cOut),
                Row("sale", 2, ["\"sale\""], ["0.20"], cIn, cOut),
                Row("vip", 3, ["\"vip\""], ["0.15"], cIn, cOut)
            ]
        };

        return [stacking, riskFlags, shippingPriority, couponUnique];
    }

    public static IReadOnlyList<DecisionTable> BuildTables()
    {
        // 1) Extra discount by tier x subtotal (FEEL cells, First hit policy)
        var dIn = new[] { Col("tier", "string"), Col("subtotal", "number") };
        var dOut = new[] { Col("extraDiscountRate", "number") };
        var discount = new DecisionTable
        {
            Id = "discount-pricing", Name = "Giảm thêm theo hạng khách và giá trị đơn",
            Description = "Bảng quyết định (FEEL): dòng khớp đầu tiên thắng; ngưỡng theo VNĐ", HitPolicy = HitPolicy.First,
            InputColumns = [.. dIn], OutputColumns = [.. dOut],
            Rows =
            [
                Row("vip-big", 1, ["\"vip\"", ">= 500000"], ["0.05"], dIn, dOut),
                Row("gold-mid", 2, ["\"gold\"", ">= 300000"], ["0.03"], dIn, dOut),
                Row("silver-mid", 3, ["\"silver\"", ">= 200000"], ["0.02"], dIn, dOut),
                Row("any-huge", 4, ["-", ">= 1000000"], ["0.02"], dIn, dOut),
                Row("default", 5, ["-", "-"], ["0"], dIn, dOut)
            ]
        };

        // 2) Shipping fee by region x subtotal (free-shipping thresholds)
        var sIn = new[] { Col("region", "string"), Col("subtotal", "number") };
        var sOut = new[] { Col("shippingFee", "number") };
        var shipping = new DecisionTable
        {
            Id = "shipping-pricing", Name = "Phí vận chuyển theo khu vực và giá trị đơn",
            Description = "Ngưỡng miễn phí vận chuyển theo khu vực (VNĐ)", HitPolicy = HitPolicy.First,
            InputColumns = [.. sIn], OutputColumns = [.. sOut],
            Rows =
            [
                Row("hcm-free", 1, ["\"VN-HCM\"", ">= 100000"], ["0"], sIn, sOut),
                Row("hcm-paid", 2, ["\"VN-HCM\"", "-"], ["30000"], sIn, sOut),
                Row("hn-free", 3, ["\"VN-HN\"", ">= 150000"], ["0"], sIn, sOut),
                Row("hn-paid", 4, ["\"VN-HN\"", "-"], ["40000"], sIn, sOut),
                Row("intl-free", 5, ["\"INTL\"", ">= 500000"], ["0"], sIn, sOut),
                Row("intl-paid", 6, ["\"INTL\"", "-"], ["299000"], sIn, sOut),
                Row("default", 7, ["-", ">= 200000"], ["0"], sIn, sOut),
                Row("default-paid", 8, ["-", "-"], ["49000"], sIn, sOut)
            ]
        };

        // 3) Tax rate by country
        var tIn = new[] { Col("country", "string") };
        var tOut = new[] { Col("taxRate", "number") };
        var tax = new DecisionTable
        {
            Id = "tax-pricing", Name = "Thuế suất theo quốc gia",
            Description = "Tra thuế VAT theo quốc gia giao hàng", HitPolicy = HitPolicy.First,
            InputColumns = [.. tIn], OutputColumns = [.. tOut],
            Rows =
            [
                Row("vn", 1, ["\"VN\""], ["0.08"], tIn, tOut),
                Row("us", 2, ["\"US\""], ["0.07"], tIn, tOut),
                Row("eu", 3, ["\"DE\""], ["0.20"], tIn, tOut),
                Row("default", 4, ["-"], ["0.05"], tIn, tOut)
            ]
        };

        return [discount, shipping, tax];
    }
}
