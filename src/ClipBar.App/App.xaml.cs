using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using ClipBar.App.Platform;
using ClipBar.App.Localization;
using ClipBar.App.Services;
using ClipBar.Core.Clipboard;
using ClipBar.Core.Models;
using ClipBar.Core.Security;
using ClipBar.Core.Settings;

namespace ClipBar.App;

public partial class App : Application
{
    private const string MutexName = @"Local\ClipBar.SingleInstance";
    private const string ShowEventName = @"Local\ClipBar.Show";

    /// <summary>
    /// Named event a script can signal to open the compact list, so an external launcher does
    /// not have to spawn a second process. Also reachable as <c>--compact</c>.
    /// </summary>
    private const string CompactEventName = @"Local\ClipBar.Compact";

    private SingleInstanceGuard? _singleInstance;
    private EventWaitHandle? _showEvent;
    private ShowSignalListener? _showListener;

    /// <summary>
    /// Separate signal for the compact list, so a launcher can show the small picker without
    /// the full panel appearing.
    /// </summary>
    private EventWaitHandle? _compactEvent;
    private ShowSignalListener? _compactListener;
    private CompactPanelWindow? _compactWindow;
    private JsonSettingsStore _settingsStore = null!;
    private AppSettings _settings = null!;
    private SettingsPersistenceState _settingsPersistence = null!;
    private RetentionPolicySnapshotV1? _retentionPolicy;
    private RetentionSettingsSaveCoordinatorV1 _retentionSettingsSaver = null!;
    private RetentionSettingsSaveRequestV1? _pendingRetentionSettingsSave;
    private SqliteClipRepository _repository = null!;
    private ClipboardMonitor _monitor = null!;
    private HotkeyService _hotkey = null!;
    private PasteService _pasteService = null!;
    private TrayService _tray = null!;
    private StartupService _startup = null!;
    private readonly UpdateService _updates = new();
    private Task<UpdateCheckResult>? _updateCheckTask;
    private bool _announcedUpdate;
    private MainWindow? _mainWindow;
    private SettingsWindow? _settingsWindow;
    private readonly SettingsRevealCoordinator _settingsReveal = new();

    /// <summary>
    /// The native floating clipboard bar (Raw Input gestures). Null while disabled, and also
    /// null when Raw Input is unavailable on this session.
    /// </summary>
    private FloatingBarCoordinator? _floatingBar;

    public App()
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        DispatcherUnhandledException += (_, e) =>
        {
            AppLog.Error("Unhandled UI exception", e.Exception);
            e.Handled = true;
        };
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Keep the tray-resident process responsive after long idle periods.
        NativeMethods.DisablePowerThrottling();

        // Data location must be settled before anything reads AppPaths (log, settings, DB):
        // --data-dir, then a portable.marker next to the exe, then %LOCALAPPDATA%\ClipBar.
        AppPaths.Initialize(ReadOption(e.Args, "--data-dir"), AppContext.BaseDirectory);
        if (!AppPaths.IsDefaultLocation)
        {
            AppLog.Write("Data directory: " + AppPaths.DataDirectory);
        }

        // Log a failed custom/portable location right away: the single-instance guard below may
        // exit this process before the deferred warning block runs, and the user would only see
        // the existing default instance wake up with no explanation (F-085).
        if (AppPaths.InitializationWarning is { } pathWarning)
        {
            AppLog.Write(pathWarning);
        }

        // A second launch only wakes the running instance; --show / --compact are what make
        // the intent explicit at the call site.
        var showOnStart = e.Args.Any(arg => string.Equals(arg, "--show", StringComparison.OrdinalIgnoreCase));
        var compactOnStart = e.Args.Any(arg => string.Equals(arg, "--compact", StringComparison.OrdinalIgnoreCase));
        var compactStartupOrigin = compactOnStart ? NativePasteEnvironment.SnapshotForeground() : default;
        // Diagnostic-only: keep the panel visible despite outside clicks/deactivation so an
        // isolated UI automation run can observe it. Never persisted and never enabled by default.
        var holdOpenOnStart = e.Args.Any(arg => string.Equals(arg, "--hold-open", StringComparison.OrdinalIgnoreCase));

        _singleInstance = SingleInstanceGuard.TryAcquire(
            MutexName + AppPaths.InstanceSuffix,
            ShowEventName + AppPaths.InstanceSuffix,
            CompactEventName + AppPaths.InstanceSuffix,
            compactOnStart);
        if (_singleInstance is null)
        {
            Shutdown();
            return;
        }

        // Create the show event and start listening before any window exists. A second launch
        // during the (async) repository init used to be lost entirely, so the user pressed the
        // hotkey, saw nothing happen, and pressed it again.
        StartShowListener();

