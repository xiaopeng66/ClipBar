using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;

namespace ClipBar.App.Services;

/// <summary>Uses one scroll domain: the list at normal sizes, the whole body in a short work area.</summary>
public static class CollectionBodyLayout
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(CollectionBodyLayout), new PropertyMetadata(false, OnEnabledChanged));
    private static readonly ConditionalWeakTable<ScrollViewer, LayoutState> States = new();

    public static bool GetIsEnabled(DependencyObject target) => (bool)target.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject target, bool value) => target.SetValue(IsEnabledProperty, value);

    private static void OnEnabledChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not ScrollViewer body) return;
        if ((bool)args.NewValue)
        {
            States.GetValue(body, viewer => new LayoutState(viewer)).Update();
        }
        else if (States.TryGetValue(body, out var state))
        {
            state.Detach();
            States.Remove(body);
        }
    }

    private sealed class LayoutState
    {
        private readonly ScrollViewer _body;
        private FrameworkElement? _editor;
        private bool? _compact;
        private bool _updating;

        public LayoutState(ScrollViewer body)
        {
            _body = body;
            body.SizeChanged += OnSizeChanged;
            body.Loaded += OnLoaded;
        }

        private void OnSizeChanged(object sender, SizeChangedEventArgs args) => Update();
        private void OnLoaded(object sender, RoutedEventArgs args) => Update();

        public void Update()
        {
            if (_updating || _body.ActualHeight <= 0 || _body.Content is not Grid grid
                || grid.RowDefinitions.Count != 2) return;
            var list = grid.FindName("CollectionsList") as ListBox;
            var editor = grid.Children.OfType<FrameworkElement>().FirstOrDefault(element => Grid.GetRow(element) == 1);
            if (list is null || editor is null) return;
            if (!ReferenceEquals(_editor, editor))
            {
                if (_editor is not null) _editor.SizeChanged -= OnSizeChanged;
                _editor = editor;
                editor.SizeChanged += OnSizeChanged;
            }
            var compact = _body.ActualHeight < Math.Max(220, editor.DesiredSize.Height + 96);
            if (_compact == compact) return;
            _updating = true;
            try
            {
                grid.RowDefinitions[0].Height = compact ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
                list.SetCurrentValue(ScrollViewer.VerticalScrollBarVisibilityProperty,
                    compact ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
                _body.SetCurrentValue(ScrollViewer.VerticalScrollBarVisibilityProperty,
                    compact ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled);
                // The normal list owns the only 12-DIP gutter; align its sibling editor
                // with the list's content edge. In a short body the outer viewer owns
                // that gutter instead, so deduct nothing from the editor a second time.
                editor.SetCurrentValue(FrameworkElement.MarginProperty, new Thickness(0, 0, compact ? 0 : 12, 0));
                if (!compact) _body.ScrollToTop();
                _compact = compact;
            }
            finally { _updating = false; }
        }

        public void Detach()
        {
            _body.SizeChanged -= OnSizeChanged;
            _body.Loaded -= OnLoaded;
            if (_editor is not null) _editor.SizeChanged -= OnSizeChanged;
        }
    }
}
