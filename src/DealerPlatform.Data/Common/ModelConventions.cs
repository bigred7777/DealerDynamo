using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Common;

/// <summary>
/// Model-wide rules from the plan's Global Constraints. Runs last in OnModelCreating and only inspects
/// whatever entities are registered; it never assumes a particular entity exists.
/// </summary>
public static class ModelConventions
{
    public static void Apply(ModelBuilder mb)
    {
        var entities = mb.Model.GetEntityTypes()
            .Where(e => !e.IsOwned() && e.FindPrimaryKey() is not null && typeof(Entity).IsAssignableFrom(e.ClrType))
            .ToList();

        // Pass 1: keys. Must finish before FKs are rewritten, since they target the (TenantId, Id) keys.
        foreach (var entity in entities.Where(e => e.BaseType is null))
        {
            var builder = mb.Entity(entity.ClrType);
            if (typeof(TenantEntity).IsAssignableFrom(entity.ClrType))
            {
                builder.HasKey(nameof(Entity.Id)).IsClustered(false);
                builder.HasAlternateKey(nameof(TenantEntity.TenantId), nameof(Entity.Id))
                    .HasName($"UX_{entity.GetTableName() ?? entity.ClrType.Name}_Tenant_Id")
                    .IsClustered();
            }
        }

        // Pass 2: foreign keys.
        foreach (var entity in entities)
        {
            foreach (var fk in entity.GetDeclaredForeignKeys().ToList())
            {
                RewriteToComposite(entity, fk);
                // Restrict unless the configuration explicitly asked for Cascade.
                var explicitCascade = fk.DeleteBehavior == DeleteBehavior.Cascade
                    && ((IConventionForeignKey)fk).GetDeleteBehaviorConfigurationSource() is ConfigurationSource.Explicit or ConfigurationSource.DataAnnotation;
                if (!explicitCascade)
                    fk.DeleteBehavior = DeleteBehavior.Restrict;
            }
        }

        // Pass 3: properties and filters.
        foreach (var entity in entities)
        {
            foreach (var property in entity.GetDeclaredProperties())
                ApplyPropertyDefaults(property);

            if (entity.BaseType is null && typeof(ISoftDeletable).IsAssignableFrom(entity.ClrType))
                entity.SetQueryFilter(SoftDeleteFilter(entity.ClrType));
        }
    }

    private static void RewriteToComposite(IMutableEntityType dependent, IMutableForeignKey fk)
    {
        if (fk.Properties.Count != 1
            || !typeof(TenantEntity).IsAssignableFrom(dependent.ClrType)
            || !typeof(TenantEntity).IsAssignableFrom(fk.PrincipalEntityType.ClrType)
            // Only FKs to the principal's Id are rewritten to (TenantId, Id); an FK to some other alternate key stays as configured.
            || fk.PrincipalKey.Properties is not [{ Name: nameof(Entity.Id) }])
            return;

        var tenantId = dependent.FindProperty(nameof(TenantEntity.TenantId))!;
        var principal = fk.PrincipalEntityType;
        var principalKey = principal.FindKey(
            [principal.FindProperty(nameof(TenantEntity.TenantId))!, principal.FindProperty(nameof(Entity.Id))!])!;

        var oldIndexProps = fk.Properties.ToList();
        fk.SetProperties([tenantId, fk.Properties[0]], principalKey);

        // EF auto-created a single-column index for the old FK; replace it with (TenantId, FkId).
        var stale = dependent.FindIndex(oldIndexProps);
        // An index the configuration asked for explicitly is the author's; leave it alone.
        if (stale is not null && !stale.IsUnique
            && ((IConventionIndex)stale).GetConfigurationSource() is not (ConfigurationSource.Explicit or ConfigurationSource.DataAnnotation))
            dependent.RemoveIndex(stale);
        if (dependent.FindIndex(fk.Properties) is null)
            dependent.AddIndex(fk.Properties);
    }

    private static void ApplyPropertyDefaults(IMutableProperty p)
    {
        var clr = Nullable.GetUnderlyingType(p.ClrType) ?? p.ClrType;
        var configured = p.FindAnnotation(RelationalAnnotationNames.ColumnType) is not null;

        if (p.ClrType == typeof(DateTime) && p.GetValueConverter() is null)
            p.SetValueConverter(new UtcDateTimeConverter());
        else if (p.ClrType == typeof(DateTime?) && p.GetValueConverter() is null)
            p.SetValueConverter(new NullableUtcDateTimeConverter());

        if (clr == typeof(string) && p.GetMaxLength() is null && !configured && !p.IsPrimaryKey())
            p.SetMaxLength(100);

        if (clr == typeof(decimal) && p.GetPrecision() is null && p.GetScale() is null && !configured)
        {
            p.SetPrecision(19);
            p.SetScale(4);
        }

        if (p.DeclaringType.ClrType.IsSubclassOf(typeof(Entity)) || p.DeclaringType.ClrType == typeof(Entity))
        {
            if (p.Name == nameof(Entity.RowVersion) && p.ClrType == typeof(byte[]))
            {
                p.IsConcurrencyToken = true;
                p.ValueGenerated = ValueGenerated.OnAddOrUpdate;
            }

            if (p.Name == nameof(ISoftDeletable.IsDeleted) && clr == typeof(bool)
                && typeof(ISoftDeletable).IsAssignableFrom(p.DeclaringType.ClrType))
                p.SetDefaultValue(false);

            if (p.Name is nameof(Entity.CreatedAt) or nameof(Entity.UpdatedAt) && !configured)
                p.SetColumnType("datetime2(3)");
        }
    }

    private static LambdaExpression SoftDeleteFilter(Type clrType)
    {
        var e = Expression.Parameter(clrType, "e");
        var body = Expression.Equal(Expression.Property(e, nameof(ISoftDeletable.IsDeleted)), Expression.Constant(false));
        return Expression.Lambda(body, e);
    }
}
