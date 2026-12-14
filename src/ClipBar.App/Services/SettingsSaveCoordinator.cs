using ClipBar.App.Localization;
using ClipBar.Core.Models;

namespace ClipBar.App.Services;

internal sealed record SettingsSaveResult(bool Success, string Message, Exception? Exception = null);

/// <summary>Coordinates registration, live application, side effects, and settings persistence.</summary>
internal sealed class SettingsSaveCoordinator
{
    public SettingsSaveResult Save(
        AppSettings candidate,
        bool currentStartupEnabled,
        Func<string, (bool Registered, string Error)> registerHotkey,
        Action<AppSettings> makeLive,
        Action<AppSettings> applyTheme,
        Func<AppSettings, bool> applyStartupEntry,
        Action<AppSettings> updateHotkey,
        Action<AppSettings> updateImagePreview,
        Action<AppSettings> applyFloatingSettings,
        Func<bool> persistSettings)
    {
        candidate.Normalize();

        var (registered, hotkeyError) = registerHotkey(candidate.Hotkey);
        if (!registered)
        {
            return new SettingsSaveResult(false, hotkeyError);
        }

        var startupChanged = candidate.StartWithWindows != currentStartupEnabled;
        var liveSettings = startupChanged
            ? candidate.Clone()
            : candidate;
        if (startupChanged)
        {
            liveSettings.StartWithWindows = currentStartupEnabled;
        }

        makeLive(liveSettings);

        try
        {
            applyTheme(candidate);
            if (startupChanged)
            {
                if (!applyStartupEntry(candidate))
                {
                    return new SettingsSaveResult(
                        false,
                        L.Get("Settings.StartupPartial"));
                }

                liveSettings.StartWithWindows = candidate.StartWithWindows;
            }

            updateHotkey(candidate);
            updateImagePreview(candidate);
            applyFloatingSettings(candidate);
        }
        catch (Exception ex)
        {
            return new SettingsSaveResult(
                false,
                L.Format("Settings.ApplyPartial", ex.Message),
                ex);
        }

        if (!persistSettings())
        {
            return new SettingsSaveResult(false, L.Get("Settings.SaveFailed"));
        }

        return new SettingsSaveResult(true, string.Empty);
    }
}

/// <summary>Successful persistence is distinct from settings that were only made live.</summary>
internal sealed class SettingsPersistenceState
{
    internal SettingsPersistenceState(string loadedLanguage, AppSettings? lastSavedSettings = null)
    {
        LastSavedLanguage = AppSettings.CanonicalLanguage(loadedLanguage);
        LastSavedSettings = (lastSavedSettings ?? new AppSettings { Language = loadedLanguage }).Clone();
    }

    internal string LastSavedLanguage { get; private set; }

    internal AppSettings LastSavedSettings { get; private set; }

    internal void Persist(AppSettings settings, Action<AppSettings> save, Action? onPersisted = null)
    {
        var persisted = settings.Clone();
        var language = AppSettings.CanonicalLanguage(persisted.Language);
        save(persisted);
        LastSavedLanguage = language;
        LastSavedSettings = persisted;
        onPersisted?.Invoke();
    }
}
