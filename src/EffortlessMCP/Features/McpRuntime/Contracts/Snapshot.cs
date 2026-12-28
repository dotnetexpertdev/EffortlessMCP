using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Text.Json;
using EffortlessMCP.Features.ApiSources.Contracts;
using EffortlessMCP.Features.Security.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Features.McpRuntime.Contracts;

public sealed record CompiledTool(ToolDefinition Definition, SchemaValidator Input, SchemaValidator? Output)
{
    /// <summary>The input schema for clients, without the marks that EffortlessMCP uses for itself.</summary>
    public JsonElement ListedInput { get; } = Listed(Definition.InputSchema);
    private static JsonElement Listed(JsonElement schema)
    {
        if (!schema.GetRawText().Contains(ApiSources.Contracts.SchemaConverter.WireKeyword, StringComparison.Ordinal)) return schema;
        var n = System.Text.Json.Nodes.JsonNode.Parse(schema.GetRawText())!; Clean(n); return JsonSerializer.SerializeToElement(n, JsonText.Web);
        static void Clean(System.Text.Json.Nodes.JsonNode? n)
        {
            if (n is System.Text.Json.Nodes.JsonObject o) { if (o[ApiSources.Contracts.SchemaConverter.WireKeyword] is System.Text.Json.Nodes.JsonValue) o.Remove(ApiSources.Contracts.SchemaConverter.WireKeyword); foreach (var (_, v) in o) Clean(v); }
            else if (n is System.Text.Json.Nodes.JsonArray a) foreach (var v in a) Clean(v);
        }
    }
}

/// <summary>A release made ready for use. Nothing in it changes after it is built.</summary>
public sealed class Snapshot
{
    public CatalogueRelease Release { get; }
    public FrozenDictionary<string, CompiledTool> ByName { get; }
    public IReadOnlyList<CompiledTool> Sorted { get; }
    public FrozenDictionary<string, Destination> Destinations { get; }
    public string Key => KeyOf(Release.Organization, Release.Project, Release.Environment);
    public static string KeyOf(string org, string project, string environment) => $"{org}/{project}/{environment}";

    private Snapshot(CatalogueRelease r, List<CompiledTool> tools)
    {
        Release = r; Sorted = [.. tools.OrderBy(t => t.Definition.Name, StringComparer.Ordinal)];
        ByName = Sorted.ToFrozenDictionary(t => t.Definition.Name, StringComparer.Ordinal); Destinations = r.Destinations.ToFrozenDictionary(d => d.Id, StringComparer.Ordinal);
    }

    public static Snapshot Compile(CatalogueRelease release)
    {
        var problems = new List<string>(); var tools = Check(release, problems);
        return problems.Count == 0 ? new(release, tools) : throw new CodedException("CATALOG_INVALID", string.Join(" ", problems.Take(20)));
    }

    /// <summary>Finds every problem, not only the first. Publication and activation use the same checks.</summary>
    public static IReadOnlyList<string> Problems(CatalogueRelease release) { var p = new List<string>(); Check(release, p); return p; }