        try
        {
            AppPaths.EnsureCreated();
            _settingsStore = new JsonSettingsStore(AppPaths.SettingsPath);
            // Normalise on load, not just on save: an older settings.json carries values the
            // current build no longer emits (e.g. ImagePreview "Thumbnail"), and the panel would
            // otherwise receive the raw string.
            var settingsLoad = _settingsStore.LoadWithMetadata();
            _settings = settingsLoad.Settings.Normalize();
            L.Initialize(_settings.Language);
            ThemeService.Apply(_settings.Theme);

            _repository = new SqliteClipRepository(AppPaths.DatabasePath);
            await _repository.InitializeAsync();

            var uninitialisedPolicy = await _repository.GetRetentionPolicyV1Async();
            var retentionSettings = _settingsStore.LoadRetentionSettingsV1(uninitialisedPolicy.StoreIdentity);
            var retentionBootstrap = await _repository.BootstrapRetentionPolicyV1Async(retentionSettings);
            PublishRetentionPolicy(retentionBootstrap.Policy);
            ApplyRetentionPolicyToSettings(retentionBootstrap.Policy);
            if (!retentionBootstrap.Policy.IsActive)
            {
                AppLog.Write("Automatic history cleanup is suspended until a retention policy is confirmed.");
            }

            _settingsPersistence = new SettingsPersistenceState(_settings.Language, _settings);
            InitializeRetentionSettingsSaver();
            InitializeMissingSettingsFile(settingsLoad.FileState);

            // A crash between writing a PNG and inserting its row leaves an unreferenced file
            // that nothing else collects; clear those out now that the history is known.
            try
            {
                var images = ImageReleaseCoordinator.For(_repository);
                var swept = await images.SweepOrphansAsync(AppPaths.ImagesDirectory);
                // Cleanup shares capture's gate and protects every live undo lease.
                await images.SweepTrashAsync(AppPaths.ImagesDirectory, TimeSpan.FromHours(1));
                if (swept > 0)
                {
                    AppLog.Write($"已清理 {swept} 个无引用的图片文件");
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("Sweep orphan images", ex);
            }

            _monitor = new ClipboardMonitor(_repository, () => _settings, OnClipCaptured,
                retentionPolicy: () => Volatile.Read(ref _retentionPolicy));
            _pasteService = new PasteService(_monitor);
            _startup = new StartupService();

            _mainWindow = new MainWindow(
                _repository,
                () => _settings,
                _pasteService,
                ShowSettings,
                NotePanelGeometry,
                holdOpenOnStart);
            _mainWindow.ViewModel.HistoryChanged += (_, _) => _settingsWindow?.RefreshHistoryCountInBackground();

            _tray = new TrayService(
                origin => ShowPanel("tray", origin),
                ShowSettings,
                () => _ = CheckForUpdatesAsync(manual: true),
                ClearAllHistory,
                ExitApp,
                () => _monitor.IsPaused,
                ToggleCapturePaused);

            StartFloatingBar();

            // G-02: a show signal can arrive while the repository init is still awaiting, before
            // the window exists; it used to vanish silently. Consume it now instead.
            if (_pendingShow is { } pendingOrigin)
            {
                _pendingShow = null;
                ShowPanel("deferred-signal", pendingOrigin);
            }

            if (_pendingCompact)
            {
                _pendingCompact = false;
                var compactOrigin = _pendingCompactOrigin;
                _pendingCompactOrigin = null;
                ShowCompact("deferred-signal", compactOrigin);
            }

            // Surface a settings file we could not read; saves remain blocked until a successful
            // reload so an in-memory fallback cannot overwrite the user's existing preferences.
            if (_settingsStore.LastLoadWarning is { } warning)
            {
                var text = warning.Kind switch
                {
                    SettingsLoadWarningKind.Corrupt => L.Format("Startup.SettingsCorrupt",
                        warning.BackupPath ?? L.Get("Common.Unknown"), warning.Details ?? string.Empty),
                    SettingsLoadWarningKind.Unreadable => L.Format("Startup.SettingsUnreadable",
                        warning.Details ?? string.Empty),
                    SettingsLoadWarningKind.LegacyPanelPinMigrated => L.Get("Startup.PinMigrationMessage"),
                    _ => warning.Details ?? L.Get("Common.UnknownError"),
                };
                AppLog.Write(text);
                _tray.ShowBalloon(L.Get(warning.Kind == SettingsLoadWarningKind.LegacyPanelPinMigrated
                    ? "Startup.PinMigration" : "Startup.SettingsLoadFailed"), text);
            }

            // A --data-dir / portable.marker directory we could not use fell back to the default;
            // tell the user instead of silently writing somewhere else.
            if (AppPaths.InitializationWarning is { } dataWarning)
            {
                AppLog.Write(dataWarning);
                _tray.ShowBalloon(L.Get("Startup.DataUnavailable"), dataWarning);
            }

            _hotkey = new HotkeyService();
            _hotkey.Pressed += () => ShowPanel("hotkey");
            RegisterConfiguredHotkey();


            // Reconcile the stored flag with the registry (a cleanup tool can remove the Run
            // entry), but only write when it actually differs: this used to rewrite
            // settings.json on every launch, so an external edit or a read-only profile made
            // startup either clobber or throw.
            // The rename orphaned the old Run value; if the user wanted autostart, rewrite it
            // under the new name with the current exe path instead of silently turning it off.
            if (_settings.StartWithWindows && !_startup.IsEnabled)
            {
                _startup.SetEnabled(true, StartupArguments);
            }

            var actualStartup = _startup.IsEnabled;
            if (_settings.StartWithWindows != actualStartup)
            {
                _settings.StartWithWindows = actualStartup;
                TrySaveSettings();
            }

            AppLog.Write("ClipBar started");

            if (_settings.AutoCheckUpdates)
            {
                // Never delay startup on the network; idle priority also keeps the first panel
                // or compact-list frame ahead of the check.
                _ = Dispatcher.BeginInvoke(
                    new Action(() => _ = CheckForUpdatesAsync(manual: false)),
                    DispatcherPriority.ApplicationIdle);
            }

            if (compactOnStart)
            {
                _ = Dispatcher.BeginInvoke(
                    new Action(() => ShowCompact("startup", compactStartupOrigin)),
                    DispatcherPriority.ApplicationIdle);
            }

            if (showOnStart)
            {
                // The panel must be visible before the first foreground hand-off, so wait for
                // the window to finish layout instead of calling ShowPanel synchronously.
                _ = Dispatcher.BeginInvoke(new Action(() => ShowPanel("startup")), DispatcherPriority.ApplicationIdle);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Startup", ex);
            FluentMessageWindow.Notify(
                null,
                L.Format("Startup.FailedMessage", ex.Message),
                Wpf.Ui.Controls.SymbolRegular.ErrorCircle24,
                L.Get("Startup.Failed"));
            Shutdown();
        }
    }

    /// <summary>Persists settings, logging (not crashing) when the file cannot be written.</summary>
    private bool TrySaveSettings()
    {
        try
        {
            _settingsPersistence.Persist(_settings, SaveMergedSettings,
                () => _settingsWindow?.RefreshLanguageRestartNotice());
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            AppLog.Error("Save settings", ex);
            _tray?.ShowBalloon(L.Get("Startup.SettingsSaveFailed"), L.Format("Startup.SettingsWriteFailed", ex.Message));
            return false;
        }
    }

    private void SaveMergedSettings(AppSettings settings)
    {
        var policy = Volatile.Read(ref _retentionPolicy)
            ?? throw new InvalidOperationException("The retention policy has not been initialized.");
        var baseline = _settingsPersistence.LastSavedSettings;
        _settingsStore.SaveMerged(baseline, settings, policy.StoreIdentity, policy.ToMirrorPolicy);
    }

    private void PublishRetentionPolicy(RetentionPolicySnapshotV1 policy)
        => Volatile.Write(ref _retentionPolicy, policy);

    private void SuspendRetentionPolicy()
    {
        if (Volatile.Read(ref _retentionPolicy) is { } policy)
            PublishRetentionPolicy(policy with { IsActive = false });
    }

    private void ApplyRetentionPolicyToSettings(RetentionPolicySnapshotV1 policy)
    {
        if (!policy.IsActive) return;
        _settings.MaxItems = policy.LastFiniteLimit;
        _settings.UnlimitedHistory = policy.Unlimited;
    }

    private void InitializeRetentionSettingsSaver()
    {
        var store = new RetentionCommitGateStoreV1(
            _repository,
            _repository,
            ImageReleaseCoordinator.For(_repository),
            PublishRetentionPolicy,
            SuspendRetentionPolicy,
            exception => AppLog.Error("Cleanup after retention settings commit", exception));
        _retentionSettingsSaver = new RetentionSettingsSaveCoordinatorV1(
            store,
            ValidateRetentionSettings,
            ConfirmRetentionChangeAsync,
            ApplyOtherSettingsAsync,
            MirrorRetentionSettingsAsync,
            RefreshAfterRetentionSettingsSaveAsync,
            TimeSpan.FromSeconds(3));
    }

    private void InitializeMissingSettingsFile(SettingsFileState loadedFileState)
    {
        if (loadedFileState != SettingsFileState.Missing
            || _settingsStore.LastLoadWarning?.Kind == SettingsLoadWarningKind.Unreadable
            || File.Exists(AppPaths.SettingsPath))
        {
            return;
        }

        try
        {
            _settingsPersistence.Persist(_settings, _settingsStore.Save,
                () => _settingsWindow?.RefreshLanguageRestartNotice());
            if (Volatile.Read(ref _retentionPolicy) is { IsActive: true } policy
                && policy.ToMirrorPolicy() is { } mirror)
            {
                _settingsPersistence.Persist(_settings, settings =>
                {
                    var baseline = _settingsPersistence.LastSavedSettings;
                    _settingsStore.SaveMerged(baseline, settings, policy.StoreIdentity, () => mirror);
                }, () => _settingsWindow?.RefreshLanguageRestartNotice());
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            AppLog.Error("Initialize settings file", exception);
        }
    }

    private string? ValidateRetentionSettings(AppSettings candidate)
    {
        candidate.Normalize();
        if (_settingsStore.LastLoadWarning?.Kind == SettingsLoadWarningKind.Unreadable
            || !File.Exists(AppPaths.SettingsPath))
        {
            return L.Get("Settings.RetentionSettingsUnavailable");
        }

        return null;
    }

    private Task<bool> ConfirmRetentionChangeAsync(RetentionPreviewV1 preview, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var message = BuildRetentionConfirmationMessage(preview);

        Window? owner = _settingsWindow is { IsVisible: true }
            ? _settingsWindow
            : _mainWindow is { IsVisible: true } ? _mainWindow : null;
        var primary = preview.DeleteCount > 0
            ? L.Get("Settings.RetentionDeleteButton")
            : L.Get("Settings.RetentionConfirmPolicyButton");
        return Task.FromResult(FluentMessageWindow.Confirm(owner, message, primary,
            L.Get("Settings.RetentionReturnButton")));
    }

    internal static string BuildRetentionConfirmationMessage(RetentionPreviewV1 preview)
    {
        var hasZeroLimitFutureCaptures = preview.Requirements
            .HasFlag(RetentionConfirmationRequirementV1.ZeroRetentionFutureCaptures);
        if (preview.DeleteCount == 0 && hasZeroLimitFutureCaptures)
            return L.Get("Settings.RetentionZeroConfirmQuestion");

        var message = L.Format("Settings.RetentionConfirmQuestion",
            preview.Counts.Total, preview.Counts.Eligible, preview.DeleteCount);
        if (hasZeroLimitFutureCaptures)
        {
            message += Environment.NewLine + Environment.NewLine
                + L.Get("Settings.RetentionZeroFutureWarning");
        }
        return message;
    }

    private Task ApplyOtherSettingsAsync(AppSettings candidate)
    {
        var result = ApplySettings(candidate, persistSettings: static () => true);
        if (result.Exception is { } exception)
            AppLog.Error("Apply settings side effects", exception);
        if (!result.Success)
            throw new InvalidOperationException(result.Message, result.Exception);
        return Task.CompletedTask;
    }

    private Task MirrorRetentionSettingsAsync(RetentionCommitReceiptV1 receipt, AppSettings settings)
    {
        var policy = Volatile.Read(ref _retentionPolicy)
            ?? throw new InvalidOperationException("The retention policy has not been initialized.");
        if (!policy.IsActive
            || !string.Equals(policy.StoreIdentity, receipt.StateVersion.StoreIdentity, StringComparison.Ordinal)
            || policy.PolicyVersion < receipt.StateVersion.PolicyVersion
            || policy.Unlimited != settings.UnlimitedHistory
            || policy.LastFiniteLimit != settings.MaxItems)
        {
            throw new InvalidDataException("The SQLite retention policy no longer matches the saved settings draft.");
        }

        _settingsPersistence.Persist(settings, persisted =>
        {
            var baseline = _settingsPersistence.LastSavedSettings;
            _settingsStore.SaveMerged(baseline, persisted, policy.StoreIdentity, policy.ToMirrorPolicy);
        }, () => _settingsWindow?.RefreshLanguageRestartNotice());
        return Task.CompletedTask;
    }

    private Task RefreshAfterRetentionSettingsSaveAsync()
    {
        _settingsWindow?.RefreshHistoryCountInBackground();
        if (_mainWindow is { IsClosed: false } panel)
            panel.ViewModel.RefreshInBackground();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Runs one update check, sharing the in-flight request between the startup check and the
    /// tray command. Manual checks always report the outcome; the automatic check only speaks up
    /// when a newer release exists.
    /// </summary>
    private async Task<UpdateCheckResult> CheckForUpdatesAsync(bool manual)
    {
        var task = _updateCheckTask;
        if (task is null)
        {
            task = _updates.CheckAsync();
            _updateCheckTask = task;
        }

        UpdateCheckResult result;
        try
        {
            result = await task;
        }
        catch (Exception ex)
        {
            AppLog.Error("Check updates", ex);
            result = new UpdateCheckResult(UpdateCheckStatus.Failed, L.Get("Common.Unknown"), Error: ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_updateCheckTask, task))
            {
                _updateCheckTask = null;
            }
        }

        AppLog.Write(
            $"Update check: {result.Status} current={result.CurrentVersion} latest={result.LatestVersion ?? "-"} error={result.Error ?? "-"}");

        switch (result.Status)
        {
            case UpdateCheckStatus.UpToDate when manual:
                FluentMessageWindow.Notify(
                    _mainWindow,
                    L.Format("Update.UpToDate", result.CurrentVersion),
                    Wpf.Ui.Controls.SymbolRegular.Checkmark24,
                    L.Get("Tray.Updates"));
                break;

            case UpdateCheckStatus.Failed when manual:
                FluentMessageWindow.Notify(
                    _mainWindow,
                    L.Format("Update.CheckFailed", result.Error ?? L.Get("Common.UnknownError")),
                    Wpf.Ui.Controls.SymbolRegular.Warning24,
                    L.Get("Tray.Updates"));
                break;

            case UpdateCheckStatus.UpdateAvailable:
                var message = L.Format("Update.AvailableMessage", result.LatestVersion ?? L.Get("Common.Unknown"), result.CurrentVersion);
                if (manual)
                {
                    _announcedUpdate = true;
                    if (FluentMessageWindow.Confirm(
                            _mainWindow,
                            message + L.Get("Update.OpenQuestion"),
                            L.Get("Update.OpenDownload"),
                            L.Get("Update.Later")))
                    {
                        OpenUpdatePage(result);
                    }
                }
                else if (!_announcedUpdate)
                {
                    _announcedUpdate = true;
                    FluentMessageWindow.Toast(
                        message,
                        Wpf.Ui.Controls.SymbolRegular.Info24,
                        L.Get("Update.Available"),
                        TimeSpan.FromSeconds(12),
                        L.Get("Update.View"),
                        () => OpenUpdatePage(result));
                }
                break;
        }

        return result;
    }

    private void OpenUpdatePage(UpdateCheckResult result)
    {
        var url = SafeUrl.Normalize(result.DownloadUrl) ?? SafeUrl.Normalize(result.ReleaseUrl);
        if (url is null)
        {
            FluentMessageWindow.Notify(
                _mainWindow,
                L.Get("Update.NoDownload"),
                Wpf.Ui.Controls.SymbolRegular.Warning24,
                L.Get("Tray.Updates"));
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Error("Open update page", ex);
            FluentMessageWindow.Notify(
                _mainWindow,
                L.Format("Update.OpenFailed", ex.Message),
                Wpf.Ui.Controls.SymbolRegular.Warning24,
                L.Get("Tray.Updates"));
        }
    }

    private void RegisterConfiguredHotkey()
    {
        if (_hotkey.Register(_settings.Hotkey, out var error))
        {
            return;
        }

        AppLog.Write("Hotkey register failed: " + error);
        const string fallback = "Ctrl+Alt+V";
        if (!string.Equals(_settings.Hotkey, fallback, StringComparison.OrdinalIgnoreCase)
            && _hotkey.Register(fallback, out _))
        {
            _settings.Hotkey = fallback;
            TrySaveSettings();
            _tray?.ShowBalloon(L.Get("Hotkey.OccupiedHeading"), L.Format("Hotkey.Fallback", fallback));
            return;
        }

        _tray?.ShowBalloon(L.Get("Hotkey.FailedHeading"), error + L.Get("Hotkey.TrayHint"));
    }

    private void StartShowListener()
    {
        _showEvent = _singleInstance?.CreateShowEvent();
        _compactEvent = _singleInstance?.CreateCompactEvent();

        // The listener owns the exit flag: an AutoReset handle never makes WaitOne return false,
        // so the old loop could only leave by hitting the ObjectDisposedException after shutdown
        // — meanwhile ExitApp's Set() woke it and queued a show on a closed window.
        if (_showEvent is not null)
        {
            _showListener = new ShowSignalListener(
                _showEvent,
                () => Dispatcher.BeginInvoke(new Action(() => ShowPanel("signal"))),
                AppLog.Error);
        }

        if (_compactEvent is not null)
        {
            _compactListener = new ShowSignalListener(
                _compactEvent,
                () =>
                {
                    // A named event transports intent only. Evidence is observed locally, not
                    // supplied/authenticated by the process that signaled it.
                    var origin = NativePasteEnvironment.SnapshotForeground();
                    Dispatcher.BeginInvoke(new Action(() => ShowCompact("signal", origin)));
                },
                AppLog.Error);
        }
    }

    /// <summary>
    /// Shows the compact clipboard list: recent rows only, click to paste. The full panel stays
    /// closed. Reached from <c>--compact</c> and the named event; the floating bar's
    /// hover-expand builds the same window directly in the coordinator.
    /// </summary>
    private void ShowCompact(string reason, PasteWindowSnapshot? requestOrigin = null)
    {
        var origin = requestOrigin ?? NativePasteEnvironment.SnapshotForeground();
        _settingsReveal.Invalidate();
        if (_repository is null || _pasteService is null)
        {
            _pendingCompact = true;
            _pendingCompactOrigin = origin;
            AppLog.Write($"Show compact ({reason}) deferred: services not ready");
            return;
        }

        try
        {
            var window = _compactWindow;
            if (window is null)
            {
                window = new CompactPanelWindow(_repository, _pasteService, () => _settings);
                window.Closed += (_, _) => CompactWindowLifetime.ClearIfCurrent(ref _compactWindow, window);
                _compactWindow = window;
            }
            _ = window.ShowAtCursorAsync(origin, beforeReveal: () =>
            {
                _settingsWindow?.Hide();
                _mainWindow?.Hide();
            });
        }
        catch (Exception ex)
        {
            AppLog.Error("Show compact", ex);
        }
    }

    private PasteWindowSnapshot? _pendingShow;
    private bool _pendingCompact;
    private PasteWindowSnapshot? _pendingCompactOrigin;

    /// <summary>Open-path tagged logging + deferred shows when the window is not ready yet (G-01/G-02).</summary>
    private void ShowPanel(string reason, PasteWindowSnapshot? requestOrigin = null)
    {
        _settingsReveal.Invalidate();
        var origin = requestOrigin ?? NativePasteEnvironment.SnapshotForeground();
        if (_mainWindow is not { } window || window.IsClosed)
        {
            _pendingShow = origin;
            AppLog.Write($"Show panel ({reason}) deferred: window not ready");
            return;
        }

        if (_settingsWindow is { IsVisible: true } settings && settings.HasUnappliedEdits)
        {
            // Hiding parks the form with its edits; without a note the user believes the window
            // is still open and the edits are lost on the next open (G-11).
            AppLog.Write("Panel shown while the settings window has unapplied edits; window hidden");
        }
        // The tray supplies its pre-close origin. Do not take a fresh target after hiding
        // settings or closing a tray menu; the panel proves this origin before revealing.
        window.ShowPanel(reason, origin, beforeReveal: () => _settingsWindow?.Hide());
    }

    /// <summary>Starts the native floating bar once the panel window (and its HWND) exists.</summary>
    private void StartFloatingBar()
    {
        if (!_settings.NativeFloatingEnabled || _floatingBar is not null || _mainWindow is not { } panel)
        {
            return;
        }

        try
        {
            // The panel is created lazily and its HWND only exists once WPF has initialized it.
            // Raw Input has to be registered against that HWND, so force it now instead of
            // silently staying off until the first manual open.
            var helper = new System.Windows.Interop.WindowInteropHelper(panel);
            if (helper.Handle == IntPtr.Zero)
            {
                helper.EnsureHandle();
            }

            var coordinator = new FloatingBarCoordinator(
                _repository,
                _pasteService,
                () => _settings,
                () => helper.Handle,
                panel.IsPointerOverSearchBox,
                panel.InsertIntoSearchBox,
                panel.SuppressAutoHideForFloating);
            if (coordinator.Start())
            {
                _floatingBar = coordinator;
            }
            else
            {
                coordinator.Dispose();
                AppLog.Write("Native floating bar unavailable; staying off");
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Start floating bar", ex);
        }
    }

    private void StopFloatingBar()
    {
        _floatingBar?.Dispose();
        _floatingBar = null;
    }

    /// <summary>Persists the panel's size/position (A5) — called from MainWindow on hide.</summary>
    private void NotePanelGeometry(double left, double top, double width, double height)
    {
        var next = _settings.Clone();
        next.HasPanelPosition = true;
        next.PanelPositionInPixels = true;
        next.PanelLeft = (int)Math.Round(left);
        next.PanelTop = (int)Math.Round(top);
        next.PanelWidth = (int)Math.Round(width);
        next.PanelHeight = (int)Math.Round(height);
        next.Normalize();

        if (next.ContentEquals(_settings))
        {
            return;
        }

        _settings = next;
        TrySaveSettings();
    }

    /// <summary>Value of <paramref name="name"/> when followed by one argument.</summary>
    private static string? ReadOption(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    /// <summary>Tray menu 暂停捕获/恢复捕获 (A2): session-scoped, not persisted.</summary>
    private void ToggleCapturePaused()
    {
        _monitor.IsPaused = !_monitor.IsPaused;
        _tray.UpdateCaptureState(_monitor.IsPaused);
        _tray.ShowBalloon(
            L.Get(_monitor.IsPaused ? "Capture.Paused" : "Capture.Resumed"),
            L.Get(_monitor.IsPaused ? "Capture.PausedMessage" : "Capture.ResumedMessage"));
        AppLog.Write(_monitor.IsPaused ? "Capture paused from tray" : "Capture resumed from tray");
    }

    private void OnClipCaptured(ClipItem item)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _settingsWindow?.RefreshHistoryCountInBackground();
            // Refresh even while the panel is hidden: the cache must be warm so the next open
            // shows the captured clip immediately instead of catching up on screen.
            if (_mainWindow is { IsClosed: false } panel)
            {
                // Guarded for the same reason as ShowPanel: a capture-triggered refresh that
                // fails must be reported, not silently skipped.
                panel.ViewModel.RefreshInBackground();
            }
        }));
    }

