using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Common;

public static class EnumColumns
{
    /// <summary>Stores a fixed-value enum as NVARCHAR(32).</summary>
    public static PropertyBuilder<TEnum> AsStringEnum<TEnum>(this PropertyBuilder<TEnum> p) where TEnum : struct, Enum
        => p.HasConversion<string>().HasMaxLength(32);

    /// <summary>Nullable enum overload: NVARCHAR(32) NULL.</summary>
    public static PropertyBuilder<TEnum?> AsStringEnum<TEnum>(this PropertyBuilder<TEnum?> p) where TEnum : struct, Enum
        => p.HasConversion<string>().HasMaxLength(32);
}
