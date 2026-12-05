using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

/// <summary>ScopeId is a rooftop id, or an accounting company id for JournalEntry and Check sequences.</summary>
public class NumberSequence : TenantEntity
{
    public SequenceScope ScopeType { get; set; }
    public Guid ScopeId { get; set; }
    public SequenceKind Kind { get; set; }
    public long NextValue { get; set; }
}

public class NumberSequenceConfiguration : IEntityTypeConfiguration<NumberSequence>
{
    public void Configure(EntityTypeBuilder<NumberSequence> b)
    {
        b.ToTable("NumberSequence", "platform");
        b.Property(x => x.ScopeType).AsStringEnum();
        b.Property(x => x.Kind).AsStringEnum();
        b.HasIndex(x => new { x.TenantId, x.ScopeType, x.ScopeId, x.Kind }).IsUnique();
    }
}
