using System.Text.Json;
using MediatR;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;

namespace CompanyService.Application.Behaviors;

/// <summary>Маркер для запитів (ЛИШЕ читання), результат яких кешується в Redis (cache-aside).</summary>
public interface ICachedQuery
{
    string CacheKey { get; }
    TimeSpan Ttl { get; }
    bool RequiresPrimary => false;
}

public sealed record CompanyCacheOptions(bool BypassAll, bool BypassPrimaryReads);

/// <summary>Маркер для команд (запис), після успіху яких треба видалити ключі з Redis.</summary>
public interface ICacheInvalidatingCommand
{
    IReadOnlyCollection<string> CacheKeysToInvalidate { get; }
}

/// <summary>
/// Cache-aside у спільному Redis. Жодного локального кешу в пам'яті процесу.
/// HIT  -> повертаємо з Redis без звернення до БД.
/// MISS -> читаємо з БД, кладемо в Redis з TTL (+ випадковий розкид проти Cache Avalanche).
/// BYPASS -> Redis недоступний: працюємо напряму з БД (Graceful Degradation).
/// </summary>
public class CachingBehavior<TRequest, TResponse>(
    IDistributedCache cache,
    CompanyCacheOptions options,
    CacheCircuitBreaker breaker,
    ICacheTelemetry telemetry,
    ILogger<CachingBehavior<TRequest, TResponse>> logger
    ) : IPipelineBehavior<TRequest, TResponse> where TRequest : ICachedQuery
{

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<TResponse> Handle(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken)
    {

        var key = request.CacheKey;

        if (options.BypassAll || (options.BypassPrimaryReads && request.RequiresPrimary))
        {
            telemetry.Outcome = CacheOutcome.Bypass;
            return await next();
        }

        if (breaker.IsOpen)
        {
            telemetry.Outcome = CacheOutcome.Bypass;
            logger.LogInformation("Cache BYPASS {Key} (Redis circuit open)", key);
            return await next();
        }

        try
        {
            var cached = await cache.GetAsync(key, cancellationToken);
            if (cached is not null)
            {
                var value = TryDeserialize(cached, key);
                if (value is not null)
                {
                    telemetry.Outcome = CacheOutcome.Hit;
                    logger.LogInformation("Cache HIT  {Key}", key);
                    return value;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            breaker.Trip();
            telemetry.Outcome = CacheOutcome.Bypass;
            logger.LogWarning(ex, "Redis read failed for {Key}: bypassing cache for {Sec}s, reading from DB",
                key, CacheCircuitBreaker.OpenSeconds);
            return await next();
        }

        logger.LogInformation("Cache MISS {Key}", key);
        var response = await next();
        telemetry.Outcome = CacheOutcome.Miss;

        try
        {
            if (response is not null)
            {
                // TTL + 0..20% розкиду: ключі, створені одночасно, не протухають одночасно (Cache Avalanche)
                var ttl = request.Ttl + TimeSpan.FromMilliseconds(request.Ttl.TotalMilliseconds * Random.Shared.NextDouble() * 0.2);
                await cache.SetAsync(
                    key,
                    JsonSerializer.SerializeToUtf8Bytes(response, Json),
                    new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = ttl },
                    cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            breaker.Trip();
            telemetry.Outcome = CacheOutcome.Bypass;
            logger.LogWarning(ex, "Redis write failed for {Key}: bypassing cache for {Sec}s",
                key, CacheCircuitBreaker.OpenSeconds);
        }

        return response;
    }

    private TResponse? TryDeserialize(byte[] bytes, string key)
    {
        try
        {
            return JsonSerializer.Deserialize<TResponse>(bytes, Json);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Corrupted cache entry {Key}, treating as MISS", key);
            return default;
        }
    }
}

/// <summary>
/// Інвалідація кешу після успішного виконання команди (спочатку зміна в БД, потім видалення ключів).
/// Видалення пробуємо завжди, навіть коли короткозамикач відкритий: це важливо для узгодженості.
/// Якщо Redis недоступний — операція запису все одно успішна, а застарілі дані обмежені TTL.
/// </summary>
public class CacheInvalidationBehavior<TRequest, TResponse>(
    IDistributedCache cache,
    CompanyCacheOptions options,
    CacheCircuitBreaker breaker,
    ICacheTelemetry telemetry,
    ILogger<CacheInvalidationBehavior<TRequest, TResponse>> logger
    ) : IPipelineBehavior<TRequest, TResponse> where TRequest : ICacheInvalidatingCommand
{

    public async Task<TResponse> Handle(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken)
    {

        var response = await next();
        if (options.BypassAll)
            return response;

        var keys = request.CacheKeysToInvalidate;
        try
        {
            foreach (var key in keys)
                await cache.RemoveAsync(key, cancellationToken);

            telemetry.InvalidatedKeys = string.Join(",", keys);
            logger.LogInformation("Cache INVALIDATE {Keys}", telemetry.InvalidatedKeys);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            breaker.Trip();
            telemetry.InvalidatedKeys = "FAILED";
            logger.LogWarning(ex, "Redis invalidation failed for {Keys}: data may be stale up to TTL",
                string.Join(",", keys));
        }

        return response;
    }
}
