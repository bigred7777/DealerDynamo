using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Accounting;

/// <summary>
/// A tenant-owned accounting row kept in one set of books. Books belong to an <see cref="AccountingCompany"/>, which several
/// rooftops may share, so accounting tables are scoped by company rather than by rooftop.
/// </summary>
public abstract class CompanyEntity : TenantEntity
{
    public Guid AccountingCompanyId { get; set; }
}

public static class CompanyRelations
{
    /// <summary>(TenantId, AccountingCompanyId) → AccountingCompany (TenantId, Id).</summary>
    public static void InCompany<T>(this EntityTypeBuilder<T> b) where T : CompanyEntity
        => b.HasOne<AccountingCompany>().WithMany().HasForeignKey(x => x.AccountingCompanyId);

    /// <summary>
    /// Links a company-scoped row to a company-scoped parent through (TenantId, AccountingCompanyId, FkId) → parent's
    /// (TenantId, AccountingCompanyId, Id), so the row can never sit in other books than its parent (mirrors
    /// <see cref="RooftopRelations"/>). Nullable FKs are skipped by the constraint while null.
    /// </summary>
    public static ReferenceCollectionBuilder<TParent, TChild> BelongsToCompanyParent<TChild, TParent>(this EntityTypeBuilder<TChild> b, string fkProperty)
        where TChild : CompanyEntity where TParent : CompanyEntity
        => b.HasOne<TParent>().WithMany()
            .HasForeignKey(nameof(CompanyEntity.TenantId), nameof(CompanyEntity.AccountingCompanyId), fkProperty)
            .HasPrincipalKey(nameof(CompanyEntity.TenantId), nameof(CompanyEntity.AccountingCompanyId), nameof(Entity.Id));

    /// <summary>Declares the (TenantId, AccountingCompanyId, Id) key that company-scoped children point at.</summary>
    public static void AllowsCompanyChildren<T>(this EntityTypeBuilder<T> b) where T : CompanyEntity
        => b.HasAlternateKey(x => new { x.TenantId, x.AccountingCompanyId, x.Id }).HasName($"AK_{typeof(T).Name}_Tenant_Company_Id");
}

/// <summary>
/// Ledger tables (JournalEntry, JournalLine, AccountBalance) are written only by accounting.usp_PostJournalEntry; the EF
/// model maps them for reading, and <see cref="PlatformDbContext"/> refuses to save changes to them.
/// </summary>
public interface ILedgerRow;
