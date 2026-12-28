using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace EffortlessMCP.Features.Credentials.Data;

internal sealed class SecretRow { public string OrganizationId { get; set; } = ""; public string EnvironmentId { get; set; } = ""; public string Name { get; set; } = ""; public int Version { get; set; } public string Origin { get; set; } = ""; public byte[] WrappedKey { get; set; } = []; public byte[] Ciphertext { get; set; } = []; public string SetBy { get; set; } = ""; public DateTimeOffset SetAt { get; set; } public string? Renewal { get; set; } }
internal sealed class CheckRow { public string OrganizationId { get; set; } = ""; public string EnvironmentId { get; set; } = ""; public string Name { get; set; } = ""; public string Result { get; set; } = ""; public string? Code { get; set; } public string Message { get; set; } = ""; public string Tool { get; set; } = ""; public string CheckedBy { get; set; } = ""; public DateTimeOffset CheckedAt { get; set; } }
internal sealed class Map : IEntityTypeConfiguration<SecretRow>, IEntityTypeConfiguration<CheckRow>
{
    public void Configure(EntityTypeBuilder<CheckRow> builder) => builder.ToTable("secret_check", "credentials").HasKey(x => new { x.OrganizationId, x.EnvironmentId, x.Name });
    public void Configure(EntityTypeBuilder<SecretRow> builder) { builder.ToTable("secret", "credentials").HasKey(x => new { x.OrganizationId, x.EnvironmentId, x.Name }); builder.Property(x => x.Version).HasColumnName("version"); }
}
