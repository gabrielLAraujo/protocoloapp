using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using ProtocoloApp.Api.Shared.Data;

namespace ProtocoloApp.Api.Features.OAuth;

public sealed class OAuthClientConfiguration : IEntityTypeConfiguration<OAuthClient>
{
    public void Configure(EntityTypeBuilder<OAuthClient> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("oauth_clients");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.ClientId).HasMaxLength(64).IsRequired();
        builder.HasIndex(c => c.ClientId).IsUnique();
        builder.Property(c => c.ClientName).HasMaxLength(OAuthClient.MaxNameLength).IsRequired();
        builder.Property(c => c.RedirectUris).IsRequired();
    }
}

public sealed class OAuthAuthorizationCodeConfiguration : IEntityTypeConfiguration<OAuthAuthorizationCode>
{
    public void Configure(EntityTypeBuilder<OAuthAuthorizationCode> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("oauth_authorization_codes");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.CodeHash).HasMaxLength(64).IsRequired();
        builder.HasIndex(c => c.CodeHash).IsUnique();
        builder.Property(c => c.RedirectUri).HasMaxLength(500).IsRequired();
        builder.Property(c => c.CodeChallenge).HasMaxLength(128).IsRequired();
        builder.Property(c => c.Scope).HasMaxLength(100).IsRequired();
        builder.Property(c => c.Resource).HasMaxLength(500);
        builder.Property(c => c.OAuthClientId).HasColumnName("oauth_client_id");
        builder.HasIndex(c => c.ExpiresAt);
        builder.HasOne<OAuthClient>().WithMany().HasForeignKey(c => c.OAuthClientId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<AppUser>().WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
