using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace EffortlessMCP.Features.Guard.Data;

internal sealed class ApprovalRow { public string OrganizationId { get; set; } = ""; public string Id { get; set; } = ""; public string EnvironmentId { get; set; } = ""; public string Hash { get; set; } = ""; public string ToolId { get; set; } = ""; public string ToolName { get; set; } = ""; public string Risk { get; set; } = ""; public string PrincipalId { get; set; } = ""; public string? Person { get; set; } public byte[]? Sealed { get; set; } public string State { get; set; } = "Pending"; public DateTimeOffset CreatedAt { get; set; } public DateTimeOffset ExpiresAt { get; set; } public string? DecidedBy { get; set; } public DateTimeOffset? DecidedAt { get; set; } }
internal sealed class CallRow { public string OrganizationId { get; set; } = ""; public string Id { get; set; } = ""; public string EnvironmentId { get; set; } = ""; public DateTimeOffset At { get; set; } public string ToolId { get; set; } = ""; public string ToolName { get; set; } = ""; public string Risk { get; set; } = ""; public string PrincipalId { get; set; } = ""; public string PrincipalKind { get; set; } = ""; public string? Person { get; set; } public string Origin { get; set; } = ""; public string Outcome { get; set; } = ""; public string? Code { get; set; } public int? BackendStatus { get; set; } public int Attempts { get; set; } public long Milliseconds { get; set; } public int Release { get; set; } public string? ApprovedBy { get; set; } }
internal sealed class QuestionRow { public string OrganizationId { get; set; } = ""; public string Id { get; set; } = ""; public string EnvironmentId { get; set; } = ""; public string Text { get; set; } = ""; public string Expected { get; set; } = ""; public string CreatedBy { get; set; } = ""; public DateTimeOffset CreatedAt { get; set; } }

internal sealed class Map : IEntityTypeConfiguration<ApprovalRow>, IEntityTypeConfiguration<CallRow>, IEntityTypeConfiguration<QuestionRow>
{
    public void Configure(EntityTypeBuilder<ApprovalRow> builder) => builder.ToTable("call_approval", "organizations").HasKey(x => new { x.OrganizationId, x.Id });
    public void Configure(EntityTypeBuilder<CallRow> builder) => builder.ToTable("call_record", "organizations").HasKey(x => new { x.OrganizationId, x.Id });
    public void Configure(EntityTypeBuilder<QuestionRow> builder) => builder.ToTable("question", "tool_registry").HasKey(x => new { x.OrganizationId, x.Id });
}
