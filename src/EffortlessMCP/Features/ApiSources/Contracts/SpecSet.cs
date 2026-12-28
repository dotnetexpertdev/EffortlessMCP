using System.Text.Json;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Features.ApiSources.Contracts;

public sealed record SpecFile(string Uri, byte[] Bytes, string Hash);
/// <summary>A position in one of the loaded documents.</summary>
public readonly record struct SpecNode(string Document, string Pointer, JsonElement Value)
{
    public SpecNode? Get(string key) => Value.ValueKind == JsonValueKind.Object && Value.TryGetProperty(key, out var v) ? new(Document, $"{Pointer}/{SpecSet.Escape(key)}", v) : null;
    public IEnumerable<(string Key, SpecNode Node)> Members()
    {
        if (Value.ValueKind != JsonValueKind.Object) yield break;
        foreach (var p in Value.EnumerateObject()) yield return (p.Name, new(Document, $"{Pointer}/{SpecSet.Escape(p.Name)}", p.Value));
    }
    public IEnumerable<SpecNode> Items()
    {
        if (Value.ValueKind != JsonValueKind.Array) yield break;
        var i = 0; foreach (var x in Value.EnumerateArray()) yield return new(Document, $"{Pointer}/{i++}", x);
    }
    public string? Text(string key) => Get(key) is { Value.ValueKind: JsonValueKind.String } v ? v.Value.GetString() : null;
    public bool Flag(string key) => Get(key) is { Value.ValueKind: JsonValueKind.True };
    /// <summary>Human location: the pointer, with the file name in front for a referenced document.</summary>
    public string Where => Document.Length == 0 ? Pointer.Length == 0 ? "/" : Pointer : $"{Document}#{Pointer}";
}

public delegate Task<byte[]> ReferenceFetcher(Uri uri, CancellationToken ct);

/// <summary>The main document and every referenced document that was allowed, all in memory. After loading, nothing is fetched again.</summary>
public sealed class SpecSet : IDisposable
{
    private readonly Dictionary<string, JsonDocument> _docs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CodedException> _blocked = new(StringComparer.Ordinal);
    private readonly Uri? _base;
    public List<SpecFile> Files { get; } = [];
    public SpecNode Root => new("", "", _docs[""].RootElement);

    private SpecSet(Uri? baseUri) => _base = baseUri;

    public static async Task<SpecSet> LoadAsync(byte[] main, Uri? baseUri, IReadOnlySet<string> approvedOrigins, ReferenceFetcher? fetch, CancellationToken ct, SemaphoreSlim? heavy = null)
    {
        var set = new SpecSet(baseUri);
        // Reading takes much memory, so it waits for its turn. Fetching never holds that turn: a slow host delays only its own import.
        async Task<JsonDocument> ParseAsync(byte[] b) { if (heavy is null) return SpecReader.Parse(b); await heavy.WaitAsync(ct); try { return SpecReader.Parse(b); } finally { heavy.Release(); } }
        set._docs[""] = await ParseAsync(main);
        set.Files.Add(new(baseUri?.GetLeftPart(UriPartial.Path) ?? "upload", main, JsonText.Hash(main)));
        var queue = new Queue<(string Doc, Uri? Base)>([("", baseUri)]); long total = 0; var loaded = 0;
        while (queue.TryDequeue(out var at))
            foreach (var r in References(set._docs[at.Doc].RootElement))
            {
                var hash = r.IndexOf('#', StringComparison.Ordinal); var target = hash < 0 ? r : r[..hash];
                if (target.Length == 0) continue;
                var key = Key(at.Base, target);
                if (set._docs.ContainsKey(key) || set._blocked.ContainsKey(key)) continue;
                try
                {
                    var uri = Allowed(at.Base, target, baseUri, approvedOrigins);
                    if (fetch is null) throw Blocked("References to other files are not available for an uploaded document.", "Upload one bundled document.");
                    if (loaded >= SpecLimits.MaxExternalDocuments) throw new CodedException("SPEC_REF_LIMIT", $"The document refers to more than {SpecLimits.MaxExternalDocuments} other files. Loading stopped at '{Mask(uri)}'.");
                    loaded++; var bytes = await fetch(uri, ct); total += bytes.Length;
                    if (total > SpecLimits.MaxExpanded) throw new CodedException("SPEC_REF_LIMIT", "The referenced files are larger than 20 MiB together.");
                    set._docs[key] = await ParseAsync(bytes);
                    set.Files.Add(new(Mask(uri), bytes, JsonText.Hash(bytes)));
                    queue.Enqueue((key, uri));
                }
                catch (CodedException e) { set._blocked[key] = e; }
            }
        return set;
    }

    private static CodedException Blocked(string why, string? next = null) => new("SPEC_REF_BLOCKED", why, next);

