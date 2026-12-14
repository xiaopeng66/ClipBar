using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ClipBar.App.Services;

/// <summary>
/// Keeps row actions available to keyboard navigation without treating mouse-acquired
/// keyboard focus as disclosure. One tracker owns the window's routed input handlers.
/// </summary>
public static class ItemActionDisclosure
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(ItemActionDisclosure),
        new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(Window window) => (bool)window.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(Window window, bool value) => window.SetValue(IsEnabledProperty, value);

    private static readonly DependencyPropertyKey IsKeyboardDisclosureOpenPropertyKey =
        DependencyProperty.RegisterAttachedReadOnly(
            "IsKeyboardDisclosureOpen", typeof(bool), typeof(ItemActionDisclosure), new PropertyMetadata(false));

    public static readonly DependencyProperty IsKeyboardDisclosureOpenProperty =
        IsKeyboardDisclosureOpenPropertyKey.DependencyProperty;

    public static bool GetIsKeyboardDisclosureOpen(DependencyObject element)
        => (bool)element.GetValue(IsKeyboardDisclosureOpenProperty);

    private static readonly DependencyProperty TrackerProperty = DependencyProperty.RegisterAttached(
        "Tracker", typeof(WindowTracker), typeof(ItemActionDisclosure), new PropertyMetadata(null));

    private static void OnIsEnabledChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not Window window) return;

        (window.GetValue(TrackerProperty) as WindowTracker)?.Dispose();
        if ((bool)e.NewValue)
            window.SetValue(TrackerProperty, new WindowTracker(window));
    }

    private sealed class WindowTracker : IDisposable
    {
        private readonly Window _window;
        private ListBoxItem? _activeRow;
        private bool _keyboardInput;
        private bool _disposed;

        public WindowTracker(Window window)
        {
            _window = window;
            // Attach immediately, not on Loaded: input routes belong to the window, and
            // both hidden construction and subsequent show/hide cycles share this scope.
            _window.AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(OnPreviewKeyDown), true);
            _window.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(OnPreviewMouseDown), true);
            _window.AddHandler(Keyboard.GotKeyboardFocusEvent,
                new KeyboardFocusChangedEventHandler(OnKeyboardFocusChanged), true);
            _window.AddHandler(Keyboard.LostKeyboardFocusEvent,
                new KeyboardFocusChangedEventHandler(OnKeyboardFocusChanged), true);
            _window.Deactivated += OnDeactivated;
            _window.IsVisibleChanged += OnIsVisibleChanged;
            _window.Closed += OnClosed;
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            _keyboardInput = true;
            // Reveal before Tab navigation searches for its next target. The buttons stay
            // visible in layout and tab order even while their mouse targets are disabled.
            SetActiveRow(FindRow(e.OriginalSource as DependencyObject));
        }

        private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e) => Reset();

        private void OnKeyboardFocusChanged(object sender, KeyboardFocusChangedEventArgs e)
            => SetActiveRow(_keyboardInput ? FindRow(e.NewFocus as DependencyObject) : null);

        private ListBoxItem? FindRow(DependencyObject? source)
        {
            ListBoxItem? row = null;
            for (var node = source; node is not null; node = Parent(node))
            {
                if (ReferenceEquals(node, _window)) return row;
                if (row is null && node is ListBoxItem item) row = item;
            }
            return null;
        }

        private static DependencyObject? Parent(DependencyObject element)
            => (element is Visual ? VisualTreeHelper.GetParent(element) : null)
                ?? LogicalTreeHelper.GetParent(element);

        private void SetActiveRow(ListBoxItem? row)
        {
            if (ReferenceEquals(row, _activeRow)) return;
            if (_activeRow is not null)
            {
                _activeRow.DataContextChanged -= OnActiveRowDataContextChanged;
                _activeRow.Unloaded -= OnActiveRowUnloaded;
                _activeRow.SetValue(IsKeyboardDisclosureOpenPropertyKey, false);
            }

            _activeRow = row;
            if (_activeRow is not null)
            {
                _activeRow.DataContextChanged += OnActiveRowDataContextChanged;
                _activeRow.Unloaded += OnActiveRowUnloaded;
                _activeRow.SetValue(IsKeyboardDisclosureOpenPropertyKey, true);
            }
        }

        // Recycling must not transfer keyboard disclosure to a different row identity.
        private void OnActiveRowDataContextChanged(object sender, DependencyPropertyChangedEventArgs e) => Reset();

        private void OnActiveRowUnloaded(object sender, RoutedEventArgs e) => Reset();

        private void OnDeactivated(object? sender, EventArgs e) => Reset();

        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (!(bool)e.NewValue) Reset();
        }

        private void OnClosed(object? sender, EventArgs e) => Dispose();

        private void Reset()
        {
            _keyboardInput = false;
            SetActiveRow(null);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Reset();
            _window.RemoveHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(OnPreviewKeyDown));
            _window.RemoveHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(OnPreviewMouseDown));
            _window.RemoveHandler(Keyboard.GotKeyboardFocusEvent,
                new KeyboardFocusChangedEventHandler(OnKeyboardFocusChanged));
            _window.RemoveHandler(Keyboard.LostKeyboardFocusEvent,
                new KeyboardFocusChangedEventHandler(OnKeyboardFocusChanged));
            _window.Deactivated -= OnDeactivated;
            _window.IsVisibleChanged -= OnIsVisibleChanged;
            _window.Closed -= OnClosed;
            _window.ClearValue(TrackerProperty);
        }
    }
}
