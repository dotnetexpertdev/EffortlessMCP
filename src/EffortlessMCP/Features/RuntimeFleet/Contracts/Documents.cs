using EffortlessMCP.Features.ToolRegistry.Contracts;

namespace EffortlessMCP.Features.RuntimeFleet.Contracts;

/// <summary>Everything one runtime needs to serve one environment. It has no field for a secret, a command, a script or a file path.</summary>
public sealed record Bundle(int Schema, string Runtime, int Revision, DateTimeOffset Issued, DateTimeOffset? Expires, CatalogueRelease Release)
{
    public const int CurrentSchema = 1;
}

/// <param name="ReplacementIssuedAfter">A document that replaces one signed by this key must have been issued after this time.</param>
public sealed record RevokedKey(string PublicKey, DateTimeOffset ReplacementIssuedAfter);
/// <summary>Signed by the offline root. Lists the keys that may sign configuration.</summary>
public sealed record KeySet(int Schema, int Version, DateTimeOffset Issued, IReadOnlyDictionary<string, string> Active, IReadOnlyDictionary<string, RevokedKey> Revoked);

/// <param name="Hash">Keyed hash of the whole access key. The key itself is never stored.</param>
public sealed record KeyVerifier(string Id, string Name, string Hash, IReadOnlyList<string> Scopes, DateTimeOffset Expires);

/// <param name="NarrowedTools">Tool ID to the number of the release that narrows it. The tool is refused while an older release is active. It is not a revision: restoring an old release gives a new revision.</param>
/// <param name="RefusedIssuers">Sign-in services that were removed, as <see cref="TrustedIssuer.Term"/>. An older release that still names one does not bring it back.</param>
public sealed record EnvironmentAccess(
    string Organization, string Project, string Environment, bool Disabled, IReadOnlyList<string> DisabledTools, IReadOnlyDictionary<string, int> NarrowedTools,
    IReadOnlyList<string> RefusedIssuers, IReadOnlyList<string> RevokedSubjects, int LowestSafeRevision, string VerifierKey, IReadOnlyList<KeyVerifier> Keys, bool AnonymousRefused = false);

/// <summary>Changes that take access away. It has its own version and applies at once.</summary>
public sealed record AccessState(int Schema, string Runtime, int Version, DateTimeOffset Issued, IReadOnlyList<EnvironmentAccess> Environments);

public sealed record EnrolRequest(string Code, string PublicKey, string RequestId, string Challenge, string Proof, string Version, string Platform, string? Label);
public sealed record EnrolResponse(string Runtime, string Organization, string Project, string Environment, IReadOnlyList<int> Schemas, string KeySet);
public sealed record ControlResponse(int Revision, int AccessVersion, int KeySetVersion);
public sealed record AckRequest(int Revision, string? Digest, string Result, IReadOnlyList<string>? Waiting);
public sealed record HeartbeatRequest(string Version, string Platform, int Revision, int AccessVersion, bool Degraded, string? Problem, IReadOnlyDictionary<string, bool> Credentials, string? Endpoint, IReadOnlyList<string>? Rejected = null);
/// <summary>Everything a runtime without a connection needs, in one file. Every part is signed; none holds a secret.</summary>
public sealed record ConfigPackage(string Format, string KeySet, string Access, string Bundle) { public const string Current = "effortlessmcp-config/1"; }
