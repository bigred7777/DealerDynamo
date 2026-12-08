using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

public class CustomerEmail : TenantEntity, ISoftDeletable
{
    /// <summary>The most characters of <see cref="UndeliverableReason"/> (a reason code, never provider text).</summary>
    public const int MaxUndeliverableReasonLength = 64;

    private string _address = "";

    public Guid CustomerId { get; set; }
    public ContactLabel Label { get; set; }
    public bool IsPrimary { get; set; }

    /// <summary>
    /// The normalised address. User decision 5: changing a set address to a different value clears <see cref="UndeliverableAt"/> and
    /// <see cref="UndeliverableReason"/> (the flag belongs to the old address). EF reads and writes the backing field, so loading a row never
    /// clears it.
    /// </summary>
    public string Address
    {
        get => _address;
        set
        {
            // Only a real change of an existing address (review fix round 1, M6): an object initialiser that sets the flag before the first
            // address keeps it.
            if (_address.Length > 0 && !string.Equals(_address, value, StringComparison.Ordinal))
            {
                UndeliverableAt = null;
                UndeliverableReason = null;
            }

            _address = value;
        }
    }

    public bool IsDeleted { get; set; }

    /// <summary>
    /// User decision 5 (spec 7.4): when the provider reported a hard bounce for this address (the event's time); null while deliverable. An
    /// email to a flagged point fails at claim (<c>email-undeliverable</c>).
    /// </summary>
    public DateTime? UndeliverableAt { get; set; }

    /// <summary>Why the point is undeliverable: a reason code (<c>hard-bounce</c>), never provider text or an address.</summary>
    public string? UndeliverableReason { get; set; }
}

public class CustomerEmailConfiguration : IEntityTypeConfiguration<CustomerEmail>
{
    public void Configure(EntityTypeBuilder<CustomerEmail> b)
    {
        b.ToTable("CustomerEmail", "crm");
        b.Property(x => x.Label).AsStringEnum();
        b.Property(x => x.Address).HasMaxLength(320).HasField("_address").UsePropertyAccessMode(PropertyAccessMode.PreferField);
        b.Property(x => x.UndeliverableAt).HasColumnType("datetime2(3)");
        b.Property(x => x.UndeliverableReason).HasMaxLength(CustomerEmail.MaxUndeliverableReasonLength);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(x => new { x.TenantId, x.Address });
        // The database enforces what the API promises: a live contact point once per customer, and one live primary.
        // Named indexes: the unnamed (TenantId, CustomerId) one is the FK's index and stays unfiltered.
        b.HasIndex(x => new { x.TenantId, x.CustomerId, x.Address }, "UX_CustomerEmail_Customer_Address").IsUnique().HasFilter("[IsDeleted] = 0");
        b.HasIndex(x => new { x.TenantId, x.CustomerId }, "UX_CustomerEmail_Customer_Primary").IsUnique()
            .HasFilter("[IsPrimary] = 1 AND [IsDeleted] = 0");
    }
}
