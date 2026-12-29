using ClipBar.App.Localization;
using ClipBar.Core.Models;

namespace ClipBar.App.Services;

internal sealed record SettingsSaveResult(bool Success, string Message, Exception? Exception = null);

/// <summary>Coordinates registration, live application, side effects, and settings persistence.</summary>
internal sealed class SettingsSaveCoordinator
{
    internal static void CopyPanelGeometry(AppSettings source, AppSettings target)
    {
        target.HasPanelPosition = source.HasPanelPosition;
        target.PanelPositionInPixels = source.PanelPositionInPixels;
        target.PanelLeft = source.PanelLeft;
        target.PanelTop = source.PanelTop;
        target.PanelWidth = source.PanelWidth;
        target.PanelHeight = source.PanelHeight;
    }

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
        MergeBaseline = (lastSavedSettings ?? new AppSettings { Language = loadedLanguage }).Clone();
    }

    internal string LastSavedLanguage { get; private set; }

    internal AppSettings MergeBaseline { get; private set; }

    internal bool ReconcileStartup(AppSettings settings, bool? actual)
    {
        if (actual is null)
        {
            settings.StartWithWindows = false;
            MergeBaseline.StartWithWindows = false;
            return false;
        }
        if (settings.StartWithWindows == actual.Value) return false;
        settings.StartWithWindows = actual.Value;
        return true;
    }

    internal void Persist(AppSettings settings, Action<AppSettings> save, Action? onPersisted = null)
    {
        var persisted = settings.Clone();
        var language = AppSettings.CanonicalLanguage(persisted.Language);
        save(persisted);
        LastSavedLanguage = language;
        MergeBaseline = persisted;
        onPersisted?.Invoke();
    }
}
