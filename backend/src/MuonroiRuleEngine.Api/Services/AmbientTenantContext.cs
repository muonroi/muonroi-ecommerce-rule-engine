using Muonroi.Tenancy.Abstractions;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Adapter for building-block services that require
/// <see cref="ITenantContext"/> (notably RedisCacheService — AddRedis does
/// not register it, so enabling Redis without this adapter 500s every
/// request that resolves IMCacheService). Delegates to the ambient
/// Muonroi.Tenancy.Core context the tenant middleware already publishes.
/// </summary>
public sealed class AmbientTenantContext : ITenantContext
{
    public string? TenantId
    {
        get => Muonroi.Tenancy.Core.TenantContext.CurrentTenantId;
        set => Muonroi.Tenancy.Core.TenantContext.CurrentTenantId = value;
    }
}