    private void ShowSettings()
    {
        var panel = _mainWindow;
        var generation = panel?.PanelSessionGeneration ?? 0;
        panel?.CancelPendingPanelOperations();
        _settingsWindow?.RefreshLanguageRestartNotice();
        if (_settingsWindow is { IsVisible: true })
        {
            _settingsWindow.Activate();
            return;
        }

        if (_settingsWindow is { } parked)
        {
            // A hidden window is parked, not dead: it may hold unapplied edits (opening the
            // panel hides it without closing). Re-show that instance so the user finds their
            // edits. Closing a dirty parked window here used to pop the confirm dialog while
            // the caller went on creating a replacement — an orphaned editor plus a duplicate
            // window. BuildCandidate reads the live settings, so the parked form can neither
            // fake a dirty state nor overwrite geometry that changed while it was hidden.
            _mainWindow?.CenterOverPanel(parked);
            // Reveal the settings window first, then hide the panel underneath: the settings
            // window covers the panel area, so hiding afterwards can never expose the desktop
            // (hiding first left a one-frame gap while the new window was still cloaked).
            var ticket = _settingsReveal.Begin();
            FlashFreeShow.Prepare(parked, () => _settingsReveal.TryComplete(
                ticket,
                () => ReferenceEquals(_settingsWindow, parked) && parked.IsVisible
                    && ReferenceEquals(_mainWindow, panel)
                    && (panel is null || panel.PanelSessionGeneration == generation),
                () => parked.Activate(),
                () => panel?.HidePanel(generation)));
            parked.Show();
            return;
        }

        var created = new SettingsWindow(
            () => _settings,
            SaveSettingsAsync,
            ClearAllHistory,
            OpenDataFolder,
            manageFavorites: () => _mainWindow?.OpenCollectionManager(_settingsWindow),
            persistedLanguage: () => _settingsPersistence.LastSavedLanguage,
            readHistoryCounts: token => _repository.GetRetentionCountsAsync(token));

        // Only the current window may clear the field: a hidden predecessor closed here used to
        // null out the reference to its replacement (G-11).
        created.Closed += (_, _) =>
        {
            if (ReferenceEquals(_settingsWindow, created))
            {
                _settingsReveal.Invalidate();
                _settingsWindow = null;
            }
        };
        _settingsWindow = created;
        // Hide the panel in the same frame the settings window becomes visible: hiding it when
        // settings merely activates leaves a desktop gap while the new window is still cloaked.
        _mainWindow?.CenterOverPanel(created);
        var createdTicket = _settingsReveal.Begin();
        FlashFreeShow.Prepare(created, () => _settingsReveal.TryComplete(
            createdTicket,
            () => ReferenceEquals(_settingsWindow, created) && created.IsVisible
                && ReferenceEquals(_mainWindow, panel)
                && (panel is null || panel.PanelSessionGeneration == generation),
            () => created.Activate(),
            () => panel?.HidePanel(generation)));
        created.Show();
    }

