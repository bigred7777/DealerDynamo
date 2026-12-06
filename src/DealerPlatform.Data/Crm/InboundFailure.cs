using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>
/// An inbound SMS or crm email that was signed and routed to a tenant but could not be handled for a deterministic reason (unparseable
/// mail, an unusable sender, a handler bug), kept so it is never lost silently and never answered 503 (which would make the sender
/// retry it forever; Plan 3 Task 12, ruling R35). <see cref="Raw"/> is the received payload as text, at most <see cref="MaxRawLength"/>
/// characters, with <see cref="TruncationMarker"/> appended when cut. Personal data (message bodies): never logged. Append-only
/// (grant ReadInsert).
/// </summary>
public class InboundFailure : TenantEntity
{
    /// <summary>1 MiB of characters.</summary>
    public const int MaxRawLength = 1_048_576;

    public const string TruncationMarker = "\n[truncated]";

    /// <summary><c>Sms</c> or <c>Email</c>.</summary>
    public ContactChannel Channel { get; set; }

    /// <summary>A fixed reason code (never input text), e.g. <c>parse-error</c>, <c>invalid-sender</c>, <c>handler-error</c>.</summary>
    public string Reason { get; set; } = "";

    public string Raw { get; set; } = "";

    public DateTime ReceivedAt { get; set; }

    /// <summary><paramref name="raw"/> cut to <see cref="MaxRawLength"/> characters in all, marker included, when longer.</summary>
    public static string Cap(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        if (raw.Length <= MaxRawLength)
            return raw;
        var keep = MaxRawLength - TruncationMarker.Length;
        // Never split a surrogate pair.
        if (char.IsHighSurrogate(raw[keep - 1]))
            keep--;
        return string.Concat(raw.AsSpan(0, keep), TruncationMarker);
    }
}

public class InboundFailureConfiguration : IEntityTypeConfiguration<InboundFailure>
{
    public void Configure(EntityTypeBuilder<InboundFailure> b)
    {
        b.ToTable("InboundFailure", "crm", t => t.HasCheckConstraint("CK_InboundFailure_Raw_Length", $"LEN([Raw]) <= {InboundFailure.MaxRawLength}"));
        b.Property(x => x.Channel).AsStringEnum();
        b.Property(x => x.Reason).HasMaxLength(100);
        b.Property(x => x.Raw).HasColumnType("nvarchar(max)");
        b.Property(x => x.ReceivedAt).HasColumnType("datetime2(3)");
        b.HasIndex(x => new { x.TenantId, x.ReceivedAt });
    }
}
