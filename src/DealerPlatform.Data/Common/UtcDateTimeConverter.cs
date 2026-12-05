using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace DealerPlatform.Data.Common;

/// <summary>Reads every DateTime back as <see cref="DateTimeKind.Utc"/>; refuses to write any other kind (a Local or Unspecified value is a bug).</summary>
public sealed class UtcDateTimeConverter()
    : ValueConverter<DateTime, DateTime>(v => ToProvider(v), v => DateTime.SpecifyKind(v, DateTimeKind.Utc))
{
    internal static DateTime ToProvider(DateTime v) => v.Kind == DateTimeKind.Utc
        ? v
        : throw new InvalidOperationException($"DateTime must have Kind=Utc to be saved (was {v.Kind}); use DateTime.UtcNow or DateTime.SpecifyKind.");
}

public sealed class NullableUtcDateTimeConverter()
    : ValueConverter<DateTime?, DateTime?>(
        v => v.HasValue ? UtcDateTimeConverter.ToProvider(v.Value) : v,
        v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);