    private async Task<(bool Success, string Message)> SaveSettingsAsync(AppSettings candidate)
    {
        candidate.Normalize();
        RetentionSettingsSaveRequestV1 request;
        if (_pendingRetentionSettingsSave is { } pending)
        {
            if (!pending.Settings.ContentEquals(candidate))
                return (false, L.Get("Settings.RetentionDraftConflict"));
            request = pending;
        }
        else
        {
            request = new RetentionSettingsSaveRequestV1(
                new RetentionOperationIdV1(Guid.NewGuid()),
                candidate.Clone(),
                RetentionDraftV1.Create(candidate.UnlimitedHistory, candidate.MaxItems));
            _pendingRetentionSettingsSave = request;
        }

        var result = await _retentionSettingsSaver.SaveAsync(request);
        if (result.Status == RetentionSaveStatusV1.Succeeded)
        {
            _pendingRetentionSettingsSave = null;
            return (true, string.Empty);
        }

        if (result.Status == RetentionSaveStatusV1.NotCommitted)
        {
            _pendingRetentionSettingsSave = null;
            return (false, result.Error is null
                ? L.Get("Settings.RetentionCancelled")
                : L.Format("Settings.RetentionNotCommitted", result.Error));
        }

        if (result.Status == RetentionSaveStatusV1.Unknown)
            return (false, L.Format("Settings.RetentionRecoveryPending", result.Error ?? L.Get("Common.UnknownError")));

        if (result.Status == RetentionSaveStatusV1.DraftConflict)
            return (false, L.Get("Settings.RetentionDraftConflict"));

        return (false, L.Format("Settings.RetentionPartialFailure", result.Error ?? L.Get("Common.UnknownError")));
    }

