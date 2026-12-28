using System.Globalization;
using System.Text;
using System.Text.Json;
using EffortlessMCP.Features.McpRuntime.Contracts;
using EffortlessMCP.Features.Security.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Features.RuntimeFleet.Contracts;

public sealed record Identity(string Runtime, string? Management, IReadOnlyList<string> Assignments);
/// <summary>What the administrator of this computer has agreed to. A valid signature alone never widens it.</summary>
public sealed record Accepted(IReadOnlyDictionary<string, string> Origins, IReadOnlyList<string> Issuers, int MaxRisk, bool Enforce = true, bool Anonymous = false)
{
    public static readonly Accepted Nothing = new(new Dictionary<string, string>(), [], -1);
}
public sealed record AssignmentSafety(int Highest, int InProgress, string? KeyId, int LowestSafe);
/// <summary>What must survive any damage to other files: how far we got, and every denial.</summary>
public sealed record SafetyRecord(int Schema, int AccessVersion, string? AccessKeyId, int KeySetVersion, IReadOnlyList<EnvironmentAccess> Access, IReadOnlyDictionary<string, AssignmentSafety> Assignments)
{
    public static readonly SafetyRecord Empty = new(1, 0, null, 0, [], new Dictionary<string, AssignmentSafety>());
}
public sealed record Offer(string Result, int Revision, IReadOnlyList<string> Waiting, string? Digest);
public sealed record AssignmentStatus(string Name, int? Revision, int? Release, int Tools, int? PendingRevision, IReadOnlyList<string> Waiting, bool Degraded, string? Problem);

/// <summary>
/// The runtime's memory on disk. It checks and applies signed documents, needs no network and no database, and always holds either the old or the new state.
/// </summary>
public sealed class RuntimeStore
{
    private readonly RuntimePaths _paths; private readonly byte[] _root; private readonly CatalogueHost _host; private readonly EgressGuard _guard; private readonly TimeProvider _time; private readonly Lock _gate = new();
    private readonly IReadOnlyList<string> _localAllowed, _localPlain;
    private KeySet? _keys; private bool _trustworthy = true;
    private readonly Dictionary<string, (Bundle Bundle, string KeyId)> _active = new(StringComparer.Ordinal); private readonly Dictionary<string, string> _problems = new(StringComparer.Ordinal);
    private SafetyRecord _safety = SafetyRecord.Empty;

    public RuntimeStore(RuntimePaths paths, byte[] rootKey, CatalogueHost host, EgressGuard guard, TimeProvider time, IReadOnlyList<string>? localAllowed = null, IReadOnlyList<string>? localPlain = null)
    { _paths = paths; _root = rootKey; _host = host; _guard = guard; _time = time; _localAllowed = localAllowed ?? []; _localPlain = localPlain ?? []; }

    public Identity? Identity { get; private set; }
    public int AccessVersion => _safety.AccessVersion;
    public int KeySetVersion => _keys?.Version ?? 0;
    public bool Trustworthy => _trustworthy;
    public bool Ready { get { lock (_gate) return _trustworthy && _active.Count > 0; } }
    public int RevisionOf(string assignment) { lock (_gate) return _active.TryGetValue(assignment, out var a) ? a.Bundle.Revision : 0; }
    public int PendingRevisionOf(string assignment) { lock (_gate) return ReadPending(assignment)?.Revision ?? 0; }

    // ---- files ----
    private string P(params string[] parts) => Path.Combine([_paths.Config, .. parts]);
    private static string? Read(string p) => File.Exists(p) ? File.ReadAllText(p) : null;
    private string Dir(string a) => P("assignments", a);
    private static CodedException Stale(string what) => new("CONFIG_REVISION_STALE", $"A newer {what} was already applied.");

