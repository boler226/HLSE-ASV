using Npgsql;

namespace CompanyService.Infrastructure.Services;

public static class PostgresAvailability
{
    public static bool IsUnavailable(Exception exception) => exception switch
    {
        PostgresException postgres => postgres.SqlState.StartsWith("08", StringComparison.Ordinal)
            || postgres.SqlState is "57P01" or "57P02" or "57P03" or "53300",
        NpgsqlException npgsql => npgsql.IsTransient,
        // Npgsql can throw a bare TimeoutException while opening a connection.
        TimeoutException => true,
        { InnerException: { } inner } => IsUnavailable(inner),
        _ => false
    };
}

public sealed class CompanyDataRoute
{
    public string? ReadSource { get; internal set; }
}
