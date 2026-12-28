using Microsoft.EntityFrameworkCore;

namespace EffortlessMCP.Shared.Data;

/// <summary>Remembers the result of a create request for 24 hours, so that a repeated request does nothing twice.</summary>
public static class Idempotent
{
    private sealed record Row(string ContentHash, string Result);
    public static async Task<string?> FindAsync(PlatformDb db, string org, string key, string hash, CancellationToken ct)
    {
        if (key.Length > 200) throw new CodedException("INPUT_INVALID", "The Idempotency-Key is too long.");
        await db.Database.ExecuteSqlAsync($"select pg_advisory_xact_lock(hashtextextended({org + key}, 11))", ct);
        await db.Database.ExecuteSqlAsync($"delete from platform.idempotency where organization_id = {org} and key = {key} and at < now() - interval '24 hours'", ct);
        var r = (await db.Database.SqlQuery<Row>($"select content_hash as \"ContentHash\", result as \"Result\" from platform.idempotency where organization_id = {org} and key = {key}").ToListAsync(ct)).FirstOrDefault();
        return r is null ? null : r.ContentHash == hash ? r.Result : throw new CodedException("CONFLICT", "This Idempotency-Key was used for a different request.");
    }
    public static Task SaveAsync(PlatformDb db, string org, string key, string hash, string result, CancellationToken ct) => db.Database.ExecuteSqlAsync($"insert into platform.idempotency (organization_id, key, content_hash, result) values ({org}, {key}, {hash}, {result})", ct);
}
