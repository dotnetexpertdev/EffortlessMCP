using EffortlessMCP.Features.HttpExecution.Contracts;
using EffortlessMCP.Features.Security.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;

namespace EffortlessMCP.Features.Guard.Contracts;

/// <summary>Rules of one environment that apply at once, whatever the active release says.</summary>
/// <param name="Approvals"><c>off</c>, <c>high-impact</c> or <c>writes</c>: which calls wait until a person allows them.</param>
/// <param name="ToolSearch"><c>off</c>, <c>auto</c> (from 41 tools) or <c>on</c>: offer a search instead of the whole list.</param>
/// <param name="PerUser">Each person signs in to the API with their own account. The shared credential is then never used.</param>
public sealed record GuardSettings(string Approvals = "off", bool MaskPersonal = false, IReadOnlyList<string>? MaskFields = null, string ToolSearch = "off", bool PerUser = false)
{
    public const int ManyTools = 40;
    public static GuardSettings None { get; } = new();
    /// <summary>What a new environment starts with.</summary>
    public static GuardSettings Fresh { get; } = new("writes", ToolSearch: "auto");
    public bool Masks => MaskPersonal || MaskFields is { Count: > 0 };
    public bool Asks(string risk) => Approvals switch { "writes" => !Risk.IsRead(risk), "high-impact" => Risk.Rank(risk) >= 3, _ => false };
    public bool Searches(int tools) => ToolSearch == "on" || ToolSearch == "auto" && tools > ManyTools;
}

/// <param name="State"><c>approved</c> (and used up by this answer), <c>denied</c>, <c>pending</c> or <c>full</c>.</param>
public sealed record GuardAnswer(string State, string? By = null);

/// <summary>What the call path asks of the hosted service. A private runtime has none of this.</summary>
public interface ICallGuard
{
    GuardSettings Settings(string environment);
    /// <summary>The person behind a caller, or null for a shared key.</summary>
    string? PersonOf(string environment, string principalId);
    /// <summary>Waits a short time for a decision about exactly this request. "approved" is given once per decision.</summary>
    Task<GuardAnswer> AskAsync(string environment, ToolDefinition tool, Principal principal, BuiltRequest request, CancellationToken ct);
    string Link(string environment, string page);
}
