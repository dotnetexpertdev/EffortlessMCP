using EffortlessMCP.Features.ToolRegistry.Contracts;

namespace EffortlessMCP.Features.Security.Contracts;

/// <summary>Who is calling. The token or key that proved it is not kept.</summary>
public sealed record Principal(string Id, string Kind, IReadOnlySet<string> Scopes, IReadOnlySet<string> Groups)
{
    public static readonly Principal Anonymous = new("anonymous", "anonymous", new HashSet<string>(), new HashSet<string>());
    public bool IsAnonymous => Kind == "anonymous";
}

/// <summary>Fast-changing limits on access: they apply at once, whatever the active release says.</summary>
public interface IAccessView
{
    bool EnvironmentDisabled { get; }
    /// <summary>False when the record that holds denials is missing or damaged. Then nothing may run.</summary>
    bool Trustworthy { get; }
    bool IsToolDenied(string toolId, int activeRelease);
    bool IsSubjectRevoked(string principalId);
    /// <summary>Access without sign-in was switched off, whatever an older release says.</summary>
    bool AnonymousRefused { get; }
}

/// <param name="Now">The limits in force at the moment of asking. <paramref name="Access"/> is what the call started with.</param>
/// <param name="Origin"><c>mcp</c>, <c>stdio</c> or <c>ui-test</c>.</param>
public sealed record PolicyInput(Principal? Principal, CatalogueRelease? Release, ToolDefinition? Tool, IAccessView? Access, string CorrelationId, string Origin, bool PublicView, Func<IAccessView?>? Now = null);

/// <summary>Permission for one call. Only the policy point can create it, and it works once.</summary>
public sealed class Decision
{
    private readonly string _tool, _principal, _correlation; private readonly int _release; private readonly Func<IAccessView?> _now; private int _used;
    internal Decision(PolicyInput i) { _tool = i.Tool!.ToolId; _principal = i.Principal!.Id; _release = i.Release!.Number; _correlation = i.CorrelationId; var first = i.Access; _now = i.Now ?? (() => first); }
    /// <summary>Checked by the executor. A second use, or use for anything else, is refused.</summary>
    public bool TryUse(ToolDefinition tool, int release, string correlationId) => tool.ToolId == _tool && release == _release && correlationId == _correlation && Interlocked.Exchange(ref _used, 1) == 0;
    /// <summary>Asked again before each request leaves, so that an emergency disable also stops calls that already started.</summary>
    public bool StillAllowed => _now() is { Trustworthy: true, EnvironmentDisabled: false } a && !a.IsToolDenied(_tool, _release) && !a.IsSubjectRevoked(_principal);
}

public enum Verdict { Allow, Hidden, Unavailable, ScopeMissing, Denied }
public sealed record PolicyResult(Verdict Verdict, string Reason, Decision? Decision = null, IReadOnlyList<string>? MissingScopes = null);

public interface IPolicyPoint { ValueTask<PolicyResult> DecideAsync(PolicyInput input, CancellationToken ct); }

/// <summary>The one place where a call is allowed. Anything unexpected is a denial.</summary>
public sealed class PolicyPoint : IPolicyPoint
{
    /// <summary>What a caller may see. Listing and calling use the same rule.</summary>
    public static bool CanSee(Principal p, ToolDefinition t, bool publicView) =>
        publicView ? IsPublic(t) : !p.IsAnonymous && (t.Groups is not { Count: > 0 } || t.Groups.Any(p.Groups.Contains))
            // A key cannot ask its user for more rights, so it sees only what it may call, and never the most dangerous tools.
            && (p.Kind != "key" || (Risk.Rank(t.Risk) < 3 && t.Auth.Mode != "per-user" && t.Scopes.All(p.Scopes.Contains)));
    public static bool IsPublic(ToolDefinition t) => t.Public && t.Risk == Risk.ReadPublic && t.Auth.Mode == "none";

    public ValueTask<PolicyResult> DecideAsync(PolicyInput input, CancellationToken ct)
    {
        try { return ValueTask.FromResult(Decide(input)); }
        catch (Exception) { return ValueTask.FromResult(new PolicyResult(Verdict.Denied, "policy-error")); }
    }

    private static PolicyResult Decide(PolicyInput i)
    {
        if (i.Principal is not { } p || i.Release is not { } r || i.Access is not { } a || string.IsNullOrEmpty(i.CorrelationId)) return new(Verdict.Denied, "input-missing");
        if (!a.Trustworthy) return new(Verdict.Denied, "state-unverified");
        if (a.IsSubjectRevoked(p.Id)) return new(Verdict.Denied, "subject-revoked");
        if (i.Tool is not { } t || !CanSee(p, t, i.PublicView)) return new(Verdict.Hidden, "tool-unknown");
        if (a.EnvironmentDisabled) return new(Verdict.Unavailable, "environment-disabled");
        if (a.IsToolDenied(t.ToolId, r.Number)) return new(Verdict.Unavailable, "tool-disabled");
        if (!Risk.All.Contains(t.Risk)) return new(Verdict.Denied, "risk-unknown");
        if (p.IsAnonymous && (a.AnonymousRefused || !(r.Policy.AnonymousAccess && i.PublicView && IsPublic(t)))) return new(Verdict.Denied, "anonymous-not-allowed");
        var missing = t.Scopes.Where(s => !p.Scopes.Contains(s)).ToList();
        if (missing.Count > 0) return new(Verdict.ScopeMissing, "scope-missing", null, t.Scopes);
        if (t.Auth.Mode is not ("none" or "service") || (t.Auth.Mode == "service") == string.IsNullOrEmpty(t.Auth.CredentialRef)) return new(Verdict.Denied, "credential-mode");
        return new(Verdict.Allow, "allowed", new Decision(i));
    }
}