    private void SaveSafety(SafetyRecord s)
    {
        var json = JsonSerializer.Serialize(s, JsonText.Strict);
        AtomicFile.Write(P("safety.json"), $"{JsonText.Hash(Encoding.UTF8.GetBytes(json))}\n{json}"); _safety = s;
    }
    private static SafetyRecord? ParseSafety(string? text)
    {
        var i = text?.IndexOf('\n', StringComparison.Ordinal) ?? -1; if (i < 0) return null;
        try { return text![..i] == JsonText.Hash(Encoding.UTF8.GetBytes(text[(i + 1)..])) ? JsonSerializer.Deserialize<SafetyRecord>(text[(i + 1)..], JsonText.Strict) : null; } catch (JsonException) { return null; }
    }
    private Accepted AcceptedFor(string a) => Read(Path.Combine(Dir(a), "accepted.json")) is { } t ? JsonSerializer.Deserialize<Accepted>(t, JsonText.Web)! : Accepted.Nothing;

    // ---- keys ----
    private byte[]? RootKey(string id) => id == Jws.KeyId(_root) ? _root : null;
    private byte[]? CurrentKey(string id) => _keys?.Active.TryGetValue(id, out var k) == true ? Convert.FromBase64String(k) : null;
    /// <summary>Also a revoked key: only to read back what was already active when it was revoked.</summary>
    private byte[]? KnownKey(string id) => CurrentKey(id) ?? (_keys?.Revoked.TryGetValue(id, out var r) == true ? Convert.FromBase64String(r.PublicKey) : null);
    private bool IsRevoked(string? id) => id is not null && _keys?.Revoked.ContainsKey(id) == true;
    /// <summary>A lower version is accepted only as the replacement for a document signed by a revoked key, and only when it was made after the replacement began.</summary>
    private bool Replaces(string? oldKey, string newKey, DateTimeOffset issued) => oldKey is not null && oldKey != newKey && _keys!.Revoked.TryGetValue(oldKey, out var r) && issued > r.ReplacementIssuedAfter;

    // ---- start ----
    public void Load()
    {
        lock (_gate)
        {
            if (Read(P("identity.json")) is { } id) Identity = JsonSerializer.Deserialize<Identity>(id, JsonText.Web);
            if (Read(P("keyset.jws")) is { } ks) try { _keys = Jws.Verify<KeySet>(ks, Purpose.KeySet, RootKey).Payload; } catch (CodedException) { _keys = null; }
            var names = Directory.Exists(P("assignments")) ? Directory.GetDirectories(P("assignments")).Select(d => Path.GetFileName(d)!).ToList() : [];
            var safety = ParseSafety(Read(P("safety.json")));
            if (safety is null && (names.Any(n => Files(n).Count > 0) || File.Exists(P("access.jws")))) { _trustworthy = false; foreach (var n in names) _problems[n] = "CONFIG_REVISION_STALE: the safety record is missing or damaged. Reconnect the runtime, or import a new signed package."; }
            _safety = safety ?? SafetyRecord.Empty;
            foreach (var n in names) if (_trustworthy) LoadAssignment(n);
            Publish();
        }
    }

    private List<(int Revision, string File)> Files(string a) => !Directory.Exists(Dir(a)) ? [] : [.. Directory.GetFiles(Dir(a), "bundle.*.jws").Select(f => (int.TryParse(Path.GetFileName(f).Split('.')[1], NumberStyles.None, CultureInfo.InvariantCulture, out var r) ? r : 0, f)).Where(x => x.Item1 > 0).OrderByDescending(x => x.Item1)];

