using System.Text.Json;

namespace EffortlessMCP.Features.ToolRegistry.Contracts;

public static class Risk
{
    public const string ReadPublic = "read-public", ReadSensitive = "read-sensitive", Write = "write", HighImpact = "high-impact", Unknown = "unknown";
    public static readonly string[] All = [ReadPublic, ReadSensitive, Write, HighImpact, Unknown];
    /// <summary>Unknown counts as high impact everywhere.</summary>
    public static int Rank(string risk) => risk switch { ReadPublic => 0, ReadSensitive => 1, Write => 2, _ => 3 };
    public static bool IsRead(string risk) => Rank(risk) <= 1;
}

/// <summary>
/// Whether a call may be sent again after a failure. Without a decision by a person the answer is <see cref="No"/>, also for a GET:
/// some APIs change data on a GET, and neither the method nor our risk rules can prove that this one does not.
/// </summary>
public static class Idempotency
{
    public const string Safe = "safe", Idempotent = "idempotent", KeySupported = "key-supported", No = "not-idempotent";
}

/// <summary>One value the caller supplies, and where it goes in the request.</summary>
public sealed record ParamBinding(string From, string In, string Name, string Style, bool Explode, bool AllowReserved = false, bool Required = false);
/// <summary>A value the publisher set. It wins over anything with the same place and name.</summary>
public sealed record FixedValue(string In, string Name, string Value);
/// <param name="Mode"><c>none</c>, <c>merged</c> (properties beside parameters) or <c>body</c> (one argument).</param>
public sealed record BodyMapping(string Mode, string? ContentType = null, IReadOnlyList<string>? Properties = null, bool Required = false);
public sealed record RequestMapping(string DestinationId, string Method, string PathTemplate, IReadOnlyList<ParamBinding> Bindings, IReadOnlyList<FixedValue> Fixed, BodyMapping Body);
/// <param name="Mode"><c>none</c>, <c>service</c> or <c>per-user</c>.</param>
public sealed record ToolAuth(string Mode, string? CredentialRef = null);
/// <param name="ErrorFields">JSON Pointers whose text may be shown for 400, 409 and 422.</param>
/// <param name="PartialErrors">JSON Pointer to an array of failed items inside a successful reply.</param>
public sealed record ResponseMapping(bool Strict, IReadOnlyList<string> ErrorFields, string? PartialErrors = null, string? PartialSuccesses = null, IReadOnlyList<int>? NotProcessedStatuses = null, JsonElement? DocumentedSchema = null, IReadOnlyList<string>? MediaTypes = null, PageMapping? Page = null);
/// <param name="Next">Where the API names the next page: a JSON Pointer into its answer, or <c>Link</c> for that header.</param>
/// <param name="Inputs">The tool's inputs that choose a page. Only their values are taken from the API's hint.</param>
public sealed record PageMapping(string Next, IReadOnlyList<string> Inputs);
public sealed record ToolSource(string SourceId, string SnapshotId, string SnapshotHash, string Pointer);

/// <summary>A published tool. It is data: nothing is generated or compiled from it.</summary>
public sealed record ToolDefinition(
    string ToolId, string Name, string Title, string Description, string Risk, JsonElement InputSchema, JsonElement? OutputSchema,
    RequestMapping Request, ToolAuth Auth, ResponseMapping Response, string Idempotency, IReadOnlyList<string> Scopes,
    IReadOnlyList<string>? Groups = null, bool Public = false, int TimeoutSeconds = 30, string? IdempotencyHeader = null, string? StatusCheckTool = null, ToolSource? Source = null);

/// <summary>An approved backend address. Tools refer to its ID; a caller can never supply one.</summary>
public sealed record Destination(string Id, string Name, string Origin, string BasePath);
/// <summary>Where a secret goes. Never the secret.</summary>
/// <param name="Kind"><c>header</c>, <c>query</c>, <c>basic</c> or <c>bearer</c>.</param>
public sealed record CredentialPlacement(string Ref, string Kind, string? Name, string DestinationId);
public sealed record TrustedIssuer(string Issuer, string? MetadataUrl, IReadOnlyList<string> Algorithms, string GroupsClaim = "groups")
{
    /// <summary>What an administrator accepts: the issuer, and where its keys and groups come from when that is not the usual place.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string Term => $"{Issuer}{(MetadataUrl is null ? "" : $" (keys from {MetadataUrl})")}{(GroupsClaim == "groups" ? "" : $" (groups from {GroupsClaim})")}";
}
public sealed record EnvironmentPolicy(bool AnonymousAccess, IReadOnlyList<TrustedIssuer> Issuers, IReadOnlyList<string> AllowedOrigins, int CallsPerPrincipal = 60, int CallsPerEnvironment = 600, int InFlight = 50, int InFlightPerBackend = 20);

/// <summary>An immutable, numbered set of everything a data plane needs to serve one environment.</summary>
public sealed record CatalogueRelease(
    int Schema, string Organization, string Project, string Environment, int Number,
    IReadOnlyList<Destination> Destinations, IReadOnlyList<CredentialPlacement> Credentials, EnvironmentPolicy Policy, IReadOnlyList<ToolDefinition> Tools)
{
    public const int CurrentSchema = 1;
}
