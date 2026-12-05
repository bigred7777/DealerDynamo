using DealerPlatform.Data.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace DealerPlatform.Data;

/// <summary>Design-time factory for `dotnet ef`. Never connects; the connection string is a placeholder.</summary>
public sealed class PlatformDbContextFactory : IDesignTimeDbContextFactory<PlatformDbContext>
{
    public PlatformDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("DEALERPLATFORM_DESIGN_CONNECTION")
            ?? "Server=localhost;Database=DealerPlatform;Integrated Security=false;TrustServerCertificate=true";
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlServer(connectionString)
            .Options;
        return new PlatformDbContext(options, new NullTenantContext());
    }
}
