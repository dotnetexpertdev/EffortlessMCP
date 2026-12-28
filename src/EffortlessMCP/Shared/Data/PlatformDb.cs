using System.Text;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace EffortlessMCP.Shared.Data;

/// <summary>One EF model. Each feature keeps its own row types private to its Data folder; this class only finds their mappings.</summary>
public sealed class PlatformDb(DbContextOptions<PlatformDb> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(PlatformDb).Assembly);
        foreach (var e in modelBuilder.Model.GetEntityTypes()) foreach (var p in e.GetProperties()) if (p.Name != "Version") p.SetColumnName(Snake(p.Name));
    }
    internal static string Snake(string s) { var b = new StringBuilder(); foreach (var c in s) { if (char.IsUpper(c) && b.Length > 0) b.Append('_'); b.Append(char.ToLowerInvariant(c)); } return b.ToString(); }
}

/// <summary>Who does something, and for which organisation. Every service call carries it.</summary>
public sealed record Actor(string Id, string OrganizationId, string Role);

/// <summary>The only way to reach tenant data: one transaction, with the organisation set for that transaction and no longer.</summary>
public sealed class Tenancy(IDbContextFactory<PlatformDb> factory)
{
    public async Task<T> RunAsync<T>(string organizationId, Func<PlatformDb, Task<T>> work, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(organizationId)) throw new InvalidOperationException("Work on tenant data needs an organisation.");
        await using var db = await factory.CreateDbContextAsync(ct); await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"select set_config('effortlessmcp.organization', {organizationId}, true)", ct);
        try { var r = await work(db); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return r; }
        catch (DbUpdateConcurrencyException) { throw Conflict("Someone else changed this at the same time."); }
        catch (Exception e) when (Find(e) is { SqlState: PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ForeignKeyViolation }) { throw Conflict("This name or record is already in use."); }
    }
    public Task RunAsync(string organizationId, Func<PlatformDb, Task> work, CancellationToken ct) => RunAsync(organizationId, async db => { await work(db); return 0; }, ct);

    /// <summary>For the platform tables and the lookups that return identifiers only. Tenant tables look empty from here.</summary>
    public async Task<T> PlatformAsync<T>(Func<PlatformDb, Task<T>> work, CancellationToken ct) { await using var db = await factory.CreateDbContextAsync(ct); return await work(db); }

    public static CodedException Conflict(string why) => new("CONFLICT", why, "Load the current version and try again.");
    public static CodedException NotFound() => new("NOT_FOUND", "It does not exist, or you do not have access to it.");
    private static PostgresException? Find(Exception? e) { for (; e is not null; e = e.InnerException) if (e is PostgresException p) return p; return null; }
}