    private static List<CompiledTool> Check(CatalogueRelease r, List<string> bad)
    {
        var compiled = new List<CompiledTool>();
        if (r.Schema != CatalogueRelease.CurrentSchema) { bad.Add("The release has a form this version does not understand."); return compiled; }
        if (r.Tools.Count > 2000) bad.Add($"The release has {r.Tools.Count} tools. The limit is 2,000.");
        foreach (var g in r.Tools.GroupBy(t => Naming.Key(t.Name)).Where(g => g.Count() > 1)) bad.Add($"These tools share their first 40 characters: {string.Join(", ", g.Select(t => t.Name).Take(5))}.");
        foreach (var g in r.Tools.GroupBy(t => t.ToolId).Where(g => g.Count() > 1)) bad.Add($"The tool ID {g.Key} is used twice.");
        foreach (var d in r.Destinations)
            if (!Uri.TryCreate(d.Origin, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http") || u.GetLeftPart(UriPartial.Authority) != d.Origin || (d.BasePath.Length > 0 && !d.BasePath.StartsWith('/')) || d.BasePath.Contains("..", StringComparison.Ordinal) || d.BasePath.AsSpan().ContainsAny('?', '#')) bad.Add($"The address of destination '{d.Name}' is not valid.");
        foreach (var i in r.Policy.Issuers)
            if (i.Algorithms.Count == 0 || i.Algorithms.Any(a => a is not ("RS256" or "RS384" or "RS512" or "PS256" or "PS384" or "PS512" or "ES256" or "ES384" or "ES512"))) bad.Add($"The sign-in service {i.Issuer} lists a signature algorithm that is not allowed.");
        if (r.Policy.AllowedOrigins.Any(o => o is "*" or "null" || !Uri.TryCreate(o, UriKind.Absolute, out var u) || u.GetLeftPart(UriPartial.Authority) != o)) bad.Add("An allowed web origin is not an exact scheme, host and port.");
        var destinations = r.Destinations.Select(d => d.Id).ToHashSet(StringComparer.Ordinal); var credentials = r.Credentials.ToDictionary(c => c.Ref, StringComparer.Ordinal);
        foreach (var t in r.Tools)
        {
            void Bad(string why) => bad.Add($"{t.Name}: {why}");
            if (!Naming.IsValid(t.Name)) Bad("the name is not valid.");
            if (!Risk.All.Contains(t.Risk)) Bad("the risk class is not known.");
            if (!destinations.Contains(t.Request.DestinationId)) Bad("its destination does not exist.");
            if (t.TimeoutSeconds is < 1 or > 120) Bad("the time limit must be between 1 and 120 seconds.");
            if (t.Description.Length > 1024) Bad("the description is longer than 1,024 characters.");
            if (t.Public && !PolicyPoint.IsPublic(t)) Bad("a public tool must be a public read without an API credential.");
            var m = t.Request;
            foreach (var h in m.Bindings.Where(b => b.In == "header").Select(b => b.Name).Concat(m.Fixed.Where(f => f.In == "header").Select(f => f.Name)).Where(Importer.IsOwnedHeader)) Bad($"the header '{h}' can be set only by EffortlessMCP.");
            foreach (var b in m.Bindings) if (b.In is not ("path" or "query" or "header" or "cookie") || !b.From.StartsWith('/') || !t.InputSchema.TryGetProperty("properties", out var ps) || !ps.TryGetProperty(b.From[1..].Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal), out _)) Bad($"the mapping for '{b.Name}' does not match its inputs.");
            var left = m.PathTemplate; foreach (var n in m.Bindings.Where(b => b.In == "path").Select(b => b.Name).Concat(m.Fixed.Where(f => f.In == "path").Select(f => f.Name))) left = left.Replace($"{{{n}}}", "x", StringComparison.Ordinal);
            if (!left.StartsWith('/') || left.AsSpan().ContainsAny("{}?#")) Bad("the path has a part without a value.");
            if (t.Auth.Mode == "service")
            {
                if (t.Auth.CredentialRef is not { } cr || !credentials.TryGetValue(cr, out var c)) Bad("its API credential is not defined.");
                else
                {
                    if (c.DestinationId != m.DestinationId) Bad("its API credential belongs to another destination.");
                    if (c.Kind is not ("header" or "query" or "basic" or "bearer") || (c.Kind is "header" or "query" && string.IsNullOrEmpty(c.Name))) Bad("its API credential has no valid place.");
                    var place = c.Kind is "basic" or "bearer" ? ("header", "Authorization") : (c.Kind, c.Name!);
                    if (m.Bindings.Select(b => (b.In, b.Name)).Concat(m.Fixed.Select(f => (f.In, f.Name))).Any(x => x.In == place.Item1 && string.Equals(x.Name, place.Item2, StringComparison.OrdinalIgnoreCase))) Bad("an input uses the same place as the API credential.");
                }
            }
            else if (t.Auth.Mode != "none") Bad("per-user API sign-in is not available in this version.");
            if (t.Idempotency is not (Idempotency.Safe or Idempotency.Idempotent or Idempotency.KeySupported or Idempotency.No) || (t.Idempotency == Idempotency.Safe && !Risk.IsRead(t.Risk))) Bad("only a read can be marked as safe to repeat.");
            if (t.Idempotency == Idempotency.KeySupported)
            {
                if (t.IdempotencyHeader is not { Length: > 0 } key) Bad("the name of the repeat-protection header is missing.");
                else if (!Naming.IsKeyHeader(key)) Bad($"the header '{key}' cannot carry a repeat key.");
                else if (m.Bindings.Where(b => b.In == "header").Select(b => b.Name).Concat(m.Fixed.Where(f => f.In == "header").Select(f => f.Name)).Append(t.Auth.CredentialRef is { } r0 && credentials.TryGetValue(r0, out var c0) && c0.Kind == "header" ? c0.Name! : "").Contains(key, StringComparer.OrdinalIgnoreCase)) Bad($"the header '{key}' is already used for something else, so it cannot carry the repeat key.");
            }
            if (Paging.Problem(t) is { } page) Bad(page);
            foreach (var f in t.Response.ErrorFields.Append(t.Response.PartialErrors).Append(t.Response.PartialSuccesses)) if (f is not null && !JsonText.IsPointer(f)) Bad("a place in its answer is not a JSON Pointer.");
            if (t.Response.NotProcessedStatuses?.Any(s => s is < 400 or > 599) == true) Bad("only a status from 400 to 599 can mean that nothing was processed.");
            try { compiled.Add(new(t, new(t.InputSchema), (t.OutputSchema ?? t.Response.DocumentedSchema) is { } o ? new(o) : null)); }
            catch (Exception) { Bad("its schema cannot be used."); }
        }
        return compiled;
    }
}

/// <summary>The active snapshot and access limits of every environment this process serves. Activation replaces one reference.</summary>
public sealed class CatalogueHost
{
    private sealed class Entry { public volatile Snapshot? Snapshot; public volatile IAccessView? Access; }
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _prepare = new();
    public event Action<string>? Changed;
    /// <summary>When an AI application last came with a valid key, since this process started. Only to show "connected".</summary>
    public ConcurrentDictionary<string, DateTimeOffset> Seen { get; } = new(StringComparer.Ordinal);
    /// <summary>True until every environment was read once. An address that is not known yet may then still exist.</summary>
    public bool Starting { get => _starting; set => _starting = value; }
    private volatile bool _starting;

    /// <summary>One read per call. The caller keeps the pair until it is finished.</summary>
    public (Snapshot Snapshot, IAccessView Access)? Get(string key) => _entries.TryGetValue(key, out var e) && e.Snapshot is { } s && e.Access is { } a ? (s, a) : null;

    /// <summary>Prepares and then switches. If preparation fails, the active release is not touched. Only one is prepared at a time.</summary>
    /// <param name="key">The address to serve it at, when that differs from the release's own name.</param>
    public Snapshot Activate(CatalogueRelease release, IAccessView access, string? key = null)
    {
        lock (_prepare) { var s = Snapshot.Compile(release); key ??= s.Key; var e = _entries.GetOrAdd(key, _ => new()); e.Access = access; e.Snapshot = s; Changed?.Invoke(key); return s; }
    }
    public void SetAccess(string key, IAccessView access) { if (_entries.TryGetValue(key, out var e)) e.Access = access; }
    public void Remove(string key) => _entries.TryRemove(key, out _);
    public IEnumerable<string> Keys => _entries.Keys;
}
