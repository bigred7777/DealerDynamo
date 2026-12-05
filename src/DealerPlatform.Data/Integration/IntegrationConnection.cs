using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Integration;

/// <summary>A tenant's connection to an external system. Credentials live in a secret store, never in the database.</summary>
public class IntegrationConnection : TenantEntity
{
    public string Name { get; set; } = "";
    public IntegrationKind Kind { get; set; }
    public string Provider { get; set; } = "";
    /// <summary>Reference (name or ARN) of the secret in the secret store; never the secret itself.</summary>
    public string? CredentialsSecretRef { get; set; }
    public ConnectionStatus Status { get; set; }
    public string? ConfigJson { get; set; }
}

public class IntegrationConnectionConfiguration : IEntityTypeConfiguration<IntegrationConnection>
{
    public void Configure(EntityTypeBuilder<IntegrationConnection> b)
    {
        b.ToTable("IntegrationConnection", "integration", t => t.HasCheckConstraint("CK_IntegrationConnection_ConfigJson", "ISJSON([ConfigJson]) = 1"));
        b.Property(x => x.Kind).AsStringEnum();
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.CredentialsSecretRef).HasMaxLength(400);
        b.Property(x => x.ConfigJson).HasColumnType("nvarchar(max)");
        b.HasIndex(x => new { x.TenantId, x.Name }).IsUnique();
    }
}
