using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ClipBar.App.Localization;
using ClipBar.App.Platform;
using ClipBar.App.Services;
using ClipBar.Core.Models;
using ClipBar.Core.Settings;
using Wpf.Ui.Controls;

namespace ClipBar.App;

public partial class SettingsWindow : Window
{
    private readonly Func<AppSettings> _settings;
    private readonly Func<AppSettings, Task<(bool Success, string Message)>> _save;
    private readonly Action _clear;
    private readonly Action _openData;
    private readonly Action? _manageFavorites;
    private readonly Action<Window, string> _languageRestartNotice;
    private readonly Func<string> _persistedLanguage;
    private string _lastSavedLanguage = L.CurrentLanguage;
    private readonly double _normalMinWidth;
    private readonly double _normalMinHeight;
    private double _preferredWidth;
    private double _preferredHeight;
    private readonly Func<CancellationToken, Task<RetentionCountsV1>>? _readHistoryCounts;
    private CancellationTokenSource? _historyCountCancellation;
    private bool _historyCountActive;
    private bool _historyCountClosed;
    private bool _historyCountRunning;
    private bool _historyCountPending;
    private long _historyCountGeneration;
    private long _lastValidMaxItems = 500;

    /// <summary>
    /// The settings as they are currently live in the app. The 应用 button is filled exactly while
    /// the form differs from this, so it doubles as the "you have unapplied edits" indicator.
    /// </summary>
    private AppSettings _applied;
    private bool _hasUnsavedSettings;
    private bool _saveInProgress;
    private bool _imeCompositionActive;

    public SettingsWindow(
        Func<AppSettings> settings,
        Func<AppSettings, (bool Success, string Message)> save,
        Action clear,
        Action openData,
        Action? manageFavorites = null,
        Action<Window, string>? languageRestartNotice = null,
        Func<string>? persistedLanguage = null,
        Func<CancellationToken, Task<RetentionCountsV1>>? readHistoryCounts = null)
        : this(settings, WrapSave(save), clear, openData, manageFavorites,
            languageRestartNotice, persistedLanguage, readHistoryCounts)
    {
    }

