using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace EffortlessMCP.Features.ApiSources.Data;

internal sealed class SourceRow
{
    public string OrganizationId { get; set; } = ""; public string Id { get; set; } = ""; public string ProjectId { get; set; } = ""; public string Name { get; set; } = ""; public string Kind { get; set; } = ""; public string? Address { get; set; } public string[] ApprovedOrigins { get; set; } = [];
    public string PermissionBy { get; set; } = ""; public DateTimeOffset PermissionAt { get; set; } public int IntervalSeconds { get; set; } = 60; public string? Etag { get; set; } public string? LastModified { get; set; } public string? ValidatedSnapshot { get; set; }
    public DateTimeOffset? NextCheckAt { get; set; } public DateTimeOffset? LastCheckAt { get; set; } public DateTimeOffset? LastSuccessAt { get; set; } public string? LastState { get; set; } public string? LastCode { get; set; } public int Failures { get; set; }
}
internal sealed class SnapshotRow { public string OrganizationId { get; set; } = ""; public string Id { get; set; } = ""; public string SourceId { get; set; } = ""; public int Number { get; set; } public string RawHash { get; set; } = ""; public int RulesVersion { get; set; } = 1; public string CanonicalHash { get; set; } = ""; public byte[] Files { get; set; } = []; public string Origin { get; set; } = ""; public string Report { get; set; } = ""; public DateTimeOffset CreatedAt { get; set; } }
internal sealed class CheckRow { public string OrganizationId { get; set; } = ""; public long Id { get; set; } public string SnapshotId { get; set; } = ""; public DateTimeOffset CheckedAt { get; set; } public bool Damaged { get; set; } }
internal sealed class OperationRow { public string OrganizationId { get; set; } = ""; public string SnapshotId { get; set; } = ""; public string Key { get; set; } = ""; public int Position { get; set; } public string Method { get; set; } = ""; public string Path { get; set; } = ""; public string? Title { get; set; } public string Outcome { get; set; } = ""; public string? Data { get; set; } public string Findings { get; set; } = "[]"; }

internal sealed class Map : IEntityTypeConfiguration<SourceRow>, IEntityTypeConfiguration<SnapshotRow>, IEntityTypeConfiguration<CheckRow>, IEntityTypeConfiguration<OperationRow>
{
    public void Configure(EntityTypeBuilder<SourceRow> builder) => builder.ToTable("source", "api_sources").HasKey(x => new { x.OrganizationId, x.Id });
    public void Configure(EntityTypeBuilder<SnapshotRow> builder) => builder.ToTable("snapshot", "api_sources").HasKey(x => new { x.OrganizationId, x.Id });
    public void Configure(EntityTypeBuilder<CheckRow> builder) { builder.ToTable("snapshot_check", "api_sources").HasKey(x => new { x.OrganizationId, x.Id }); builder.Property(x => x.Id).ValueGeneratedOnAdd(); }
    public void Configure(EntityTypeBuilder<OperationRow> builder) => builder.ToTable("operation", "api_sources").HasKey(x => new { x.OrganizationId, x.SnapshotId, x.Key });
}