    private static Uri Allowed(Uri? from, string target, Uri? main, IReadOnlySet<string> approved)
    {
        if (target.StartsWith("\\\\", StringComparison.Ordinal) || target.StartsWith("//", StringComparison.Ordinal) || (target.Length > 1 && target[1] == ':' && char.IsAsciiLetter(target[0]))) throw Blocked("A reference points to a file path or network share.");
        Uri? uri;
        if (Uri.TryCreate(target, UriKind.Absolute, out uri) && (target.Contains(':', StringComparison.Ordinal))) { if (uri.Scheme != Uri.UriSchemeHttps) throw Blocked($"A reference uses '{uri.Scheme}'. Only https is allowed."); }
        else if (from is null) throw Blocked("The document refers to another file by relative name.", "Upload one bundled document.");
        else if (!Uri.TryCreate(from, target, out uri)) throw Blocked("A reference is not a valid address.");
        // A loopback fixture may be served over http, but only from the main document's own origin.
        var origin = uri.GetLeftPart(UriPartial.Authority);
        if (origin == main?.GetLeftPart(UriPartial.Authority)) return uri;
        if (uri.Scheme != Uri.UriSchemeHttps) throw Blocked($"A reference uses '{uri.Scheme}'. Only https is allowed.");
        if (!approved.Contains(origin)) throw Blocked($"A reference points to another site ({origin}).", "Approve that site for this source, or bundle the document.");
        return uri;
    }

    private static string Mask(Uri u) => u.GetLeftPart(UriPartial.Path) + (u.Query.Length > 0 ? "?…" : "");
    private static string Key(Uri? from, string target) => from is not null && Uri.TryCreate(from, target, out var u) ? u.AbsoluteUri : target;
    private Uri? BaseOf(string doc) => doc.Length == 0 ? _base : Uri.TryCreate(doc, UriKind.Absolute, out var u) ? u : null;

    private static IEnumerable<string> References(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in e.EnumerateObject())
                if (p.Name == "$ref" && p.Value.ValueKind == JsonValueKind.String) yield return p.Value.GetString()!;
                else foreach (var r in References(p.Value)) yield return r;
        }
        else if (e.ValueKind == JsonValueKind.Array) foreach (var x in e.EnumerateArray()) foreach (var r in References(x)) yield return r;
    }

    /// <summary>One step: where a reference points. The target may itself be a reference.</summary>
    public SpecNode Target(SpecNode from, string reference)
    {
        var hash = reference.IndexOf('#', StringComparison.Ordinal);
        var file = hash < 0 ? reference : reference[..hash]; var pointer = hash < 0 ? "" : Uri.UnescapeDataString(reference[(hash + 1)..]);
        var doc = file.Length == 0 ? from.Document : Key(BaseOf(from.Document), file);
        if (_blocked.TryGetValue(doc, out var why)) throw why;
        if (doc == _base?.AbsoluteUri) doc = "";
        if (!_docs.TryGetValue(doc, out var d)) throw Blocked("A reference points to a document that was not loaded.");
        if (pointer.Length > 0 && pointer[0] != '/') throw new CodedException("CONTRACT_UNSUPPORTED", $"The reference '{reference}' uses a named anchor, which is not supported.");
        var cur = d.RootElement;
        foreach (var raw in pointer.Split('/').Skip(1))
        {
            var part = raw.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (cur.ValueKind == JsonValueKind.Object && cur.TryGetProperty(part, out var next)) cur = next;
            else if (cur.ValueKind == JsonValueKind.Array && int.TryParse(part, out var i) && i >= 0 && i < cur.GetArrayLength()) cur = cur[i];
            else throw new CodedException("SPEC_PARSE_FAILED", $"The reference '{reference}' does not point to anything.");
        }
        return new(doc, pointer, cur);
    }

    /// <summary>Follows references until something else is found. A cycle made only of references is an error.</summary>
    public SpecNode Follow(SpecNode n)
    {
        for (var i = 0; i < SpecLimits.MaxDepth; i++)
        {
            if (n.Text("$ref") is not { } r) return n;
            n = Target(n, r);
        }
        throw new CodedException("SPEC_REF_LIMIT", $"References at '{n.Where}' form a loop or a chain longer than {SpecLimits.MaxDepth}.");
    }

    public static string Escape(string s) => s.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    /// <summary>Hash of the content, not the text: key order, spacing and JSON or YAML make no difference.</summary>
    public string CanonicalHash() => JsonText.Hash(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', _docs.OrderBy(d => d.Key, StringComparer.Ordinal).Select(d => JsonText.Hash(JsonText.Canonical(d.Value.RootElement))))));
    public void Dispose() { foreach (var d in _docs.Values) d.Dispose(); }
}
