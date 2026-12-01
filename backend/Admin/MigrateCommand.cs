using backend.Data;
using Microsoft.EntityFrameworkCore;

namespace backend.Admin;

/// <summary>
/// Admin command: applies pending EF Core migrations and exits.
/// Usage: dotnet backend.dll migrate
/// </summary>
public static class MigrateCommand
{
    public static async Task<bool> RunAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        try
        {
            var pendingMigrations = (await db.Database.GetPendingMigrationsAsync()).ToList();

            if (pendingMigrations.Count != 0)
            {
                Console.WriteLine($"Applying {pendingMigrations.Count} pending migration(s).");
                foreach (var pendingMigration in pendingMigrations)
                {
                    Console.WriteLine($" - Applying {pendingMigration}");
                }
                await db.Database.MigrateAsync();
                Console.WriteLine($"Migrated {pendingMigrations.Count} pending migration(s).");
                return true;
            }
            Console.WriteLine("No migrations to apply; database is up to date.");
        
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Migration(s) failed: {ex.GetBaseException().Message}");
            Console.Error.WriteLine(ex.ToString());
            return false;
        }
        
    }
}
