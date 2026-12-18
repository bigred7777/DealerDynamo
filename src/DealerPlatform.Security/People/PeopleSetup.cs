using System.Text;
using DealerPlatform.Data;
using DealerPlatform.Security.Encryption;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Security.People;

/// <summary>Registers the people core (people data encryption, Task 2) for the API and the Workers.</summary>
public static class PeopleSetup
{
    /// <summary>
    /// Registers <see cref="PeopleFingerprints"/>, <see cref="PeopleDirectory"/> and <see cref="PeopleWriter"/> as singletons (<c>TryAdd</c>),
    /// over the host's <see cref="IFieldEncryptor"/>, <see cref="IKeyEncryptionKeyProvider"/>, <c>Func&lt;Guid, PlatformDbContext&gt;</c> and
    /// <see cref="TimeProvider"/>. First checks that this runtime composes Unicode (<see cref="UnicodeNormalizationProblem"/>): a host without
    /// it (globalization-invariant mode, no ICU) refuses to start instead of computing fingerprints that disagree with every other host.
    /// </summary>
    /// <exception cref="InvalidOperationException">Unicode normalisation does not compose in this runtime.</exception>
    public static IServiceCollection AddPeopleDirectory(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (UnicodeNormalizationProblem() is { } problem)
            throw new InvalidOperationException(problem);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(sp => new PeopleFingerprints(
            sp.GetRequiredService<Func<Guid, PlatformDbContext>>(), sp.GetRequiredService<IKeyEncryptionKeyProvider>(), sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton(sp => new PeopleDirectory(
            sp.GetRequiredService<IFieldEncryptor>(), sp.GetRequiredService<PeopleFingerprints>(), sp.GetRequiredService<ILogger<PeopleDirectory>>()));
        services.TryAddSingleton(sp => new PeopleWriter(
            sp.GetRequiredService<IFieldEncryptor>(), sp.GetRequiredService<PeopleFingerprints>(), sp.GetRequiredService<PeopleDirectory>()));
        return services;
    }

    /// <summary>
    /// Why address fingerprints cannot be computed correctly in this runtime, or null when they can: <paramref name="compose"/> (by default
    /// Unicode normalisation form C) must turn a decomposed e acute into the composed one. Without ICU (globalization-invariant mode) it does
    /// not, and two spellings of one address would get two fingerprints. The message names no value.
    /// </summary>
    public static string? UnicodeNormalizationProblem(Func<string, string>? compose = null)
    {
        compose ??= s => s.Normalize(NormalizationForm.FormC);
        const string decomposed = "e\u0301";
        const string composed = "\u00E9";
        string result;
        try
        {
            result = compose(decomposed);
        }
        catch (Exception e) when (e is PlatformNotSupportedException or ArgumentException or InvalidOperationException)
        {
            result = decomposed;
        }

        return string.Equals(result, composed, StringComparison.Ordinal)
            ? null
            : "Unicode normalisation (form C) does not compose in this runtime, so people's address fingerprints would be wrong. "
              + "The host must run with ICU: globalization-invariant mode (DOTNET_SYSTEM_GLOBALIZATION_INVARIANT or InvariantGlobalization) is not supported.";
    }
}
