using Microsoft.Extensions.Configuration;

namespace RepositoryUpdate.Services;

/// <summary>
///     Whether this service may run fixup scripts at all (<c>Bot:FixupScripts:Enabled</c>, environment variable
///     <c>OCTO_BOT__FIXUPSCRIPTS__ENABLED</c>).
/// </summary>
/// <remarks>
///     A fixup script is a MongoDB shell script stored in a tenant's <c>System.Bot/Fixup</c> entities and run with the
///     database account of this service. The switch fails closed: only the exact value <c>true</c> (any casing) turns
///     it on; a missing key, an empty value or anything else (<c>1</c>, <c>yes</c>, a typo) leaves it off. While it is
///     off, the run-fixup-scripts route refuses and a queued fixup job runs no script. See
///     <c>docs/system-bot-ck-model.md</c>.
/// </remarks>
public interface IFixupScriptsSwitch
{
    /// <summary>
    ///     <c>true</c> only when the configuration value is exactly <c>true</c> (any casing).
    /// </summary>
    bool IsEnabled { get; }
}

/// <summary>
///     Reads <see cref="IFixupScriptsSwitch" /> from the configuration on every call, so a changed value counts at once.
/// </summary>
public sealed class FixupScriptsSwitch(IConfiguration configuration) : IFixupScriptsSwitch
{
    /// <summary>
    ///     Configuration key of the switch.
    /// </summary>
    public const string ConfigurationKey = "Bot:FixupScripts:Enabled";

    /// <inheritdoc />
    public bool IsEnabled => IsEnabledValue(configuration[ConfigurationKey]);

    /// <summary>
    ///     The fail-closed reading of a raw configuration value: <c>true</c> only for exactly <c>true</c> (any casing,
    ///     surrounding white space ignored).
    /// </summary>
    public static bool IsEnabledValue(string? value)
    {
        return string.Equals(value?.Trim(), bool.TrueString, StringComparison.OrdinalIgnoreCase);
    }
}