    private SettingsSaveResult ApplySettings(AppSettings candidate, Func<bool> persistSettings)
    {
        var result = new SettingsSaveCoordinator().Save(
            candidate,
            currentStartupEnabled: _settings.StartWithWindows,
            registerHotkey: hotkey =>
            {
                var registered = _hotkey.Register(hotkey, out var error);
                return (registered, error);
            },
            makeLive: settings =>
            {
                var pasteOnClickChanged = _settings.PasteOnClick != settings.PasteOnClick;
                _settings = settings;
                if (pasteOnClickChanged) _mainWindow?.RefreshPanelActivationStyle();
            },
            applyTheme: settings => ThemeService.Apply(settings.Theme),
            applyStartupEntry: settings =>
            {
                var enabled = _startup.SetEnabled(settings.StartWithWindows, StartupArguments);
                if (!enabled)
                {
                    // The registry write can fail (policy/ACL); the next launch reconciles, but say
                    // so instead of letting settings.json and the registry silently disagree (G-23).
                    AppLog.Write("Failed to update the startup entry; settings may disagree with the registry");
                }
                return enabled;
            },
            updateHotkey: settings => _mainWindow?.ViewModel.UpdateHotkey(settings.Hotkey),
            updateImagePreview: settings =>
            {
                // The panel reads the image preview mode through a dependency property so the
                // per-item size bindings re-run; a plain field would leave the old sizing until
                // the next restart.
                if (_mainWindow is { } panel)
                {
                    panel.ImagePreviewMode = settings.ImagePreview;
                    panel.ViewModel.SetImagePreviewMode(settings.ImagePreview);
                }
            },
            applyFloatingSettings: settings =>
            {
                // The floating bar is a global input listener: only run it while the user asked for
                // it, and pick up new timings immediately after saving.
                if (settings.NativeFloatingEnabled)
                {
                    StartFloatingBar();
                    _floatingBar?.ApplySettings();
                }
                else
                {
                    StopFloatingBar();
                }
            },
            persistSettings: persistSettings);
        return result;
    }

