using CompanyService.Infrastructure.DbContext;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CompanyService.API.Health;

public class PostgresHealthCheck(CompanyDbContext primary, CompanyReplicaDbContext? replica = null) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var primaryCheck = CanConnectAsync(primary, cancellationToken);
        var replicaCheck = replica is null ? Task.FromResult(false) : CanConnectAsync(replica, cancellationToken);
        var primaryAvailable = await primaryCheck;
        var replicaAvailable = await replicaCheck;

        if (primaryAvailable && (replica is null || replicaAvailable))
            return HealthCheckResult.Healthy(replica is null ? "Primary reachable" : "Primary and replica reachable");
        if (primaryAvailable)
            return HealthCheckResult.Degraded("Replica unavailable, using primary");
        if (replicaAvailable)
            return HealthCheckResult.Degraded("Primary unavailable, replica catalog reads only");
        return HealthCheckResult.Unhealthy("No PostgreSQL node reachable");
    }

    private static async Task<bool> CanConnectAsync(CompanyDbContext db, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await db.Database.ExecuteSqlRawAsync("SELECT 1", cts.Token);
            return true;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
}

/// <summary>Redis недоступний => Degraded (200): сервіс працює напряму з БД, див. CachingBehavior.</summary>
public class RedisHealthCheck(IDistributedCache cache) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await cache.GetAsync("health:probe", cts.Token);
            return HealthCheckResult.Healthy("Redis reachable");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Degraded("Redis unavailable, falling back to DB", ex);
        }
    }
}
