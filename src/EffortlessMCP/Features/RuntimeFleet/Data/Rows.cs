using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace EffortlessMCP.Features.RuntimeFleet.Data;

internal sealed class AccessKeyRow { public string OrganizationId { get; set; } = ""; public string Id { get; set; } = ""; public string EnvironmentId { get; set; } = ""; public string Name { get; set; } = ""; public string Hash { get; set; } = ""; public string[] Scopes { get; set; } = []; public string CreatedBy { get; set; } = ""; public DateTimeOffset CreatedAt { get; set; } public DateTimeOffset ExpiresAt { get; set; } public DateTimeOffset? RevokedAt { get; set; } public string? UserId { get; set; } }
internal sealed class CodeRow { public string OrganizationId { get; set; } = ""; public string Id { get; set; } = ""; public string EnvironmentId { get; set; } = ""; public string Hash { get; set; } = ""; public string Hint { get; set; } = ""; public string? Label { get; set; } public string State { get; set; } = "Active"; public string CreatedBy { get; set; } = ""; public DateTimeOffset CreatedAt { get; set; } public DateTimeOffset ExpiresAt { get; set; } public DateTimeOffset? UsedAt { get; set; } public string? UsedKey { get; set; } public string? UsedRequest { get; set; } public string? RuntimeId { get; set; } }
internal sealed class RuntimeRow { public string OrganizationId { get; set; } = ""; public string Id { get; set; } = ""; public string? Label { get; set; } public string PublicKey { get; set; } = ""; public string Version { get; set; } = ""; public string Platform { get; set; } = ""; public string State { get; set; } = "Active"; public DateTimeOffset CreatedAt { get; set; } public DateTimeOffset? LastContactAt { get; set; } public string? Report { get; set; } public int AccessVersion { get; set; } public string? AccessHash { get; set; } public string? AccessDocument { get; set; } }
internal sealed class AssignmentRow { public string OrganizationId { get; set; } = ""; public string RuntimeId { get; set; } = ""; public string EnvironmentId { get; set; } = ""; public int Revision { get; set; } public int Acknowledged { get; set; } public string? LastResult { get; set; } public string Narrowed { get; set; } = "{}"; }
internal sealed class BundleRow { public string OrganizationId { get; set; } = ""; public string RuntimeId { get; set; } = ""; public string EnvironmentId { get; set; } = ""; public int Revision { get; set; } public string ContentHash { get; set; } = ""; public string Document { get; set; } = ""; }

internal sealed class Map : IEntityTypeConfiguration<AccessKeyRow>, IEntityTypeConfiguration<CodeRow>, IEntityTypeConfiguration<RuntimeRow>, IEntityTypeConfiguration<AssignmentRow>, IEntityTypeConfiguration<BundleRow>
{
    public void Configure(EntityTypeBuilder<AccessKeyRow> builder) => builder.ToTable("access_key", "runtime_fleet").HasKey(x => new { x.OrganizationId, x.Id });
    public void Configure(EntityTypeBuilder<CodeRow> builder) => builder.ToTable("enrollment_code", "runtime_fleet").HasKey(x => new { x.OrganizationId, x.Id });
    public void Configure(EntityTypeBuilder<RuntimeRow> builder) { builder.ToTable("runtime", "runtime_fleet").HasKey(x => new { x.OrganizationId, x.Id }); builder.Property(x => x.Version).HasColumnName("version"); }
    public void Configure(EntityTypeBuilder<AssignmentRow> builder) => builder.ToTable("assignment", "runtime_fleet").HasKey(x => new { x.OrganizationId, x.RuntimeId, x.EnvironmentId });
    public void Configure(EntityTypeBuilder<BundleRow> builder) => builder.ToTable("config_bundle", "runtime_fleet").HasKey(x => new { x.OrganizationId, x.RuntimeId, x.EnvironmentId, x.Revision });
}
