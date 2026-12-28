using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace EffortlessMCP.Features.Identity.Data;

internal sealed class AccountRow { public string Email { get; set; } = ""; public string PasswordHash { get; set; } = ""; public string Stamp { get; set; } = ""; public bool Creator { get; set; } public DateTimeOffset CreatedAt { get; set; } public DateTimeOffset ChangedAt { get; set; } }
internal sealed class InvitationRow { public string Hash { get; set; } = ""; public string Email { get; set; } = ""; public bool Creator { get; set; } public string? OrganizationId { get; set; } public string? Role { get; set; } public string CreatedBy { get; set; } = ""; public DateTimeOffset ExpiresAt { get; set; } }

internal sealed class Map : IEntityTypeConfiguration<AccountRow>, IEntityTypeConfiguration<InvitationRow>
{
    public void Configure(EntityTypeBuilder<AccountRow> builder) => builder.ToTable("account", "platform").HasKey(x => x.Email);
    public void Configure(EntityTypeBuilder<InvitationRow> builder) => builder.ToTable("invitation", "platform").HasKey(x => x.Hash);
}
