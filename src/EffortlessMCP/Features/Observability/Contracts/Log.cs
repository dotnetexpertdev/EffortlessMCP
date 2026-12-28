using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace EffortlessMCP.Features.Observability.Contracts;

/// <summary>
/// Every log event this application writes. Names of tools chosen by callers, addresses, bodies and headers are not fields here,
/// so they cannot reach a log. An architecture test stops any other logging call.
/// </summary>
public static partial class Log
{
    [LoggerMessage(1000, LogLevel.Information, "EffortlessMCP {Version} started in {Mode} mode on {Address}")] public static partial void Started(this ILogger l, string version, string mode, string address);
    [LoggerMessage(1001, LogLevel.Error, "Startup stopped: {Code} {Reason}")] public static partial void StartupStopped(this ILogger l, string code, string reason);
    [LoggerMessage(1002, LogLevel.Warning, "Not ready: {Code} {Reason}")] public static partial void NotReady(this ILogger l, string code, string reason);
    [LoggerMessage(1100, LogLevel.Information, "Release {Release} is active for {Environment} with {Tools} tools")] public static partial void ReleaseActive(this ILogger l, int release, string environment, int tools);
    [LoggerMessage(1101, LogLevel.Error, "Release {Release} for {Environment} was refused: {Code}")] public static partial void ReleaseRefused(this ILogger l, int release, string environment, string code);
    [LoggerMessage(1200, LogLevel.Information, "Call {CorrelationId} {Outcome} {Code} tool={ToolId} release={Release} status={BackendStatus} attempts={Attempts} ms={Milliseconds} origin={Origin}")]
    public static partial void Call(this ILogger l, string correlationId, string outcome, string? code, string toolId, int release, int? backendStatus, int attempts, long milliseconds, string origin);
    [LoggerMessage(1201, LogLevel.Warning, "Refused {CorrelationId} {Reason} environment={Environment} tool={ToolId}")] public static partial void Denied(this ILogger l, string correlationId, string reason, string environment, string? toolId);
    [LoggerMessage(1003, LogLevel.Error, "Another program uses the name of the local command channel. Commands on this computer do not work until it stops; calls go on")] public static partial void ChannelTaken(this ILogger l);
    [LoggerMessage(1004, LogLevel.Error, "The program stops because a part of it failed: {Exception}")] public static partial void PartFailed(this ILogger l, string exception);
    [LoggerMessage(1202, LogLevel.Error, "Internal error {CorrelationId} {Exception}")] public static partial void InternalError(this ILogger l, string correlationId, string exception);
    [LoggerMessage(1204, LogLevel.Error, "The record of call {CorrelationId} could not be written")] public static partial void EventLost(this ILogger l, string correlationId);
    [LoggerMessage(1203, LogLevel.Warning, "Request refused before authentication: {Reason}")] public static partial void Rejected(this ILogger l, string reason);
    [LoggerMessage(1205, LogLevel.Warning, "The signing keys of {Issuer} could not be read: {Reason}. Known keys stay in use for up to 24 hours")] public static partial void KeysNotRead(this ILogger l, string issuer, string reason);
    [LoggerMessage(1206, LogLevel.Warning, "The next page of call {CorrelationId} was not offered: RESPONSE_INVALID tool={ToolId}")] public static partial void PageRefused(this ILogger l, string correlationId, string toolId);
    [LoggerMessage(1300, LogLevel.Information, "Runtime {Runtime} applied {Document} version {Version}")] public static partial void DocumentApplied(this ILogger l, string runtime, string document, int version);
    [LoggerMessage(1301, LogLevel.Warning, "Runtime {Runtime} did not apply {Document}: {Code}")] public static partial void DocumentRefused(this ILogger l, string runtime, string document, string code);
    [LoggerMessage(1302, LogLevel.Warning, "Management plane contact failed: {Code}. The runtime continues with its stored configuration")] public static partial void ContactFailed(this ILogger l, string code);
    [LoggerMessage(1400, LogLevel.Information, "Import {SourceId} finished: {Supported} supported, {Warned} with warnings, {Excluded} excluded")] public static partial void Imported(this ILogger l, string sourceId, int supported, int warned, int excluded);
    [LoggerMessage(1401, LogLevel.Information, "Check of {SourceId} ended as {State} {Code}")] public static partial void Checked(this ILogger l, string sourceId, string state, string? code);
    [LoggerMessage(1500, LogLevel.Information, "Audit {Action} {Subject} by {Actor} in {OrganizationId}")] public static partial void Audited(this ILogger l, string action, string subject, string actor, string organizationId);
    [LoggerMessage(1501, LogLevel.Warning, "Audit credential.use-denied {Reference}: asked for with purpose {Purpose}")] public static partial void CredentialDenied(this ILogger l, string reference, string purpose);
    [LoggerMessage(1600, LogLevel.Warning, "Log files are not being written: {Reason}")] public static partial void LoggingDegraded(this ILogger l, string reason);
}

public static class Telemetry
{
    public const string Name = "EffortlessMCP";
    public static readonly ActivitySource Source = new(Name);
    public static readonly Meter Meter = new(Name);
    public static readonly Counter<long> Calls = Meter.CreateCounter<long>("effortlessmcp.calls");
    public static readonly Counter<long> Decisions = Meter.CreateCounter<long>("effortlessmcp.decisions");
    public static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("effortlessmcp.call.duration", "ms");
    public static readonly Histogram<double> Overhead = Meter.CreateHistogram<double>("effortlessmcp.call.overhead", "ms");
}

/// <summary>What is kept about one call. No arguments and no results.</summary>
public sealed record InvocationRecord(string CorrelationId, DateTimeOffset At, string Organization, string Project, string Environment, int Release, string ToolId, string ToolName, string PrincipalId, string PrincipalKind, string Origin, string Outcome, string? Code, int? BackendStatus, int Attempts, long Milliseconds, DateTimeOffset? SentAt, string Risk = "", string? ApprovedBy = null);
public interface IInvocationSink { void Record(InvocationRecord record); }
/// <summary>The one exception: for a limited time, outside production, an administrator may keep the inputs of calls without their sensitive fields.</summary>
public interface IArgumentCapture
{
    /// <summary>Null when nothing may be kept now. Otherwise the names of more fields to remove.</summary>
    IReadOnlyCollection<string>? Wanted(string environment);
    void Keep(string environment, string correlationId, string tool, string arguments);
}

/// <summary>The last calls, in memory. The hosted service also stores them.</summary>
public sealed class RecentInvocations : IInvocationSink
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<InvocationRecord> _q = new();
    public void Record(InvocationRecord record) { _q.Enqueue(record); while (_q.Count > 2000) _q.TryDequeue(out _); }
    public IReadOnlyList<InvocationRecord> For(string organization, string project, string environment, int max) => [.. _q.Where(r => r.Organization == organization && r.Project == project && r.Environment == environment).Reverse().Take(max)];
}
