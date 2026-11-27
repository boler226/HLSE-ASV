using CompanyService.API.Health;
using CompanyService.Application.Behaviors;
using CompanyService.Application.Commands.CreateCompany;
using CompanyService.Application.Mappings;
using CompanyService.Application.Validators;
using CompanyService.Infrastructure.DbContext;
using CompanyService.Infrastructure.Services;
using FluentValidation;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// PostgreSQL + Redis + RabbitMQ — весь стан живе назовні процесу
var replicaConnection = builder.Configuration.GetValue("Replication:UseReplica", true)
    ? builder.Configuration.GetConnectionString("PostgreSQLReplica")
    : null;
builder.Services.AddInfrastructure(
    builder.Configuration.GetConnectionString("PostgreSQLConnection")!,
    builder.Configuration.GetConnectionString("Redis")!,
    replicaConnection);
builder.Services.AddSingleton(new CompanyCacheOptions(
    BypassAll: builder.Configuration.GetValue<bool>("Replication:BypassCache"),
    BypassPrimaryReads: !string.IsNullOrWhiteSpace(replicaConnection)));

// Health checks (GET /health): PostgreSQL => Unhealthy(503), Redis => Degraded(200)
builder.Services.AddHealthChecks()
    .AddCheck<PostgresHealthCheck>("postgres")
    .AddCheck<RedisHealthCheck>("redis");

// Лаба 4: телеметрія кешу (на запит) та короткозамикач Redis (на процес)
builder.Services.AddScoped<ICacheTelemetry, CacheTelemetry>();
builder.Services.AddSingleton<CacheCircuitBreaker>();

builder.WebHost.ConfigureKestrel(options => {
    options.ListenAnyIP(5001); // HTTP
});

builder.Services.AddCors(options => {
    options.AddDefaultPolicy(policy => {
        policy.AllowAnyOrigin()
        .AllowAnyHeader()
        .AllowAnyMethod()
        .WithExposedHeaders("X-Instance-ID", "X-Cache", "X-Cache-Invalidated", "X-DB-Source");
    });
});

builder.Services.AddAutoMapper(typeof(CompanyMappingProfile).Assembly);
builder.Services.AddMediatR(cfg => {
    cfg.RegisterServicesFromAssembly(typeof(CreateCompanyCommandHandler).Assembly);
    cfg.AddOpenBehavior(typeof(CachingBehavior<,>));            // cache-aside для ICachedQuery
    cfg.AddOpenBehavior(typeof(CacheInvalidationBehavior<,>));  // інвалідація для ICacheInvalidatingCommand
});
builder.Services.AddValidatorsFromAssembly(typeof(CreateCompanyValidator).Assembly);

var app = builder.Build();

// Ідентифікація вузла: hostname контейнера (company-1 / company-2 / company-3).
var instanceId = Environment.MachineName;
app.Use(async (ctx, next) => {
    ctx.Response.OnStarting(() => {
        ctx.Response.Headers["X-Instance-ID"] = instanceId;
        if (ctx.RequestServices.GetRequiredService<CompanyDataRoute>().ReadSource is { } source
            && ctx.Response.StatusCode < 400)
            ctx.Response.Headers["X-DB-Source"] = source;

        // Лаба 4: звідки прийшли дані (HIT / MISS / BYPASS) та які ключі інвалідовано
        var cache = ctx.RequestServices.GetService<ICacheTelemetry>();
        if (cache is not null)
        {
            if (cache.Outcome != CacheOutcome.None)
                ctx.Response.Headers["X-Cache"] = cache.Outcome.ToString().ToUpperInvariant();
            if (cache.InvalidatedKeys is not null)
                ctx.Response.Headers["X-Cache-Invalidated"] = cache.InvalidatedKeys;
        }
        return Task.CompletedTask;
    });
    try
    {
        await next();
    }
    catch (Exception ex) when (ctx.Request.Path.StartsWithSegments("/api/Companies")
        && !ctx.Response.HasStarted && !ctx.RequestAborted.IsCancellationRequested
        && PostgresAvailability.IsUnavailable(ex))
    {
        app.Logger.LogWarning(ex, "PostgreSQL unavailable for {Method} {Path}", ctx.Request.Method, ctx.Request.Path);
        var write = HttpMethods.IsPost(ctx.Request.Method) || HttpMethods.IsPut(ctx.Request.Method)
            || HttpMethods.IsPatch(ctx.Request.Method) || HttpMethods.IsDelete(ctx.Request.Method);
        await Results.Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable,
            title: write ? "Database writes unavailable" : "Database read unavailable",
            detail: write ? "Primary PostgreSQL is unavailable. Only replica catalog reads can continue."
                          : "The PostgreSQL node required for this read is unavailable.")
            .ExecuteAsync(ctx);
    }
});

// Лаба 3: штучна затримка для експерименту з асиметричним навантаженням.
// Задається змінною середовища ARTIFICIAL_DELAY_MS (0 = вимкнено). /health не затримується.
var delayMs = int.TryParse(Environment.GetEnvironmentVariable("ARTIFICIAL_DELAY_MS"), out var d) ? d : 0;
if (delayMs > 0)
{
    app.Logger.LogWarning("Artificial delay ENABLED on {Instance}: {Delay} ms", instanceId, delayMs);
    app.Use(async (ctx, next) => {
        if (!ctx.Request.Path.StartsWithSegments("/health"))
            await Task.Delay(delayMs, ctx.RequestAborted);
        await next();
    });
}

app.UseSwagger();
app.UseSwaggerUI(c => {
    c.SwaggerEndpoint("/swagger/v1/swagger.json", "COMPANY SERVICE V1");
    c.RoutePrefix = "";
});

// Міграції при одночасному старті кількох instances:
// PostgreSQL advisory lock гарантує, що Migrate() виконує лише один вузол за раз.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<CompanyDbContext>();
    const long migrationLockId = 727001;

    await db.Database.OpenConnectionAsync(); // одне й те саме з'єднання для lock -> migrate -> unlock
    try
    {
        await db.Database.ExecuteSqlRawAsync($"SELECT pg_advisory_lock({migrationLockId})");
        await db.Database.MigrateAsync();
        await db.Database.ExecuteSqlRawAsync($"SELECT pg_advisory_unlock({migrationLockId})");
    }
    finally
    {
        await db.Database.CloseConnectionAsync();
    }
}

//app.UseHttpsRedirection();
app.UseCors();
app.UseAuthorization();
app.MapControllers();

app.MapHealthChecks("/health", new HealthCheckOptions
{
    ResponseWriter = (ctx, report) => ctx.Response.WriteAsJsonAsync(new
    {
        status = report.Status.ToString(),
        instance = instanceId,
        totalMs = report.TotalDuration.TotalMilliseconds,
        checks = report.Entries.ToDictionary(
            e => e.Key,
            e => new {
                status = e.Value.Status.ToString(),
                description = e.Value.Description,
                ms = e.Value.Duration.TotalMilliseconds
            })
    })
});

app.Run();