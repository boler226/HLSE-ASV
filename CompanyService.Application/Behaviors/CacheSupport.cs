namespace CompanyService.Application.Behaviors;

/// <summary>
/// Єдине місце, де визначено схему ключів кешу: &lt;entity&gt;:&lt;selector&gt;[:params].
/// Реальний ключ у Redis має ще префікс InstanceName ("CompanyService:") => CompanyService:company:all
/// </summary>
public static class CacheKeys
{
    public const string AllCompanies = "company:all";
    public static string CompanyById(Guid id) => $"company:id:{id:D}";
}

/// <summary>
/// Регламент TTL. Інвалідація при записі — основний механізм актуальності,
/// TTL — «страховка» на випадок, якщо інвалідація не відбулась (збій Redis, гонка).
/// </summary>
public static class CacheTtl
{
    public static readonly TimeSpan List = TimeSpan.FromSeconds(60);   // список змінюється частіше й дорожчий за entity
    public static readonly TimeSpan Entity = TimeSpan.FromMinutes(5);  // одна компанія змінюється рідко
}

public enum CacheOutcome { None, Hit, Miss, Bypass }

/// <summary>Результат роботи кешу в межах одного HTTP-запиту (для заголовків X-Cache / X-Cache-Invalidated).</summary>
public interface ICacheTelemetry
{
    CacheOutcome Outcome { get; set; }
    string? InvalidatedKeys { get; set; }
}

public sealed class CacheTelemetry : ICacheTelemetry
{
    public CacheOutcome Outcome { get; set; } = CacheOutcome.None;
    public string? InvalidatedKeys { get; set; }
}

/// <summary>
/// Короткозамикач для Redis. Після першої помилки на OpenSeconds секунд кеш пропускається повністю
/// (працюємо напряму з БД), щоб кожен запит не чекав таймаут Redis.
/// Це локальний прапорець «здоров'я» залежності, а не бізнес-стан.
/// </summary>
public sealed class CacheCircuitBreaker
{
    public const int OpenSeconds = 10;
    private long _openUntil;

    public bool IsOpen => Environment.TickCount64 < Interlocked.Read(ref _openUntil);

    public void Trip() => Interlocked.Exchange(ref _openUntil, Environment.TickCount64 + OpenSeconds * 1000L);
}