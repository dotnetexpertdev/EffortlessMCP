using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace EffortlessMCP.Features.Organizations.Data;

internal sealed class OrganizationRow { public string OrganizationId { get; set; } = ""; public string Name { get; set; } = ""; public string Slug { get; set; } = ""; public string State { get; set; } = "Active"; public DateTimeOffset? ClosedAt { get; set; } }
internal sealed class MembershipRow { public string OrganizationId { get; set; } = ""; public string UserId { get; set; } = ""; public string Role { get; set; } = ""; }
internal sealed class ProjectRow { public string OrganizationId { get; set; } = ""; public string Id { get; set; } = ""; public string Name { get; set; } = ""; public string Slug { get; set; } = ""; public DateTimeOffset CreatedAt { get; set; } public uint Version { get; set; } }
internal sealed class EnvironmentRow
{
    public string OrganizationId { get; set; } = ""; public string Id { get; set; } = ""; public string ProjectId { get; set; } = ""; public string Name { get; set; } = ""; public string Slug { get; set; } = ""; public string Type { get; set; } = "";
    public string Delivery { get; set; } = "hosted"; public bool Disabled { get; set; } public bool SyncCompatible { get; set; } = true; public byte[] VerifierKey { get; set; } = []; public string Policy { get; set; } = "{}"; public string[] RefusedIssuers { get; set; } = []; public DateTimeOffset? CaptureUntil { get; set; } public string? CaptureBy { get; set; } public string[] CaptureHide { get; set; } = []; public bool CaptureEnded { get; set; } public string Approvals { get; set; } = "off"; public bool MaskPersonal { get; set; } public string[] MaskFields { get; set; } = []; public string ToolSearch { get; set; } = "off"; public bool PerUser { get; set; } public uint Version { get; set; }
}
internal sealed class CapturedCallRow { public string OrganizationId { get; set; } = ""; public string EnvironmentId { get; set; } = ""; public string CorrelationId { get; set; } = ""; public string Tool { get; set; } = ""; public string Arguments { get; set; } = ""; public DateTimeOffset At { get; set; } public DateTimeOffset ExpiresAt { get; set; } }

internal sealed class Map : IEntityTypeConfiguration<OrganizationRow>, IEntityTypeConfiguration<MembershipRow>, IEntityTypeConfiguration<ProjectRow>, IEntityTypeConfiguration<EnvironmentRow>, IEntityTypeConfiguration<CapturedCallRow>
{
    public void Configure(EntityTypeBuilder<OrganizationRow> builder) => builder.ToTable("organization", "organizations").HasKey(x => x.OrganizationId);
    public void Configure(EntityTypeBuilder<CapturedCallRow> builder) => builder.ToTable("captured_call", "organizations").HasKey(x => new { x.OrganizationId, x.EnvironmentId, x.CorrelationId });
    public void Configure(EntityTypeBuilder<MembershipRow> builder) => builder.ToTable("membership", "organizations").HasKey(x => new { x.OrganizationId, x.UserId });
    public void Configure(EntityTypeBuilder<ProjectRow> builder) { builder.ToTable("project", "organizations").HasKey(x => new { x.OrganizationId, x.Id }); builder.Property(x => x.Version).IsRowVersion(); builder.Property(x => x.CreatedAt).ValueGeneratedOnAdd(); }
    public void Configure(EntityTypeBuilder<EnvironmentRow> builder) { builder.ToTable("environment", "organizations").HasKey(x => new { x.OrganizationId, x.Id }); builder.Property(x => x.Version).IsRowVersion(); }
}
