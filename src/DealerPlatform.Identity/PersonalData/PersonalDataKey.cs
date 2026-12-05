using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Identity.PersonalData;

/// <summary>
/// A key for Identity's personal-data protection (table <c>identity.PersonalDataKey</c>): the 32-byte key material, protected by
/// ASP.NET Core Data Protection (whose key ring is itself encrypted at rest with the key-encryption key). Used by
/// <see cref="PersonalDataLookupProtector"/>, which must be deterministic so that the protected NormalizedEmail can be looked up.
/// </summary>
public class PersonalDataKey
{
    public string KeyId { get; set; } = "";

    /// <summary>The key material as returned by <c>IDataProtector.Protect</c> (purpose <see cref="PersonalDataKeyRing.Purpose"/>).</summary>
    public byte[] ProtectedKey { get; set; } = [];

    public DateTime CreatedAt { get; set; }
}

public class PersonalDataKeyConfiguration : IEntityTypeConfiguration<PersonalDataKey>
{
    public void Configure(EntityTypeBuilder<PersonalDataKey> b)
    {
        b.ToTable("PersonalDataKey");
        b.HasKey(x => x.KeyId);
        b.Property(x => x.KeyId).HasMaxLength(32);
        b.Property(x => x.ProtectedKey).HasMaxLength(1024).IsRequired();
        b.Property(x => x.CreatedAt).HasColumnType("datetime2(3)").HasConversion<UtcDateTimeConverter>();
    }
}
