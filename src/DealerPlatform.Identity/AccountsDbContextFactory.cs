using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace DealerPlatform.Identity;

/// <summary>Design-time factory for `dotnet ef`. Never connects; the connection string is a placeholder.</summary>
public sealed class AccountsDbContextFactory : IDesignTimeDbContextFactory<AccountsDbContext>
{
    public AccountsDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("DEALERPLATFORM_DESIGN_CONNECTION")
            ?? "Server=localhost;Database=DealerPlatform;Integrated Security=false;TrustServerCertificate=true";
        return new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>().UseSqlServer(connectionString).Options);
    }
}
