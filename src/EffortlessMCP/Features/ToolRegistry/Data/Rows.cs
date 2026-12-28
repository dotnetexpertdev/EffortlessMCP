using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace EffortlessMCP.Features.ToolRegistry.Data;

internal sealed class DestinationRow { public string OrganizationId { get; set; } = ""; public string Id { get; set; } = ""; public string EnvironmentId { get; set; } = ""; public string SourceId { get; set; } = ""; public string Name { get; set; } = ""; public string Origin { get; set; } = ""; public string BasePath { get; set; } = ""; public DateTimeOffset? WithdrawnAt { get; set; } }
internal sealed class CredentialRefRow { public string OrganizationId { get; set; } = ""; public string EnvironmentId { get; set; } = ""; public string Name { get; set; } = ""; public string DestinationId { get; set; } = ""; public string Kind { get; set; } = ""; public string? Parameter { get; set; } }
internal sealed class DraftRow { public string OrganizationId { get; set; } = ""; public string EnvironmentId { get; set; } = ""; public int Revision { get; set; } public DateTimeOffset UpdatedAt { get; set; } public string UpdatedBy { get; set; } = ""; }
internal sealed class ToolRow
{
    public string OrganizationId { get; set; } = ""; public string Id { get; set; } = ""; public string EnvironmentId { get; set; } = ""; public string SourceId { get; set; } = ""; public string OperationKey { get; set; } = ""; public string Name { get; set; } = ""; public string NameKey { get; set; } = ""; public string? NameNote { get; set; }
    public string State { get; set; } = ""; public string SnapshotId { get; set; } = ""; public string Operation { get; set; } = ""; public string? PendingOperation { get; set; } public string? PendingSnapshotId { get; set; } public string? PendingChange { get; set; }
    public string Risk { get; set; } = ""; public string RiskReasons { get; set; } = "[]"; public string? RiskDecision { get; set; } public string Choices { get; set; } = "{}"; public string[] Suspicious { get; set; } = []; public string? Approval { get; set; } public string? PublishedName { get; set; } public int? NarrowedAt { get; set; } public DateTimeOffset? RemovedAt { get; set; } public uint Version { get; set; }
}
internal sealed class HistoryRow { public string OrganizationId { get; set; } = ""; public long Id { get; set; } public string ToolId { get; set; } = ""; public string Action { get; set; } = ""; public string Detail { get; set; } = ""; public string Actor { get; set; } = ""; public DateTimeOffset At { get; set; } }
internal sealed class ReleaseRow { public string OrganizationId { get; set; } = ""; public string Id { get; set; } = ""; public string EnvironmentId { get; set; } = ""; public int Number { get; set; } public string Content { get; set; } = ""; public string Hash { get; set; } = ""; public string Signature { get; set; } = ""; public DateTimeOffset CreatedAt { get; set; } public string CreatedBy { get; set; } = ""; public string Summary { get; set; } = ""; }
internal sealed class ActivationRow { public string OrganizationId { get; set; } = ""; public long Id { get; set; } public string EnvironmentId { get; set; } = ""; public string ReleaseId { get; set; } = ""; public string Reason { get; set; } = ""; public string Actor { get; set; } = ""; public DateTimeOffset At { get; set; } }

internal sealed class Map : IEntityTypeConfiguration<DestinationRow>, IEntityTypeConfiguration<CredentialRefRow>, IEntityTypeConfiguration<DraftRow>, IEntityTypeConfiguration<ToolRow>, IEntityTypeConfiguration<HistoryRow>, IEntityTypeConfiguration<ReleaseRow>, IEntityTypeConfiguration<ActivationRow>
{
    public void Configure(EntityTypeBuilder<DestinationRow> builder) => builder.ToTable("destination", "tool_registry").HasKey(x => new { x.OrganizationId, x.Id });
    public void Configure(EntityTypeBuilder<CredentialRefRow> builder) => builder.ToTable("credential_ref", "tool_registry").HasKey(x => new { x.OrganizationId, x.EnvironmentId, x.Name });
    public void Configure(EntityTypeBuilder<DraftRow> builder) => builder.ToTable("draft", "tool_registry").HasKey(x => new { x.OrganizationId, x.EnvironmentId });
    public void Configure(EntityTypeBuilder<ToolRow> builder) { builder.ToTable("tool", "tool_registry").HasKey(x => new { x.OrganizationId, x.Id }); builder.Property(x => x.Version).IsRowVersion(); builder.Property<string>("SearchText").ValueGeneratedOnAddOrUpdate(); }
    public void Configure(EntityTypeBuilder<HistoryRow> builder) { builder.ToTable("approval_history", "tool_registry").HasKey(x => new { x.OrganizationId, x.Id }); builder.Property(x => x.Id).ValueGeneratedOnAdd(); }
    public void Configure(EntityTypeBuilder<ReleaseRow> builder) => builder.ToTable("release", "tool_registry").HasKey(x => new { x.OrganizationId, x.Id });
    public void Configure(EntityTypeBuilder<ActivationRow> builder) { builder.ToTable("activation", "tool_registry").HasKey(x => new { x.OrganizationId, x.Id }); builder.Property(x => x.Id).ValueGeneratedOnAdd(); }
}
