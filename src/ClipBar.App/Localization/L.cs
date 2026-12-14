using System.Globalization;
using System.Resources;
using ClipBar.Core.Models;

namespace ClipBar.App.Localization;

/// <summary>Startup-selected UI language. Does not change business or thread cultures.</summary>
public static class L
{
    private static readonly object Gate = new();
    private static readonly ResourceManager Resources = new("ClipBar.App.Localization.Strings", typeof(L).Assembly);
    private static string _language = "zh-CN";
    private static bool _initialized;

    public static string CurrentLanguage => _language;

    /// <summary>Explicit culture for user-facing dates and numbers, never persistence or hashes.</summary>
    public static CultureInfo DisplayCulture => CultureInfo.GetCultureInfo(CurrentLanguage);

    /// <summary>Locks the UI language for this process. Saving a preference requires a restart.</summary>
    public static void Initialize(string? language)
    {
        lock (Gate)
        {
            if (_initialized)
            {
                return;
            }
            _language = AppSettings.CanonicalLanguage(language);
            _initialized = true;
        }
    }

    public static string Get(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        // Do not silently fall back from English to Chinese or return the key. An absent key is
        // a packaging/programming error, and resource-completeness tests must be able to see it.
        var culture = CurrentLanguage == "en" ? CultureInfo.GetCultureInfo("en") : CultureInfo.InvariantCulture;
        return Resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false)?.GetString(key)
            ?? throw new MissingManifestResourceException($"Missing UI resource '{key}' for '{CurrentLanguage}'.");
    }

    public static string Format(string key, params object[] arguments) =>
        string.Format(DisplayCulture, Get(key), arguments);
}
