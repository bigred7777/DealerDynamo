using System.Text.Json;
using DealerPlatform.Identity;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DealerPlatform.Api.Auth;

/// <summary>
/// Plan 7 Task 11: a development-only mail sink for the local end-to-end tests. When the environment is Development and
/// <c>Account:DevelopmentMailFolder</c> is set (the Aspire AppHost sets it to a git-ignored folder), account emails are written to that
/// folder, one JSON file per message, instead of going to <see cref="LoggingAccountEmailSender"/>. Anywhere else the setting refuses to
/// start (<see cref="Validate"/>), and the logging sender stays the default. Nothing here logs the link or its token.
/// </summary>
public static class DevelopmentMailFolder
{
    public const string SettingKey = "Account:DevelopmentMailFolder";

    /// <exception cref="InvalidOperationException">The setting is present outside Development.</exception>
    public static void Validate(IConfiguration configuration, IHostEnvironment environment)
    {
        if (!string.IsNullOrWhiteSpace(configuration[SettingKey]) && !environment.IsDevelopment())
            throw new InvalidOperationException(
                $"Setting '{SettingKey}' is for local development only: remove it outside the Development environment.");
    }

    /// <summary>Replaces the account email sender with <see cref="FolderAccountEmailSender"/> in Development when the setting is present.</summary>
    public static IServiceCollection AddDevelopmentMailFolder(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var folder = configuration[SettingKey];
        if (environment.IsDevelopment() && !string.IsNullOrWhiteSpace(folder))
            services.Replace(ServiceDescriptor.Singleton<IAccountEmailSender>(sp => new FolderAccountEmailSender(folder, sp.GetRequiredService<TimeProvider>())));
        return services;
    }
}

/// <summary>Writes each account email as <c>{kind, notice, to, link, createdAt}</c> (a security notice: <c>notice</c> set, <c>link</c> null) to its own file (owner read and write only where the OS supports it).</summary>
public sealed class FolderAccountEmailSender(string folder, TimeProvider time) : IAccountEmailSender
{
    public string Folder { get; } = Path.GetFullPath(folder);

    public async Task SendAsync(AccountEmail email, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(email);
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(Folder);
        else
        {
            const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(Folder, OwnerOnly);
            // An existing folder is tightened too (CreateDirectory leaves its mode alone).
            if (File.GetUnixFileMode(Folder) != OwnerOnly)
                File.SetUnixFileMode(Folder, OwnerOnly);
        }

        var now = time.GetUtcNow();
        var path = Path.Combine(Folder, $"{now:yyyyMMddTHHmmssfff}-{Guid.NewGuid():N}.json");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var stream = new FileStream(path, options);
        await JsonSerializer.SerializeAsync(stream, new { kind = email.Kind.ToString(), notice = email.Notice?.ToString(), to = email.To, link = email.Link, createdAt = now }, cancellationToken: ct);
    }
}