    /// <summary>
    /// Arguments the autostart Run entry must carry: a <c>--data-dir</c> profile has to
    /// relaunch against the same profile, not the default store (U-01).
    /// </summary>
    private static string? StartupArguments => AppPaths.IsDefaultLocation
        ? null
        : StartupService.BuildDataDirectoryArguments(AppPaths.DataDirectory);

    private async void ClearAllHistory()
    {
        Window? owner = _settingsWindow is { IsVisible: true }
            ? _settingsWindow
            : _mainWindow is { IsVisible: true } ? _mainWindow : null;

        if (!FluentMessageWindow.ConfirmClearHistory(
                owner,
                L.Get("Data.ClearQuestion"),
                primary: L.Get("Data.Clear"),
                secondary: L.Get("Common.Cancel")))
        {
            return;
        }

        try
        {
            await ClearConfirmedHistoryAsync(ClearHistoryCoreAsync,
                () => _settingsWindow is { IsVisible: true } settings ? settings : null,
                (title, text) => _tray?.ShowBalloon(title, text), AppLog.Error);
        }
        finally { _settingsWindow?.RefreshHistoryCountInBackground(); }
    }

    private async Task ClearHistoryCoreAsync()
    {
        if (_mainWindow is { } panel)
        {
            // The view model clears its pending undo only after SQLite commits. On failure
            // both the row-level undo and its image remain available for retry.
            await panel.ViewModel.ClearAllAsync();
        }
        else
        {
            IReadOnlyList<string> images;
            await ImageReferenceMutationGate.Semaphore.WaitAsync();
            try { images = await _repository.ClearAsync(includePinned: true); }
            finally { ImageReferenceMutationGate.Semaphore.Release(); }
            await ImageReleaseCoordinator.For(_repository).ReleaseUnreferencedAsync(images);
        }
    }

