using System.Text;
using System.Text.RegularExpressions;
using Npgsql;

namespace EffortlessMCP.Shared.Data;

/// <summary>Applies the embedded SQL files once each, in order, one process at a time, each in its own transaction.</summary>
public static partial class Migrator
{
    /// <summary>Raise this when the application needs a newer schema.</summary>
    public const int ApplicationLevel = 1;
    public sealed record Step(int Number, string Name, string Sql, string Hash, int MinimumLevel);

    public static IReadOnlyList<Step> Steps { get; } = [.. typeof(Migrator).Assembly.GetManifestResourceNames().Where(n => n.StartsWith("migrations/", StringComparison.Ordinal)).Order(StringComparer.Ordinal).Select(n =>
    {
        using var r = new StreamReader(typeof(Migrator).Assembly.GetManifestResourceStream(n)!); var sql = r.ReadToEnd().ReplaceLineEndings("\n"); var name = n["migrations/".Length..^4];
        return new Step(int.Parse(name[..4], System.Globalization.CultureInfo.InvariantCulture), name, sql, JsonText.Hash(Encoding.UTF8.GetBytes(sql)), int.Parse(Level().Match(sql).Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
    })];

    /// <summary>Roles belong to the whole database server, so a migration of another database there can collide with this one. Each step is one transaction, so running again is safe.</summary>
    public static async Task<IReadOnlyList<string>> RunAsync(string connection, string? appPassword, CancellationToken ct, IReadOnlyList<Step>? steps = null)
    {
        for (var i = 1; ; i++)
            try { return await OnceAsync(connection, appPassword, steps, ct); }
            catch (PostgresException e) when (i < 6 && e.SqlState is (PostgresErrorCodes.InternalError or PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.DuplicateObject)) { await Task.Delay(TimeSpan.FromMilliseconds(200 * i), ct); }
    }

    private static async Task<IReadOnlyList<string>> OnceAsync(string connection, string? appPassword, IReadOnlyList<Step>? steps, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connection) { Pooling = false }.ConnectionString); await c.OpenAsync(ct); var done = new List<string>();
        async Task Do(string sql, NpgsqlTransaction? tx = null, params object[] args) { await using var q = new NpgsqlCommand(sql, c, tx) { CommandTimeout = 600 }; foreach (var a in args) q.Parameters.AddWithValue(a); await q.ExecuteNonQueryAsync(ct); }
        await Do("select pg_advisory_lock(7410742901)"); // released when the connection closes
        await Do("create schema if not exists platform; create table if not exists platform.migration (number int primary key, name text not null, hash text not null, minimum_level int not null, applied_at timestamptz not null default now())");
        var have = new Dictionary<int, string>(); await using (var q = new NpgsqlCommand("select number, hash from platform.migration", c)) await using (var r = await q.ExecuteReaderAsync(ct)) while (await r.ReadAsync(ct)) have[r.GetInt32(0)] = r.GetString(1);
        foreach (var s in steps ?? Steps)
        {
            if (have.TryGetValue(s.Number, out var h)) { if (h != s.Hash) throw new CodedException("PREFLIGHT_FAILED", $"Migration {s.Name} was changed after it was applied."); continue; }
            await using var tx = await c.BeginTransactionAsync(ct);
            await Do(s.Sql, tx); await Do("insert into platform.migration (number, name, hash, minimum_level) values ($1, $2, $3, $4)", tx, s.Number, s.Name, s.Hash, s.MinimumLevel);
            await tx.CommitAsync(ct); done.Add(s.Name);
        }
        // A role statement cannot take parameters, so the server quotes the value for us.
        if (appPassword is not null) { await using var q = new NpgsqlCommand("select format('alter role effortlessmcp_app password %L', $1::text)", c) { Parameters = { new() { Value = appPassword } } }; await Do((string)(await q.ExecuteScalarAsync(ct))!); }
        return done;
    }

    /// <returns>Null when this application can use the database, otherwise the reason.</returns>
    public static async Task<string?> CheckAsync(NpgsqlDataSource db, CancellationToken ct, int level = ApplicationLevel)
    {
        try
        {
            var have = new List<(int Number, int Level)>(); await using (var q = db.CreateCommand("select number, minimum_level from platform.migration")) await using (var r = await q.ExecuteReaderAsync(ct)) while (await r.ReadAsync(ct)) have.Add((r.GetInt32(0), r.GetInt32(1)));
            if (Steps.FirstOrDefault(s => !have.Any(h => h.Number == s.Number)) is { } missing) return $"The database is missing migration {missing.Name}. Run: effortlessmcp migrate";
            return have.Max(h => h.Level) is var need && need > level ? $"The database needs application schema level {need}. This version has level {level}." : null;
        }
        catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InvalidSchemaName or PostgresErrorCodes.InsufficientPrivilege) { return "The database has not been prepared. Run: effortlessmcp migrate"; }
        catch (NpgsqlException) { return "The database cannot be reached."; }
    }

    /// <summary>The serving role must not be able to step around row security or change the schema.</summary>
    public static async Task RefuseUnsafeRoleAsync(NpgsqlDataSource db, CancellationToken ct)
    {
        await using var q = db.CreateCommand("select rolsuper or rolbypassrls, exists(select from pg_class c join pg_namespace n on n.oid = c.relnamespace where c.relowner = r.oid and n.nspname not like 'pg_%'), rolname::text from pg_roles r where rolname = current_user");
        await using var r = await q.ExecuteReaderAsync(ct); await r.ReadAsync(ct);
        if (r.GetBoolean(0) || r.GetBoolean(1)) throw new CodedException("PREFLIGHT_FAILED", $"The database role '{r.GetString(2)}' could step around tenant isolation.", "Connect as effortlessmcp_app.");
    }
    [GeneratedRegex(@"\A-- minimum-application-level: ([0-9]+)")] private static partial Regex Level();
}