    public SettingsWindow(
        Func<AppSettings> settings,
        Func<AppSettings, Task<(bool Success, string Message)>> save,
        Action clear,
        Action openData,
        Action? manageFavorites = null,
        Action<Window, string>? languageRestartNotice = null,
        Func<string>? persistedLanguage = null,
        Func<CancellationToken, Task<RetentionCountsV1>>? readHistoryCounts = null)
    {
        InitializeComponent();
        TextCompositionManager.AddPreviewTextInputStartHandler(this, (_, _) => _imeCompositionActive = true);
        TextCompositionManager.AddPreviewTextInputUpdateHandler(this,
            (_, e) => _imeCompositionActive = e.TextComposition.CompositionText.Length > 0);
        TextCompositionManager.AddPreviewTextInputHandler(this, (_, _) => _imeCompositionActive = false);
        LostKeyboardFocus += (_, _) => _imeCompositionActive = false;
        ConfigureDropDownTemplates();
        _normalMinWidth = MinWidth;
        _normalMinHeight = MinHeight;
        _preferredWidth = Width;
        _preferredHeight = Height;
        // White-edge fix: without a pinned DWM border colour this window carries the system
        // frame's default (light, state-dependent) border — the same edge the tray menu showed
        // over the taskbar. The panel has pinned this colour since its own fix.
        FrameBorder.Pin(this);
        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            NativeMethods.SetRoundCorners(hwnd);

            // The window stays resizable without a native caption: WindowChrome supplies the
            // resize border while CaptionHeight=0 keeps any title-bar hit-test area away.
            System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome
            {
                CaptionHeight = 0,
                ResizeBorderThickness = new Thickness(6),
                GlassFrameThickness = new Thickness(0),
                UseAeroCaptionButtons = false,
            });
        };
        _settings = settings;
        _save = save;
        _clear = clear;
        _openData = openData;
        _manageFavorites = manageFavorites;
        _languageRestartNotice = languageRestartNotice ?? ((owner, message) => FluentMessageWindow.Notify(owner, message));
        _persistedLanguage = persistedLanguage ?? (() => _lastSavedLanguage);
        _readHistoryCounts = readHistoryCounts;
        SetHistoryCountText(L.Get("Settings.MaxItemsUnknownCount"));
        IsVisibleChanged += (_, _) => SetHistoryCountActive(IsVisible);
        Activated += (_, _) => RefreshHistoryCountInBackground();
        Closed += (_, _) =>
        {
            SetHistoryCountActive(false);
            _historyCountClosed = true;
        };
        ManageFavoritesButton.IsEnabled = manageFavorites is not null;

        FillForm(settings().Clone().Normalize());

        // Seeded after the form is filled and before the handlers are attached, so the initial
        // population does not count as an edit.
        _applied = Normalize(settings().Clone());
        WatchForEdits();
        UpdateApplyButton();
        RefreshLanguageRestartNotice();
    }

    private static Func<AppSettings, Task<(bool Success, string Message)>> WrapSave(
        Func<AppSettings, (bool Success, string Message)> save)
    {
        ArgumentNullException.ThrowIfNull(save);
        return candidate => Task.FromResult(save(candidate));
    }

    internal void SetHistoryCountActive(bool active)
    {
        if (_historyCountClosed || _historyCountActive == active) return;
        _historyCountActive = active;
        _historyCountGeneration++;
        _historyCountPending = false;
        _historyCountCancellation?.Cancel();
        if (!active) return;
        SetHistoryCountText(L.Get(_readHistoryCounts is null
            ? "Settings.MaxItemsUnknownCount" : "Settings.MaxItemsLoadingCount"));
        RefreshHistoryCountInBackground();
    }

    internal void RefreshHistoryCountInBackground()
    {
        if (!_historyCountActive || _historyCountClosed || _readHistoryCounts is null) return;
        _historyCountPending = true;
        if (!_historyCountRunning) _ = RefreshHistoryCountsAsync();
    }

    private async Task RefreshHistoryCountsAsync()
    {
        _historyCountRunning = true;
        try
        {
            while (_historyCountPending && _historyCountActive && !_historyCountClosed)
            {
                _historyCountPending = false;
                var generation = _historyCountGeneration;
                using var cancellation = new CancellationTokenSource();
                _historyCountCancellation = cancellation;
                try
                {
                    // SQLite's async calls can finish synchronously; never put this work on the UI thread.
                    var counts = await Task.Run(() => _readHistoryCounts!(cancellation.Token), cancellation.Token)
                        .ConfigureAwait(true);
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (counts is null || counts.Total < 0 || counts.Protected < 0 || counts.Protected > counts.Total
                        || counts.Eligible != counts.Total - counts.Protected)
                        throw new InvalidOperationException("History statistics are inconsistent.");
                    if (IsCurrent()) SetHistoryCountText(L.Format("Settings.MaxItemsWithCount", counts.Total));
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                catch (Exception)
                {
                    if (IsCurrent()) SetHistoryCountText(L.Get("Settings.MaxItemsUnknownCount"));
                }
                finally
                {
                    _historyCountCancellation = null;
                }

                bool IsCurrent() => _historyCountActive && !_historyCountClosed && generation == _historyCountGeneration;
            }
        }
        finally { _historyCountRunning = false; }
    }

    private void SetHistoryCountText(string text)
    {
        var generation = _historyCountGeneration;
        MaxItemsLabel.Text = text;
        if (!_historyCountClosed && generation == _historyCountGeneration)
            System.Windows.Automation.AutomationProperties.SetHelpText(MaxItemsBox, text);
    }

    private long _backupDetailsTransition;

    private void BackupDetails_ExpansionChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Expander expander) return;
        expander.ApplyTemplate();
        if (expander.Template.FindName("BackupDetailsReveal", expander) is not Border reveal) return;
        var version = ++_backupDetailsTransition;
        var expanded = expander.IsExpanded;
        var from = reveal.ActualHeight;
        reveal.BeginAnimation(FrameworkElement.MaxHeightProperty, null);
        reveal.Visibility = Visibility.Visible;
        reveal.MaxHeight = double.PositiveInfinity;
        reveal.UpdateLayout();
        var target = expanded && reveal.Child is FrameworkElement body ? body.DesiredSize.Height : 0;

        void Settle()
        {
            if (version != _backupDetailsTransition) return;
            reveal.BeginAnimation(FrameworkElement.MaxHeightProperty, null);
            reveal.MaxHeight = expanded ? double.PositiveInfinity : 0;
            reveal.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        }

        // No visual transition is needed before a presentation source exists. Respect the
        // system's accessibility preferences instead of animating text in those modes.
        if (!SystemParameters.ClientAreaAnimation || SystemParameters.HighContrast
            || PresentationSource.FromVisual(expander) is null)
        {
            Settle();
            return;
        }

        reveal.MaxHeight = target;
        var animation = new System.Windows.Media.Animation.DoubleAnimation(from, target,
            TimeSpan.FromMilliseconds(150))
        {
            FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop,
        };
        animation.Completed += (_, _) => Settle();
        reveal.BeginAnimation(FrameworkElement.MaxHeightProperty, animation);
    }

    private void ConfigureDropDownTemplates()
    {
        // Standalone dialogs can be constructed without the application's WPF-UI dictionary.
        // Only these four settings editors use the motion-free template, never global controls.
        if (TryFindResource("DefaultComboBoxStyle") is not System.Windows.Style) return;
        var resources = new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/ClipBar;component/Themes/SettingsComboBox.xaml", UriKind.Absolute),
        };
        Resources.MergedDictionaries.Add(resources);
        var style = (Style)resources["SettingsComboBoxNoOptionMotion"];
        foreach (var editor in new[] { ThemeBox, ImagePreviewBox, LanguageBox, PanelPositionBox })
            editor.Style = style;
    }

    /// <summary>Fits this session's preferred size without retaining a smaller monitor's cap.</summary>
    internal (double Width, double Height) FitToWorkArea(double workWidth, double workHeight, double scale)
    {
        if (ActualWidth > 0 && ActualHeight > 0)
        {
            (_preferredWidth, _preferredHeight) = PanelPlacement.PreferredSizeForSave(
                ActualWidth, ActualHeight, _preferredWidth, _preferredHeight, MaxWidth, MaxHeight);
        }
        PanelPlacement.ConstrainToWorkArea(this, workWidth, workHeight, scale,
            _normalMinWidth, _normalMinHeight);
        Width = _preferredWidth;
        Height = _preferredHeight;
        return PanelPlacement.FitSize(_preferredWidth, _preferredHeight, workWidth, workHeight, scale);
    }

    /// <summary>Pushes a settings snapshot onto the controls. Used by the constructor and by a
    /// confirmed discard, which must put the applied values back before the window closes.</summary>
    private void FillForm(AppSettings source)
    {
        HotkeyBox.Text = source.Hotkey;
        MaxItemsBox.Text = source.MaxItems.ToString(L.DisplayCulture);
        _lastValidMaxItems = source.MaxItems;
        UnlimitedHistoryCheck.IsChecked = source.UnlimitedHistory;
        UpdateRetentionLimitEditor();
        ThemeBox.SelectedValue = source.Theme;
        LanguageBox.SelectedValue = AppSettings.CanonicalLanguage(source.Language);
        ImagePreviewBox.SelectedValue = source.ImagePreview;
        PanelPositionBox.SelectedValue = source.PanelPositionMode;
        PasteOnClickCheck.IsChecked = source.PasteOnClick;
        BingSearchCheck.IsChecked = source.ShowBingSearch;
        NativeFloatingCheck.IsChecked = source.NativeFloatingEnabled;
        InvokeOnDragCheck.IsChecked = source.InvokeOnDrag;
        HoldDurationBox.Text = source.HoldDurationMs.ToString(L.DisplayCulture);
        OpenPanelPinnedByDefaultCheck.IsChecked = source.OpenPanelPinnedByDefault;
        StartWithWindowsCheck.IsChecked = source.StartWithWindows;
        AutoCheckUpdatesCheck.IsChecked = source.AutoCheckUpdates;
        CaptureImagesCheck.IsChecked = source.CaptureImages;
        CaptureFilesCheck.IsChecked = source.CaptureFiles;
        CaptureHtmlCheck.IsChecked = source.CaptureHtml;
        ExcludedAppsBox.Text = string.Join(Environment.NewLine, source.ExcludedApps ?? []);
        HideStatus();
    }

    /// <summary>
    /// Marks the 应用 button as dirty on any edit. Wired in code rather than XAML because the
    /// constructor fills the controls first; the initial population must not count as an edit.
    /// </summary>
    private void WatchForEdits()
    {
        HotkeyBox.TextChanged += OnFormEdited;
        MaxItemsBox.TextChanged += MaxItemsBox_TextChanged;
        UnlimitedHistoryCheck.Checked += UnlimitedHistory_Changed;
        UnlimitedHistoryCheck.Unchecked += UnlimitedHistory_Changed;
        ExcludedAppsBox.TextChanged += OnFormEdited;
        ThemeBox.SelectionChanged += OnFormEdited;
        LanguageBox.SelectionChanged += OnFormEdited;
        ImagePreviewBox.SelectionChanged += OnFormEdited;
        PanelPositionBox.SelectionChanged += OnFormEdited;
        BingSearchCheck.Checked += OnFormEdited;
        BingSearchCheck.Unchecked += OnFormEdited;
        PasteOnClickCheck.Checked += OnFormEdited;
        PasteOnClickCheck.Unchecked += OnFormEdited;
        NativeFloatingCheck.Checked += OnFormEdited;
        NativeFloatingCheck.Unchecked += OnFormEdited;
        InvokeOnDragCheck.Checked += OnFormEdited;
        InvokeOnDragCheck.Unchecked += OnFormEdited;
        HoldDurationBox.TextChanged += OnFormEdited;
        OpenPanelPinnedByDefaultCheck.Checked += OnFormEdited;
        OpenPanelPinnedByDefaultCheck.Unchecked += OnFormEdited;
        StartWithWindowsCheck.Checked += OnFormEdited;
        StartWithWindowsCheck.Unchecked += OnFormEdited;
        AutoCheckUpdatesCheck.Checked += OnFormEdited;
        AutoCheckUpdatesCheck.Unchecked += OnFormEdited;
        CaptureImagesCheck.Checked += OnFormEdited;
        CaptureImagesCheck.Unchecked += OnFormEdited;
        CaptureFilesCheck.Checked += OnFormEdited;
        CaptureFilesCheck.Unchecked += OnFormEdited;
        CaptureHtmlCheck.Checked += OnFormEdited;
        CaptureHtmlCheck.Unchecked += OnFormEdited;
    }

    private void OnFormEdited(object sender, RoutedEventArgs e) => UpdateApplyButton();

    private void MaxItemsBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (TryReadLong(MaxItemsBox.Text, out var value) && value >= 0)
            _lastValidMaxItems = value;
        UpdateApplyButton();
    }

    private void UnlimitedHistory_Changed(object sender, RoutedEventArgs e)
    {
        if (UnlimitedHistoryCheck.IsChecked == true)
        {
            if (TryReadLong(MaxItemsBox.Text, out var value) && value >= 0)
                _lastValidMaxItems = value;
        }
        else
        {
            MaxItemsBox.Text = _lastValidMaxItems.ToString(L.DisplayCulture);
        }

        UpdateRetentionLimitEditor();
        UpdateApplyButton();
    }

    private void UpdateRetentionLimitEditor()
        => MaxItemsBox.IsEnabled = UnlimitedHistoryCheck.IsChecked != true;

    /// <summary>
    /// Filled accent while there are unapplied edits, plain outline otherwise — the same look as
    /// the 保存 button, so the two read as "primary action available".
    /// </summary>
    private void UpdateApplyButton()
    {
        var dirty = !SameAs(BuildCandidate(), _applied);
        ApplyButton.Appearance = dirty ? ControlAppearance.Primary : ControlAppearance.Secondary;
        // Only one accent button at a time (D-A-02): while the form holds unapplied edits the
        // immediate action is 应用; with a clean form 保存 is the primary.
        SaveButton.Appearance = dirty ? ControlAppearance.Secondary : ControlAppearance.Primary;
    }

    /// <summary>Esc cancels the window like 取消; a dirty form asks before discarding (D-C-02).</summary>
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            // While the user is typing a shortcut, Escape means "abandon this shortcut", not
            // "close the whole settings window" (F-007). Restore the applied value; the next
            // Escape then closes as usual.
            if (HotkeyBox.IsKeyboardFocusWithin && !string.Equals(HotkeyBox.Text, _applied.Hotkey, StringComparison.Ordinal))
            {
                HotkeyBox.Text = _applied.Hotkey;
                HotkeyBox.SelectAll();
                e.Handled = true;
                return;
            }

            Close();
            e.Handled = true;
            return;
        }

        base.OnPreviewKeyDown(e);
    }

    /// <summary>Custom title row: the FluentWindow caption is gone with the template.</summary>
    private void TitleDrag_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        => CollectionDialogChrome.TryDrag(this, e);

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_saveInProgress)
        {
            e.Cancel = true;
            ShowStatus(L.Get("Settings.SaveInProgress"));
            return;
        }
        if (e.Cancel || PendingCloseMessage is not { } message)
        {
            return;
        }

        var close = FluentMessageWindow.Confirm(
            this,
            message,
            primary: L.Get("Common.Close"),
            secondary: L.Get("Common.ContinueEditing"));
        if (!close)
        {
            e.Cancel = true;
            return;
        }

        // Confirmed discard: put the applied values back on the form. The window is about to
        // close, but App.ShowSettings re-shows a parked instance as-is, so the discarded edits
        // must not survive on screen into that next open.
        FillForm(_applied);
        UpdateApplyButton();
    }

    /// <summary>True while the form holds unapplied edits. App.ShowPanel hides this window when
    /// the panel opens, and the user should not silently lose track of pending edits (G-11).</summary>
    public bool HasUnappliedEdits => !SameAs(BuildCandidate(), _applied);

    /// <summary>True only after a successful save of a language different from this launch.</summary>
    public bool RequiresLanguageRestart { get; private set; }

    internal string? PendingCloseMessage => _hasUnsavedSettings
        ? HasUnappliedEdits
            ? L.Get("Settings.CloseUnpersistedAndUnapplied")
            : L.Get("Settings.CloseUnpersisted")
        : HasUnappliedEdits
            ? L.Get("Settings.CloseUnapplied")
            : null;

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (await TryApplyAsync())
        {
            if (RequiresLanguageRestart)
            {
                _languageRestartNotice(this, L.Get("Settings.LanguageRestartRequired"));
            }
            Close();
        }
    }

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        await TryApplyAsync();
    }

    /// <summary>
    /// Validates the form and pushes it to the app. Returns false when the window must stay
    /// open; the reason is shown above the button row instead of in a modal popup.
    /// </summary>
    private async Task<bool> TryApplyAsync()
    {
        if (_saveInProgress) return false;
        RefreshLanguageRestartNotice();
        if (!TryReadRetentionLimit(out _))
        {
            FocusValidationField(L.Get("Settings.InvalidMaxItems"), GeneralCategory, MaxItemsBox);
            return false;
        }

        if (!TryReadInteger(HoldDurationBox.Text, out var holdMs) || holdMs is < 200 or > 2000)
        {
            FocusValidationField(L.Get("Settings.InvalidHoldDuration"), PanelFloatingCategory, HoldDurationBox);
            return false;
        }

        var candidate = Normalize(BuildCandidate()!);
        if (!HotkeyService.TryParse(candidate.Hotkey, out _, out _, out var shortcutError))
        {
            FocusValidationField(shortcutError, GeneralCategory, HotkeyBox);
            return false;
        }
        _saveInProgress = true;
        SaveButton.IsEnabled = false;
        ApplyButton.IsEnabled = false;
        (bool Success, string Message) result;
        try
        {
            result = await _save(candidate);
        }
        finally
        {
            _saveInProgress = false;
            SaveButton.IsEnabled = true;
            ApplyButton.IsEnabled = true;
        }

        if (result.Success) _lastSavedLanguage = candidate.Language;
        RefreshLanguageRestartNotice();
        if (!result.Success)
        {
            // Partial live application is not evidence that the language reached disk.
            var live = Normalize(_settings().Clone());
            _hasUnsavedSettings |= !SameAs(live, _applied);
            _applied = live;
            UpdateApplyButton();
            ShowStatus(result.Message);
            return false;
        }

        _applied = candidate;
        _hasUnsavedSettings = false;
        HideStatus();
        UpdateApplyButton();
        return true;
    }

    internal void RestorePendingSave(AppSettings pending)
    {
        FillForm(pending.Clone().Normalize());
        UpdateApplyButton();
        ShowStatus(L.Get("Settings.RetentionResumeDraft"));
    }

    internal void DisableStartupDuringFallback()
    {
        var reason = L.Get("Startup.ProfileUnavailable");
        StartWithWindowsCheck.IsEnabled = false;
        StartWithWindowsCheck.ToolTip = reason;
        System.Windows.Controls.ToolTipService.SetShowOnDisabled(StartWithWindowsCheck, true);
        System.Windows.Automation.AutomationProperties.SetHelpText(StartWithWindowsCheck, reason);
    }

    internal void RefreshLanguageRestartNotice()
    {
        RequiresLanguageRestart = AppSettings.CanonicalLanguage(_persistedLanguage()) != L.CurrentLanguage;
        RestartText.Text = RequiresLanguageRestart ? L.Get("Settings.LanguageRestartRequired") : string.Empty;
        RestartText.Visibility = RequiresLanguageRestart ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Reads the form into an <see cref="AppSettings"/>. Invalid numeric input returns null so
    /// normalisation cannot make an invalid edit look identical to the applied value.
    /// </summary>
    private AppSettings? BuildCandidate()
    {
        if (!TryReadRetentionLimit(out var maxItems)
            || !TryReadInteger(HoldDurationBox.Text, out var holdMs) || holdMs is < 200 or > 2000)
        {
            return null;
        }

        // Start from the LIVE settings, never a bare new AppSettings: fields the form does not
        // own (panel geometry, PanelPositionInPixels, the file Version) must round-trip exactly.
        // The old rebuild dropped PanelPositionInPixels, so a freshly opened, untouched window
        // compared false against the live true and nagged "未应用的修改" on every close.
        var candidate = _settings().Clone();

        // Geometry is not a form field, and it moves under this window while it is open (the
        // panel saves on hide). Align the baseline with the live values so a stale snapshot can
        // neither fake a dirty form nor overwrite newer geometry on save.
        SettingsSaveCoordinator.CopyPanelGeometry(candidate, _applied);

        candidate.Hotkey = HotkeyBox.Text.Trim();
        candidate.MaxItems = maxItems;
        candidate.UnlimitedHistory = UnlimitedHistoryCheck.IsChecked == true;
        candidate.Theme = ThemeBox.SelectedValue as string ?? "System";
        candidate.Language = LanguageBox.SelectedValue as string ?? "zh-CN";
        candidate.ImagePreview = ImagePreviewBox.SelectedValue as string ?? "Large";
        candidate.PanelPositionMode = PanelPositionBox.SelectedValue as string ?? "MonitorCenter";
        candidate.NativeFloatingEnabled = NativeFloatingCheck.IsChecked == true;
        candidate.InvokeOnDrag = InvokeOnDragCheck.IsChecked == true;
        candidate.HoldDurationMs = holdMs;
        candidate.ShowBingSearch = BingSearchCheck.IsChecked == true;
        candidate.PasteOnClick = PasteOnClickCheck.IsChecked == true;
        candidate.OpenPanelPinnedByDefault = OpenPanelPinnedByDefaultCheck.IsChecked == true;
        candidate.StartWithWindows = StartWithWindowsCheck.IsChecked == true;
        candidate.AutoCheckUpdates = AutoCheckUpdatesCheck.IsChecked == true;
        candidate.CaptureImages = CaptureImagesCheck.IsChecked == true;
        candidate.CaptureFiles = CaptureFilesCheck.IsChecked == true;
        candidate.CaptureHtml = CaptureHtmlCheck.IsChecked == true;
        candidate.ExcludedApps = ExcludedAppsBox.Text
            .Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        return candidate;
    }

    /// <summary>
    /// Applies the same clean-up App.SaveSettings does (clamp, trim, drop blanks, de-duplicate), so
    /// a form that differs only by stray whitespace or a repeated app name does not look dirty —
    /// and does not keep the 应用 button lit after a no-op apply.
    /// </summary>
    private static AppSettings Normalize(AppSettings settings) => settings.Normalize();

    private bool TryReadRetentionLimit(out long value)
    {
        if (UnlimitedHistoryCheck.IsChecked == true)
        {
            value = _lastValidMaxItems;
            return value >= 0;
        }

        return TryReadLong(MaxItemsBox.Text, out value) && value >= 0;
    }

    private static bool TryReadInteger(string text, out int value) =>
        int.TryParse(text.Trim(), NumberStyles.Integer, L.DisplayCulture, out value);

    private static bool TryReadLong(string text, out long value) =>
        long.TryParse(text.Trim(), NumberStyles.Integer, L.DisplayCulture, out value);

    /// <summary>
    /// Field-by-field comparison of the normalised values; <see cref="AppSettings"/> has no
    /// <c>Equals</c> override, and comparing by reference would always report a difference.
    /// </summary>
    private static bool SameAs(AppSettings? left, AppSettings right) =>
        left is not null && left.ContentEquals(right);

    private void FocusValidationField(string message, System.Windows.Controls.TabItem category,
        System.Windows.Controls.TextBox field)
    {
        ShowStatus(message);
        // A tab switch would detach the current editor and interrupt its IME composition.
        if (_imeCompositionActive) return;
        SettingsCategories.SelectedItem = category;
        SettingsCategories.UpdateLayout();
        FocusManager.SetFocusedElement(this, field);
        if (IsActive && !field.IsKeyboardFocused) field.Focus();
        field.BringIntoView();
    }

    private string? _dataErrorKey;

    internal void ShowDataError(string key)
    {
        ShowStatus(L.Get(key));
        _dataErrorKey = key;
    }

    internal void DismissDataError(string key)
    {
        if (_dataErrorKey == key) HideStatus();
    }

    internal void ShowStatus(string message)
    {
        _dataErrorKey = null;
        StatusText.Text = message;
        StatusText.Visibility = Visibility.Visible;
    }

    private void HideStatus()
    {
        _dataErrorKey = null;
        StatusText.Text = string.Empty;
        StatusText.Visibility = Visibility.Collapsed;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void Clear_Click(object sender, RoutedEventArgs e) => _clear();

    private void OpenData_Click(object sender, RoutedEventArgs e) => _openData();

    private void ManageFavorites_Click(object sender, RoutedEventArgs e) => _manageFavorites?.Invoke();
}