    internal static async Task ClearConfirmedHistoryAsync(Func<Task> clear, Func<SettingsWindow?> visibleSettings,
        Action<string, string> showBalloon, Action<string, Exception> logError)
    {
        const string errorKey = "Data.ClearFailedMessage";
        // Retire only the previous attempt's error, before an await can change the owner.
        visibleSettings()?.DismissDataError(errorKey);
        try { await clear(); }
        catch (Exception ex)
        {
            logError("Clear all history", ex);
            // The original owner may have been parked or closed while the repository was busy.
            if (visibleSettings() is { } settings) settings.ShowDataError(errorKey);
            else showBalloon(L.Get("Data.ClearFailed"), L.Get(errorKey));
        }
    }

    private void OpenDataFolder() => TryOpenDataFolder(_settingsWindow, () =>
        Process.Start(new ProcessStartInfo("explorer.exe", AppPaths.DataDirectory)
        {
            UseShellExecute = true,
        }), AppLog.Error);

    internal static void TryOpenDataFolder(SettingsWindow? owner, Action launch, Action<string, Exception> logError)
    {
        const string errorKey = "Data.OpenFolderFailedMessage";
        owner?.DismissDataError(errorKey);
        try { launch(); }
        catch (Exception ex)
        {
            logError("Open data folder", ex);
            owner?.ShowDataError(errorKey);
        }
    }

    private void ExitApp()
    {
        _mainWindow?.PrepareForExit();
        _mainWindow?.Close();
        _tray?.Dispose();
        _monitor?.Dispose();
        _hotkey?.Dispose();

        // Stop the listener before tearing the window down: it used to be woken by its own
        // shutdown signal and queue a show against a window that was already closed.
        _floatingBar?.Dispose();
        _floatingBar = null;
        _showListener?.Dispose();
        _showListener = null;
        _compactListener?.Dispose();
        _compactListener = null;
        _compactEvent?.Dispose();
        _compactEvent = null;

        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _settingsReveal.Invalidate();
        _tray?.Dispose();
        _monitor?.Dispose();
        _hotkey?.Dispose();
        _showListener?.Dispose();
        _showListener = null;
        _showEvent = null;
        _compactListener?.Dispose();
        _compactListener = null;
        _compactEvent?.Dispose();
        _compactEvent = null;
        _floatingBar?.Dispose();
        _floatingBar = null;

        // Releasing the mutex is the guard's job: it also handles the case where shutdown runs
        // on a thread that does not own it, instead of leaking a held mutex on exit.
        _singleInstance?.Dispose();
        _singleInstance = null;

        base.OnExit(e);
    }
}
