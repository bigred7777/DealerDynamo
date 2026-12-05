using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Service;

public class OpCode : RooftopEntity
{
    public string Code { get; set; } = "";
    public string Description { get; set; } = "";
    public decimal DefaultHours { get; set; }
    public Guid? PayTypeId { get; set; }
}

public class OpCodeConfiguration : IEntityTypeConfiguration<OpCode>
{
    public void Configure(EntityTypeBuilder<OpCode> b)
    {
        b.ToTable("OpCode", "service");
        b.Property(x => x.Code).HasMaxLength(40);
        b.Property(x => x.Description).HasMaxLength(500);
        b.Property(x => x.DefaultHours).HasPrecision(18, 4);
        b.AllowsRooftopChildren();
        b.BelongsTo<OpCode, PayType>(nameof(OpCode.PayTypeId));
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.Code }).IsUnique();
    }
}