    private void LoadAssignment(string a)
    {
        var s = _safety.Assignments.GetValueOrDefault(a) ?? new(0, 0, null, 0); var pointer = int.TryParse(Read(Path.Combine(Dir(a), "active")), NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : 0; string? problem = null;
        // The in-progress note was written first, so an interrupted activation is recognised and finished here.
        if (s.InProgress > 0) { s = pointer == s.InProgress ? s with { Highest = s.InProgress, InProgress = 0 } : s with { InProgress = 0 }; SaveAssignment(a, s); }
        if (pointer > 0 && pointer < s.Highest) { _problems[a] = "CONFIG_REVISION_STALE: the stored configuration is older than one that was already active."; return; }
        foreach (var (rev, file) in Files(a).OrderBy(f => f.Revision == pointer ? 0 : 1).ThenByDescending(f => f.Revision))
        {
            if (rev != pointer && (rev > s.Highest || rev < s.LowestSafe)) continue;
            try
            {
                var (b, kid) = Jws.Verify<Bundle>(File.ReadAllText(file), Purpose.Bundle, rev == pointer ? KnownKey : CurrentKey);
                CheckAudience(b); if (b.Revision != rev || Name(b) != a) throw new CodedException("CONFIG_SIGNATURE_INVALID", "The file holds another revision.");
                if (b.Expires < _time.GetUtcNow()) throw new CodedException("CONFIG_INCOMPATIBLE", "The configuration has expired.", "Connect the runtime to its management service, or publish again.");
                Snapshot.Compile(b.Release); _active[a] = (b, kid);
                if (problem is not null) _problems[a] = $"{problem} Revision {rev} is used instead."; else _problems.Remove(a);
                return;
            }
            catch (CodedException e) { problem ??= $"{e.Code}: revision {rev} cannot be used."; }
        }
        _problems[a] = (problem ?? "No configuration is stored.") + " No older revision may be used.";
    }

    // ---- documents ----
    public static string Name(Bundle b) => $"{b.Release.Project}.{b.Release.Environment}";
    private void CheckAudience(Bundle b)
    {
        if (Identity is null || b.Runtime != Identity.Runtime || !Identity.Assignments.Contains($"{b.Release.Organization}/{b.Release.Project}/{b.Release.Environment}")) throw new CodedException("CONFIG_SIGNATURE_INVALID", "The configuration is meant for another runtime.");
        if (b.Schema != Bundle.CurrentSchema || b.Release.Schema != CatalogueRelease.CurrentSchema) throw new CodedException("CONFIG_INCOMPATIBLE", "The configuration needs a newer version of this runtime.", "Update the runtime.");
    }

    public void Enrolled(Identity identity, string keySet)
    {
        lock (_gate)
        {
            ApplyKeySet(keySet); Identity = identity; AtomicFile.Write(P("identity.json"), JsonSerializer.Serialize(identity, JsonText.Web));
            if (!File.Exists(P("safety.json"))) SaveSafety(_safety);
        }
    }

    public bool ApplyKeySet(string jws)
    {
        lock (_gate)
        {
            var (k, _) = Jws.Verify<KeySet>(jws, Purpose.KeySet, RootKey);
            if (k.Version == _keys?.Version) return false;
            if (k.Version < Math.Max(_keys?.Version ?? 0, _safety.KeySetVersion)) throw Stale("key set");
            AtomicFile.Write(P("keyset.jws"), jws); _keys = k; SaveSafety(_safety with { KeySetVersion = k.Version });
            // Nothing signed by a key that is now revoked may be used later, except what is active at this moment.
            foreach (var a in _safety.Assignments.Keys)
            {
                var active = _active.TryGetValue(a, out var x) ? x.Bundle.Revision : 0;
                foreach (var f in Files(a).Where(f => f.Revision != active).Select(f => f.File).Append(Path.Combine(Dir(a), "pending.jws")).Where(File.Exists))
                    try { Jws.Verify<Bundle>(File.ReadAllText(f), Purpose.Bundle, CurrentKey); } catch (CodedException) { File.Delete(f); }
            }
            return true;
        }
    }

    public bool ApplyAccess(string jws)
    {
        lock (_gate)
        {
            var (a, kid) = Jws.Verify<AccessState>(jws, Purpose.Access, CurrentKey);
            if (Identity is null || a.Runtime != Identity.Runtime) throw new CodedException("CONFIG_SIGNATURE_INVALID", "The access state is meant for another runtime.");
            if (a.Schema != 1) throw new CodedException("CONFIG_INCOMPATIBLE", "The access state needs a newer version of this runtime.", "Update the runtime.");
            if (_trustworthy && a.Version <= _safety.AccessVersion && !Replaces(_safety.AccessKeyId, kid, a.Issued)) return a.Version == _safety.AccessVersion ? false : throw Stale("access state");
            AtomicFile.Write(P("access.jws"), jws);
            var assignments = _safety.Assignments.ToDictionary(x => x.Key, x => x.Value with { LowestSafe = Math.Max(x.Value.LowestSafe, a.Environments.FirstOrDefault(e => $"{e.Project}.{e.Environment}" == x.Key)?.LowestSafeRevision ?? 0) });
            SaveSafety(_safety with { AccessVersion = a.Version, AccessKeyId = kid, Access = a.Environments, Assignments = assignments });
            if (!_trustworthy) { _trustworthy = true; _problems.Clear(); foreach (var n in assignments.Keys) LoadAssignment(n); }
            Publish(); return true;
        }
    }

    /// <summary>
    /// Takes the documents from a file instead of the network. Every signature and the audience are checked before the first change.
    /// Keys and access limits come first, so a limit already counts while a configuration waits for acceptance.
    /// </summary>
    public Offer Import(ConfigPackage p)
    {
        lock (_gate)
        {
            if (p.Format != ConfigPackage.Current) throw new CodedException("CONFIG_INCOMPATIBLE", "The file has a form that this version does not understand.", "Update the runtime.");
            if (Identity is null) throw new CodedException("CONFLICT", "This runtime is not enrolled.", "Enrol it once while it is connected.");
            var (keys, _) = Jws.Verify<KeySet>(p.KeySet, Purpose.KeySet, RootKey); var newest = _keys is null || keys.Version >= _keys.Version ? keys : _keys;
            byte[]? Key(string id) => newest.Active.TryGetValue(id, out var k) ? Convert.FromBase64String(k) : null;
            var (access, accessKey) = Jws.Verify<AccessState>(p.Access, Purpose.Access, Key); var (bundle, bundleKey) = Jws.Verify<Bundle>(p.Bundle, Purpose.Bundle, Key);
            if (access.Runtime != Identity.Runtime) throw new CodedException("CONFIG_SIGNATURE_INVALID", "The file is meant for another runtime."); CheckAudience(bundle); Snapshot.Compile(bundle.Release);
            bool Follows(string? old, string now, DateTimeOffset issued) => old is not null && old != now && newest.Revoked.TryGetValue(old, out var r) && issued > r.ReplacementIssuedAfter;
            if (_trustworthy && access.Version < _safety.AccessVersion && !Follows(_safety.AccessKeyId, accessKey, access.Issued)) throw Stale("access state");
            var have = _safety.Assignments.GetValueOrDefault(Name(bundle)); if (have is not null && bundle.Revision < have.Highest && !Follows(have.KeyId, bundleKey, bundle.Issued)) throw Stale("configuration");
            if (keys.Version > (_keys?.Version ?? 0)) ApplyKeySet(p.KeySet);
            ApplyAccess(p.Access); return Apply(p.Bundle, accept: false);
        }
    }

    /// <summary>Applies a configuration, or keeps it waiting when it asks for more than the local administrator has accepted.</summary>
    public Offer ApplyBundle(string jws) { lock (_gate) return Apply(jws, accept: false); }

    private Offer Apply(string jws, bool accept)
    {
        var (b, kid) = Jws.Verify<Bundle>(jws, Purpose.Bundle, CurrentKey); CheckAudience(b);
        var a = Name(b); var digest = JsonText.Hash(Encoding.UTF8.GetBytes(jws)); var s = _safety.Assignments.GetValueOrDefault(a) ?? new(0, 0, null, 0);
        if (_active.TryGetValue(a, out var now) && now.Bundle.Revision == b.Revision && now.KeyId == kid)
            return JsonText.CanonicalHash(now.Bundle) == JsonText.CanonicalHash(b) ? new("unchanged", b.Revision, [], digest) : throw new CodedException("CONFIG_REVISION_STALE", "Another configuration with the same revision is active.");
        var stored = Files(a).FirstOrDefault().Revision;
        if (b.Revision <= Math.Max(s.Highest, _trustworthy ? 0 : stored - 1) && !Replaces(s.KeyId, kid, b.Issued)) throw Stale("configuration");
        if (b.Expires < _time.GetUtcNow()) throw new CodedException("CONFIG_INCOMPATIBLE", "The configuration has expired.", "Publish again.");
        // Asked here as well as at the start: a configuration that the next start refuses could not be replaced any more.
        if (OnNetwork && NeedsSignIn(b.Release)) throw new CodedException("CONFIG_INCOMPATIBLE", "This runtime can be reached from the network. The release allows access without sign-in, has tools that are not public, and names no sign-in service.", "Add a sign-in service or switch off access without sign-in, then publish again.");
        Snapshot.Compile(b.Release); // every problem is found before anything changes
        RuntimePaths.Own(P("assignments")); RuntimePaths.Own(Dir(a));
        var ok = AcceptedFor(a); var waiting = Wants(b.Release, ok);
        if (waiting.Count > 0 && ok.Enforce)
        {
            if (!accept) { AtomicFile.Write(Path.Combine(Dir(a), "pending.jws"), jws); return new("pending", b.Revision, waiting, digest); }
            ok = Merge(b.Release, ok); AtomicFile.Write(Path.Combine(Dir(a), "accepted.json"), JsonSerializer.Serialize(ok, JsonText.Web));
        }
        // Consent to access without sign-in ends when that access ends. Opening it again is a new question.
        if (ok.Anonymous && !b.Release.Policy.AnonymousAccess) AtomicFile.Write(Path.Combine(Dir(a), "accepted.json"), JsonSerializer.Serialize(ok with { Anonymous = false }, JsonText.Web));
        SaveAssignment(a, s with { InProgress = b.Revision });
        AtomicFile.Write(Path.Combine(Dir(a), $"bundle.{b.Revision}.jws"), jws);
        AtomicFile.Write(Path.Combine(Dir(a), "active"), b.Revision.ToString(CultureInfo.InvariantCulture));
        SaveAssignment(a, s with { Highest = b.Revision, InProgress = 0, KeyId = kid });
        _active[a] = (b, kid); _problems.Remove(a); File.Delete(Path.Combine(Dir(a), "pending.jws"));
        foreach (var f in Files(a).Where(f => f.Revision != b.Revision).Skip(2).Concat(Files(a).Where(f => f.Revision > b.Revision)).Distinct()) File.Delete(f.File);
        Publish(); return new("active", b.Revision, [], digest);
    }

    private void SaveAssignment(string a, AssignmentSafety s) => SaveSafety(_safety with { Assignments = new Dictionary<string, AssignmentSafety>(_safety.Assignments) { [a] = s } });

    // ---- local acceptance ----
    /// <summary>In plain words, what a release needs that nobody on this computer has accepted.</summary>
    public static IReadOnlyList<string> Wants(CatalogueRelease r, Accepted ok)
    {
        List<string> w = [];
        foreach (var d in r.Destinations) if (ok.Origins.GetValueOrDefault(d.Id) != d.Origin) w.Add($"origin {Plain(d.Origin)}{(d.Origin.StartsWith("http:", StringComparison.Ordinal) ? " (not encrypted)" : "")}");
        foreach (var i in r.Policy.Issuers) if (!ok.Issuers.Contains(i.Term)) w.Add($"issuer {Plain(i.Term)}");
        var top = r.Tools.Count == 0 ? -1 : r.Tools.Max(t => Risk.Rank(t.Risk)); if (top > ok.MaxRisk) w.Add($"risk {(top switch { 0 => Risk.ReadPublic, 1 => Risk.ReadSensitive, 2 => Risk.Write, _ => Risk.HighImpact })}");
        if (r.Policy.AnonymousAccess && !ok.Anonymous) w.Add("access without sign-in");
        return w;
    }
    /// <summary>One line without control characters, because an administrator reads it in a terminal.</summary>
    private static string Plain(string s) => string.Concat(s.Select(c => c is > ' ' and < (char)127 or ' ' ? c.ToString() : $"\\u{(int)c:x4}"));
    private static Accepted Merge(CatalogueRelease r, Accepted ok) => ok with { Anonymous = r.Policy.AnonymousAccess, Origins = r.Destinations.ToDictionary(d => d.Id, d => d.Origin), Issuers = [.. r.Policy.Issuers.Select(i => i.Term)], MaxRisk = Math.Max(ok.MaxRisk, r.Tools.Count == 0 ? -1 : r.Tools.Max(t => Risk.Rank(t.Risk))) };

    private Bundle? ReadPending(string a) { try { return Read(Path.Combine(Dir(a), "pending.jws")) is { } j ? Jws.Verify<Bundle>(j, Purpose.Bundle, CurrentKey).Payload : null; } catch (CodedException) { return null; } }

    /// <param name="expected">What the administrator saw. If the waiting configuration has changed since, nothing is accepted.</param>
    public Offer Accept(string a, int revision, IReadOnlyList<string> expected)
    {
        lock (_gate)
        {
            if (Read(Path.Combine(Dir(a), "pending.jws")) is not { } j || ReadPending(a) is not { } b) throw new CodedException("NOT_FOUND", $"Nothing is waiting for '{a}'.");
            if (b.Revision != revision || !Wants(b.Release, AcceptedFor(a)).SequenceEqual(expected)) throw new CodedException("CONFLICT", "The waiting configuration has changed.", "List it again and check it.");
            foreach (var d in b.Release.Destinations) if (Uri.TryCreate(d.Origin, UriKind.Absolute, out var u)) _ = new EgressGuard(new(false, [$"{u.Host}:{u.Port}"], [])); // refuses addresses that can never be permitted
            return Apply(j, accept: true);
        }
    }

    /// <summary>True when the runtime listens on more than this computer.</summary>
    public bool OnNetwork { get; init; }
    public static bool NeedsSignIn(CatalogueRelease r) => r.Policy.AnonymousAccess && r.Policy.Issuers.Count == 0 && r.Tools.Any(t => !PolicyPoint.IsPublic(t));

    // ---- result ----
    private void Publish()
    {
        List<string> hosts = [.. _localAllowed], plain = [.. _localPlain];
        foreach (var (a, y) in _active)
            foreach (var o in AcceptedFor(a) is var ok ? ok.Origins.Values.Concat(y.Bundle.Release.Policy.Issuers.Where(i => ok.Issuers.Contains(i.Term)).SelectMany(i => new[] { i.Issuer, i.MetadataUrl ?? i.Issuer })) : [])
                if (Uri.TryCreate(o, UriKind.Absolute, out var u)) { hosts.Add($"{(u.HostNameType == UriHostNameType.IPv6 ? $"[{u.Host.Trim('[', ']')}]" : u.Host)}:{u.Port}"); if (u.Scheme == "http") plain.Add(u.GetLeftPart(UriPartial.Authority)); }
        _guard.Update(hosts, plain);
        foreach (var (a, x) in _active)
        {
            var r = x.Bundle.Release; var e = _safety.Access.FirstOrDefault(v => v.Organization == r.Organization && v.Project == r.Project && v.Environment == r.Environment);
            var view = !_trustworthy || e is null ? AccessView.Unverified : new AccessView(e with { NarrowedTools = e.NarrowedTools.Where(n => r.Number < n.Value).ToDictionary(n => n.Key, _ => int.MaxValue) });
            var key = Snapshot.KeyOf(McpGate.LocalOrganization, r.Project, r.Environment);
            if (_host.Get(key) is { } current && current.Snapshot.Release == r) _host.SetAccess(key, view); else _host.Activate(r, view, key);
        }
    }

    public IReadOnlyList<AssignmentStatus> Status()
    {
        lock (_gate)
            return [.. _safety.Assignments.Keys.Concat(_active.Keys).Concat(_problems.Keys).Concat(Directory.Exists(P("assignments")) ? Directory.GetDirectories(P("assignments")).Select(d => Path.GetFileName(d)!) : []).Distinct().Order(StringComparer.Ordinal).Select(a =>
            {
                var has = _active.TryGetValue(a, out var x); var p = ReadPending(a); var problem = _problems.GetValueOrDefault(a) ?? (has && IsRevoked(x.KeyId) ? "CONFIG_SIGNATURE_INVALID: the key that signed the active configuration was revoked. A replacement is needed." : null);
                return new AssignmentStatus(a, has ? x.Bundle.Revision : null, has ? x.Bundle.Release.Number : null, has ? x.Bundle.Release.Tools.Count : 0, p?.Revision, p is null ? [] : Wants(p.Release, AcceptedFor(a)), problem is not null, problem);
            })];
    }
    /// <summary>Credential names each assignment needs, with the origin they belong to.</summary>
    public IReadOnlyList<(string Project, string Environment, string Reference, string Kind, string Origin)> CredentialNeeds() { lock (_gate) return [.. _active.Values.SelectMany(x => x.Bundle.Release.Credentials.Select(c => (x.Bundle.Release.Project, x.Bundle.Release.Environment, c.Ref, c.Kind, x.Bundle.Release.Destinations.First(d => d.Id == c.DestinationId).Origin)))]; }
}
