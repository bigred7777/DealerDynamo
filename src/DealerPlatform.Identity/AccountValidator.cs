using System.Text;
using Microsoft.AspNetCore.Identity;

namespace DealerPlatform.Identity;

/// <summary>Refuses addresses longer than <see cref="IdentityAccount.MaxEmailBytes"/> octets, so the protected columns always fit.</summary>
public sealed class AccountValidator : IUserValidator<IdentityAccount>
{
    public const string EmailTooLongCode = "EmailTooLong";

    public Task<IdentityResult> ValidateAsync(UserManager<IdentityAccount> manager, IdentityAccount user)
    {
        ArgumentNullException.ThrowIfNull(user);
        foreach (var value in new[] { user.Email, user.UserName })
        {
            if (value is not null && Encoding.UTF8.GetByteCount(value) > IdentityAccount.MaxEmailBytes)
                return Task.FromResult(IdentityResult.Failed(new IdentityError
                {
                    Code = EmailTooLongCode,
                    Description = $"Email addresses may be at most {IdentityAccount.MaxEmailBytes} bytes long.",
                }));
        }

        return Task.FromResult(IdentityResult.Success);
    }
}
