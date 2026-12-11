using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ByggepladsSafety.Api.Data;

internal static class DatabaseSetup
{
    public static async Task MigrateAsync(string connectionString, IConfiguration configuration)
    {
        var connection = new NpgsqlConnectionStringBuilder(connectionString);
        var appPassword = connection.Password;
        if (connection.Username != "safety_app" || string.IsNullOrWhiteSpace(appPassword))
            throw new InvalidOperationException("SafetyDb must use the restricted safety_app role with a password.");

        connection.Username = configuration["POSTGRES_USER"];
        connection.Password = configuration["POSTGRES_PASSWORD"];
        if (string.IsNullOrWhiteSpace(connection.Username) || connection.Username == "safety_app"
            || string.IsNullOrWhiteSpace(connection.Password))
            throw new InvalidOperationException("Migration requires separate PostgreSQL administrator credentials.");

        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection.ConnectionString).Options;
        await using var db = new AppDbContext(options);
        await db.Database.MigrateAsync();

        var permissions = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "incident-append-only.sql"));
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync(permissions);
        // Keep the password in a bound parameter and quote it as a literal inside PostgreSQL.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('safety.app_password', {appPassword}, true)");
        await db.Database.ExecuteSqlRawAsync("""
            DO $$
            BEGIN
                EXECUTE format('ALTER ROLE safety_app PASSWORD %L', current_setting('safety.app_password'));
            END
            $$;
            """);
        await transaction.CommitAsync();
        Console.WriteLine("Database migrations and safety_app permissions applied.");
    }
}
