using System.Text.Json;
using System.Text.Json.Nodes;

namespace EffortlessMCP.Features.ApiSources.Contracts;

/// <param name="Severity"><c>blocking</c>, <c>excluded</c> or <c>warning</c>.</param>
public sealed record Finding(string Severity, string Code, string Rule, string Message, string Pointer, string? Next = null, string? Operation = null);

public sealed record OperationParameter(string Name, string In, bool Required, string Style, bool Explode, bool AllowReserved, string? Description, JsonElement Schema);
public sealed record OperationBody(bool Required, string MediaType, JsonElement Schema);
/// <param name="Kind"><c>json</c>, <c>text</c> or <c>empty</c>.</param>
public sealed record OperationResponse(string Status, string Kind, string? MediaType, JsonElement? Schema);
public sealed record SecurityRequirement(IReadOnlyDictionary<string, IReadOnlyList<string>> Schemes);
public sealed record SecurityScheme(string Name, string Type, string? Scheme, string? In, string? ParameterName, string? Detail);

/// <summary>What EffortlessMCP knows about one operation. Text fields come from the document and are untrusted.</summary>
/// <param name="Security">Null means the document says nothing. An empty list means no authentication.</param>
public sealed record Operation(
    string Key, string Method, string Path, string Pointer, string? OperationId, string? Summary, string? Description, IReadOnlyList<string> Tags, bool Deprecated,
    IReadOnlyList<OperationParameter> Parameters, OperationBody? Body, IReadOnlyList<OperationResponse> Responses,
    IReadOnlyList<SecurityRequirement>? Security, IReadOnlyList<string>? Servers, Fingerprints Fingerprints);

public sealed record Fingerprints(string Destination, string Authentication, string Input, string Output, string Text)
{
    /// <summary>Everything that affects what a call does. Descriptive text is separate.</summary>
    public string Contract => $"{Destination}.{Authentication}.{Input}.{Output}";
}

/// <param name="Outcome"><c>supported</c>, <c>warned</c> or <c>excluded</c>.</param>
public sealed record ImportedOperation(string Key, string Method, string Path, string Outcome, Operation? Operation, IReadOnlyList<Finding> Findings);

public sealed record ServerCandidate(string Url, string? Description, IReadOnlyDictionary<string, ServerVariable>? Variables, string Scope);
public sealed record ServerVariable(string? Default, IReadOnlyList<string>? Values);

public sealed record ImportReport(
    int ModelVersion, int RulesVersion, string SpecVersion, string? Title, string CanonicalHash,
    IReadOnlyList<ServerCandidate> Servers, IReadOnlyList<SecurityScheme> SecuritySchemes,
    IReadOnlyList<Finding> DocumentFindings, IReadOnlyList<ImportedOperation> Operations, int TotalFindings)
{
    public int Supported => Operations.Count(o => o.Outcome == "supported");
    public int Warned => Operations.Count(o => o.Outcome == "warned");
    public int Excluded => Operations.Count(o => o.Outcome == "excluded");
}
