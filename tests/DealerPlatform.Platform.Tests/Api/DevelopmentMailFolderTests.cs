using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// Plan 7 Task 11: the development-only file mail sink. Registered only in Development with <c>Account:DevelopmentMailFolder</c> set;
/// the setting refuses to start anywhere else; otherwise the logging sender stays.
/// </summary>
public sealed class DevelopmentMailFolderTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "dp-dev-mail-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private IConfiguration Config(bool withFolder) => new ConfigurationBuilder()
        .AddInMemoryCollection(withFolder ? new Dictionary<string, string?> { [DevelopmentMailFolder.SettingKey] = _folder } : [])
        .Build();

    private static IAccountEmailSender Sender(IConfiguration configuration, string environment)
    {
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ILogger<LoggingAccountEmailSender>>(NullLogger<LoggingAccountEmailSender>.Instance);
        services.AddSingleton<IAccountEmailSender, LoggingAccountEmailSender>(); // as AddAccountStore registers it
        services.AddDevelopmentMailFolder(configuration, new Env(environment));
        return services.BuildServiceProvider().GetRequiredService<IAccountEmailSender>();
    }

    [Fact]
    public async Task Registered_in_Development_with_the_setting_and_writes_one_file_per_message()
    {
        var sender = Sender(Config(withFolder: true), "Development");
        Assert.IsType<FolderAccountEmailSender>(sender);

        await sender.SendAsync(new AccountEmail(AccountEmailKind.Invite, "admin@example.com", "https://localhost/account/accept-invite?token=abc"), CancellationToken.None);

        var file = Assert.Single(Directory.GetFiles(_folder, "*.json"));
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(file));
        Assert.Equal("Invite", json.RootElement.GetProperty("kind").GetString());
        Assert.Equal("admin@example.com", json.RootElement.GetProperty("to").GetString());
        Assert.Equal("https://localhost/account/accept-invite?token=abc", json.RootElement.GetProperty("link").GetString());
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
    }

    [Fact]
    public async Task An_existing_folder_is_tightened_to_the_owner_only()
    {
        if (OperatingSystem.IsWindows())
            return;
        Directory.CreateDirectory(_folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead
            | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        await Sender(Config(withFolder: true), "Development")
            .SendAsync(new AccountEmail(AccountEmailKind.Invite, "admin@example.com", "https://localhost/account/accept-invite?token=abc"), CancellationToken.None);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_folder));
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData(StartupValidation.TestEnvironment)]
    public void Refused_outside_Development(string environment)
    {
        var e = Assert.Throws<InvalidOperationException>(() => DevelopmentMailFolder.Validate(Config(withFolder: true), new Env(environment)));
        Assert.Contains(DevelopmentMailFolder.SettingKey, e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_folder, e.Message, StringComparison.Ordinal);
        // Never registered there either, whatever validation does.
        Assert.IsType<LoggingAccountEmailSender>(Sender(Config(withFolder: true), environment));
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public void Without_the_setting_the_logging_sender_stays(string environment)
    {
        DevelopmentMailFolder.Validate(Config(withFolder: false), new Env(environment));
        Assert.IsType<LoggingAccountEmailSender>(Sender(Config(withFolder: false), environment));
        Assert.False(Directory.Exists(_folder));
    }
}
