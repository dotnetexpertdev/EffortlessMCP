using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace EffortlessMCP.Features.Sync.Data;

internal sealed class RunRow { public string OrganizationId { get; set; } = ""; public string Id { get; set; } = ""; public string SourceId { get; set; } = ""; public string Trigger { get; set; } = ""; public string State { get; set; } = ""; public string? Code { get; set; } public string? Summary { get; set; } public string? SnapshotId { get; set; } public DateTimeOffset StartedAt { get; set; } public DateTimeOffset? FinishedAt { get; set; } }
internal sealed class Map : IEntityTypeConfiguration<RunRow> { public void Configure(EntityTypeBuilder<RunRow> builder) => builder.ToTable("run", "sync").HasKey(x => new { x.OrganizationId, x.Id }); }
