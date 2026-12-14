using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace ClipBar.App.Services;

/// <summary>Opt-in for multiline editors; retain TextBox's own PART_ContentHost and caret routing.</summary>
public static class GutterTextBoxHost
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(GutterTextBoxHost), new PropertyMetadata(false, OnChanged));
    private static readonly ConditionalWeakTable<TextBoxBase, State> States = new();

    public static bool GetIsEnabled(DependencyObject target) => (bool)target.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject target, bool value) => target.SetValue(IsEnabledProperty, value);

    private static void OnChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not TextBoxBase editor) return;
        if ((bool)args.NewValue) States.GetValue(editor, control => new State(control));
        else if (States.TryGetValue(editor, out var state))
        {
            state.Detach();
            States.Remove(editor);
        }
    }

    private sealed class State
    {
        private readonly TextBoxBase _editor;

        public State(TextBoxBase editor)
        {
            _editor = editor;
            // WPF-UI supplies an explicit DynamicResource style on PART_ContentHost.
            // A resource refresh can replace the style without replacing that host;
            // compare the effective style, never the host's identity alone.
            editor.LayoutUpdated += OnLayoutUpdated;
        }

        private void OnLayoutUpdated(object? sender, EventArgs args)
        {
            if (_editor.Template?.FindName("PART_ContentHost", _editor) is not ScrollViewer host
                || _editor.TryFindResource("AppGutterScrollViewer") is not Style style
                || ReferenceEquals(host.Style, style)) return;
            host.SetCurrentValue(FrameworkElement.StyleProperty, style);
        }

        public void Detach() => _editor.LayoutUpdated -= OnLayoutUpdated;
    }
}
