using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Muonroi.RuleEngine.Abstractions;
using Muonroi.RuleEngine.Core;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Rules;

namespace MuonroiRuleEngine.Api.Services;

public sealed class UnknownTenantException(string tenantId)
    : Exception($"Unknown tenant/shop '{tenantId}'. Seeded tenants: default, fashion-shop.");

/// <summary>Application service: resolve tenant → run Muonroi orchestrator → persist audit.</summary>
public sealed class PricingService(
    AppDbContext db,
    RuleOrchestrator<OrderContext> orchestrator,
    TraceCollector trace,
    Muonroi.Logging.Abstractions.IMLog<PricingService> log)
{
    public async Task<(PricingResponse Response, ShopSettings Settings)> EvaluateAsync(
        PricingRequest request, string kind, CancellationToken ct, bool persistAudit = true)
    {
        Shop shop = await db.Shops.AsNoTracking().FirstOrDefaultAsync(s => s.TenantId == request.TenantId, ct)
            ?? throw new UnknownTenantException(request.TenantId);
        var settings = new ShopSettings(shop.TenantId, shop.ShopName, shop.BrandColor, shop.Currency,
            shop.HighValueThreshold, shop.MaxDiscountRate, shop.ReviewRiskScoreThreshold);
        var context = new OrderContext { Request = request, Settings = settings };

        var sw = Stopwatch.StartNew();
        // BestEffort: collect every rule outcome/reason instead of throwing on first failure.
        OrchestratorResult result = await orchestrator.ExecuteWithResultAsync(
            context, ExecutionMode.BestEffort, cancellationToken: ct);
        sw.Stop();

        FactBag f = result.Facts;
        var response = new PricingResponse
        {
            ExecutionId = Guid.NewGuid(),
            Kind = kind,
            TenantId = shop.TenantId,
            Currency = shop.Currency,
            Decision = f.Get<string>("decision") ?? "reject",
            Subtotal = VndMoney.Round(f.Get<decimal>("subtotal")),
            TotalDiscountRate = f.Get<decimal>("totalDiscountRate"),
            DiscountAmount = VndMoney.Round(f.Get<decimal>("discountAmount")),
            CouponDiscountAmount = VndMoney.Round(f.Get<decimal>("couponDiscountAmount")),
            MerchandiseTotal = VndMoney.Round(f.Get<decimal>("merchandiseTotal")),
            ShippingFee = VndMoney.Round(f.Get<decimal>("shippingFeeFinal")),
            TaxRate = f.Get<decimal>("taxRate"),
            TaxAmount = VndMoney.Round(f.Get<decimal>("taxAmount")),
            GrandTotal = VndMoney.Round(f.Get<decimal>("grandTotal")),
            RequiresReview = f.Get<bool>("requiresReview"),
            RiskScore = f.Get<int>("riskScore"),
            Reasons = f.TryGet<List<string>>(Reasons.Key, out List<string>? reasons) && reasons is not null ? reasons : [],
            Facts = new Dictionary<string, object?>(f.AsReadOnly()),
            Trace = trace.Entries.OrderBy(t => t.Order).ToList(),
            DurationMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
            EvaluatedAt = DateTimeOffset.UtcNow
        };

        using (log.BeginProperty("TenantId", shop.TenantId))
        {
            if (response.Decision == "approve")
                log.Info("Pricing {Kind} tenant {TenantId}: decision {Decision}, total {GrandTotal} {Currency}, " +
                         "risk {RiskScore}, rules {RuleCount}, {DurationMs}ms",
                    kind, shop.TenantId, response.Decision, response.GrandTotal, response.Currency,
                    response.RiskScore, response.Trace.Count, response.DurationMs);
            else
                log.Warn("Pricing {Kind} tenant {TenantId}: decision {Decision}, total {GrandTotal} {Currency}, " +
                         "risk {RiskScore}, reasons {Reasons}, {DurationMs}ms",
                    kind, shop.TenantId, response.Decision, response.GrandTotal, response.Currency,
                    response.RiskScore, string.Join("; ", response.Reasons), response.DurationMs);
        }

        // Studio simulations run on every edit: they must not pollute the audit
        // history nor inflate the risk-velocity execution count.
        if (persistAudit)
        {
            db.Executions.Add(new ExecutionRecord
            {
                Id = response.ExecutionId,
                Kind = kind,
                TenantId = shop.TenantId,
                CustomerId = request.Customer.Id,
                Decision = response.Decision,
                GrandTotal = response.GrandTotal,
                RequestJson = JsonSerializer.Serialize(request, SeedData.JsonOptions),
                ResponseJson = JsonSerializer.Serialize(response, SeedData.JsonOptions),
                DurationMs = response.DurationMs,
                CreatedAt = response.EvaluatedAt.UtcDateTime
            });
            await db.SaveChangesAsync(ct);
        }
        return (response, settings);
    }
}
