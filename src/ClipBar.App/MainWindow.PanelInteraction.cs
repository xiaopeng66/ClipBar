using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using ClipBar.App.Localization;
using ClipBar.App.Platform;
using Wpf.Ui.Controls;

namespace ClipBar.App;

public partial class MainWindow
{
    private static readonly DependencyPropertyKey KeepPanelFrameActivePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(KeepPanelFrameActive), typeof(bool), typeof(MainWindow), new PropertyMetadata(false));

    public static readonly DependencyProperty KeepPanelFrameActiveProperty = KeepPanelFrameActivePropertyKey.DependencyProperty;
    public bool KeepPanelFrameActive => (bool)GetValue(KeepPanelFrameActiveProperty);

    private bool _deactivatedWhileSuppressed;
    private bool _outsideClickDuringSuppression;
    private long _dismissCheckGeneration;
    // A menu can reject delayed activation without closing "outside". Retain that separate
    // intent through nested scopes until this generation's pending cleanup actually runs.
    private long _preventOwnerActivationGeneration;
    private PanelInteractionEnvironment? _panelInteractionEnvironment;
    private bool AutoHideSuppressed => _panelSession.AutoHideSuppressed;

    private PanelInteractionEnvironment InteractionEnvironment => _panelInteractionEnvironment ??= new(
        () => IsVisible,
        ReadCursorIsOverPanel,
        () =>
        {
            var foreground = NativeMethods.GetForegroundWindow();
            return foreground != IntPtr.Zero && PidOf(foreground) == SelfProcessId;
        },
        ForceForeground,
        callback => Dispatcher.BeginInvoke(callback, DispatcherPriority.Input),
        reason => RequestPanelHide(reason));

    private IDisposable SuppressAutoHide(bool restoreOwnerFocus = true)
        => new AutoHideScope(this, _panelSession.Generation, _panelSession.SuspendTracking(), restoreOwnerFocus);

    /// <summary>The floating panel pauses target observation but does not keep this frame active.</summary>
    public IDisposable SuppressAutoHideForFloating() => SuppressAutoHide();

    public IDisposable SuppressAutoHideForOwnedInteraction()
    {
        var scope = new AutoHideScope(this, _panelSession.Generation, _panelSession.SuspendTracking(ownedInteraction: true));
        SyncOwnedFrame();
        return scope;
    }

    private void SyncOwnedFrame(bool? foregroundBelongsToSelf = null)
    {
        if (PanelFrame is null) return;

        var keepActive = IsCurrentPanelSession(_panelSession.Generation) && _panelSession.HasOwnedInteraction
            && (foregroundBelongsToSelf ?? (IsActive || InteractionEnvironment.ForegroundBelongsToSelf()));
        SetValue(KeepPanelFrameActivePropertyKey, keepActive);
    }

    private sealed class AutoHideScope(MainWindow owner, long generation, IDisposable trackingScope,
        bool restoreOwnerFocus = true) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            trackingScope.Dispose();
            if (!owner.IsCurrentPanelSession(generation)) return;

            owner.SyncOwnedFrame();
            var dismissPending = owner._deactivatedWhileSuppressed || owner._outsideClickDuringSuppression;
            // A paste handoff may dismiss the old panel, but its cleanup never takes focus back.
            if (!restoreOwnerFocus && dismissPending)
            {
                owner._preventOwnerActivationGeneration = generation;
            }
            if (!owner.AutoHideSuppressed && (dismissPending || owner._preventOwnerActivationGeneration == generation))
            {
                owner.ScheduleDismissAfterSuppression(generation);
            }
        }
    }

    private void ScheduleDismissAfterSuppression(long generation)
    {
        if (_dismissCheckGeneration == generation)
        {
            return;
        }

        _dismissCheckGeneration = generation;
        var showRequest = _panelShowRequestVersion;
        InteractionEnvironment.QueueInput(() =>
        {
            if (showRequest != _panelShowRequestVersion) return;
            if (_dismissCheckGeneration == generation)
            {
                _dismissCheckGeneration = 0;
            }

            if (!IsCurrentPanelSession(generation) || AutoHideSuppressed)
            {
                return;
            }

            var movedOn = _deactivatedWhileSuppressed || _outsideClickDuringSuppression;
            var preventOwnerActivation = _preventOwnerActivationGeneration == generation;
            if (preventOwnerActivation)
            {
                // Consume only after the final scope. A later ordinary action/Esc in this
                // same session must still be allowed to hand focus back normally.
                _preventOwnerActivationGeneration = 0;
            }

            _deactivatedWhileSuppressed = false;
            _outsideClickDuringSuppression = false;
            if (CursorIsOverPanel())
            {
                // The cursor is not evidence of renewed keyboard intent after Alt+Tab.
                RestoreOwnerFocusIfAllowed(generation, closedOutside: false, preventOwnerActivation);
                return;
            }

            var ours = InteractionEnvironment.ForegroundBelongsToSelf();
            if (PanelDismissPolicy.ShouldDismiss(movedOn, InteractionEnvironment.IsVisible(), _allowClose, ours, _holdOpen, IsPanelPinned))
            {
                InteractionEnvironment.HidePanel(PanelHideReason.SuppressionEnded);
            }
        });
    }

    private void RestoreOwnerFocusIfAllowed(long generation, bool closedOutside, bool preventOwnerActivation = false)
    {
        if (PanelDismissPolicy.ShouldRestoreOwnerFocus(IsPanelPinned, InteractionEnvironment.IsVisible(), _allowClose,
                IsCurrentPanelSession(generation), closedOutside,
                preventOwnerActivation || _preventOwnerActivationGeneration == generation)
            && InteractionEnvironment.ForegroundBelongsToSelf())
        {
            InteractionEnvironment.RestoreFocus();
        }
    }

    private void DismissFromOutsideClick()
    {
        if (!IsVisible || _allowClose)
        {
            return;
        }

        if (AutoHideSuppressed)
        {
            _outsideClickDuringSuppression = true;
            if (_openMenu is { IsClosingOrClosed: false } menu)
            {
                menu.CloseFromOutsideClick();
            }

            if (AutoHideSuppressed || CursorIsOverPanel())
            {
                return;
            }
        }

        RequestPanelHide(PanelHideReason.OutsideClick);
    }

    private void ClosePanelMenuWithoutActivation()
        => _openMenu?.CloseWithoutOwnerActivation();

    private IDisposable AttachMenuLifetime(TrayMenuWindow menu)
    {
        var generation = _panelSession.Generation;
        var showRequest = _panelShowRequestVersion;
        bool IsCurrent() => IsCurrentPanelShow(generation, showRequest);

        menu.PreventOwnerActivationOnClose |= IsPanelPinned;
        menu.CanActivateOwnerOnClose = () => IsCurrent() && InteractionEnvironment.ForegroundBelongsToSelf();
        if (IsPanelPinned)
        {
            // WPF's implicit owner-activation on close is also a focus steal. A pinned
            // panel does not need native ownership for a temporary topmost menu.
            menu.Owner = null;
        }

        var scope = SuppressAutoHideForOwnedInteraction();
        _openMenu = menu;
        menu.Closed += (_, _) =>
        {
            // Record before Dispose: the last scope may queue cleanup immediately. An old
            // menu must never install a veto in a replacement panel session.
            if (menu.PreventOwnerActivationOnClose && IsCurrent())
            {
                _preventOwnerActivationGeneration = generation;
            }

            if (ReferenceEquals(_openMenu, menu))
            {
                _openMenu = null;
                var anchor = _menuAnchorItem;
                _menuAnchorItem = null;
                anchor?.IsMenuAnchor = false;
            }

            scope.Dispose();
            if (!IsCurrent()) return;
            RestoreOwnerFocusIfAllowed(generation,
                closedOutside: menu.ClosedOutside && !CursorIsOverPanel(),
                preventOwnerActivation: menu.PreventOwnerActivationOnClose);
        };
        return scope;
    }

    private void QueuePanelMenuShow(TrayMenuWindow menu, Point anchor, bool aboveCursor,
        Func<bool> isRequestCurrent, string operation, Rect? buttonScreenRect = null)
    {
        bool CanShow() => isRequestCurrent()
            && (!menu.FocusFirstRowOnShow || InteractionEnvironment.ForegroundBelongsToSelf());

        menu.CanActivateOnShow = CanShow;
        var lifetime = AttachMenuLifetime(menu);
        // Let the initiating click finish, then recheck the same request at first-frame activation.
        InteractionEnvironment.QueueInput(() =>
        {
            if (menu.IsClosingOrClosed) return;
            try
            {
                if (!CanShow())
                {
                    menu.CloseWithoutOwnerActivation();
                    return;
                }

                if (buttonScreenRect is { } buttonBounds) menu.ShowForButton(buttonBounds);
                else menu.ShowAt((int)anchor.X, (int)anchor.Y, aboveCursor);
            }
            catch (Exception exception)
            {
                AppLog.Error(operation, exception);
                try { menu.CloseWithoutOwnerActivation(); }
                catch (Exception closeFailure) { AppLog.Error("Close panel menu after failed show", closeFailure); }
                finally { lifetime.Dispose(); }
            }
        });
    }

    private bool CursorIsOverPanel() => InteractionEnvironment.CursorIsOverPanel();

    private bool ReadCursorIsOverPanel()
    {
        if (!NativeMethods.GetCursorPos(out var cursor)
            || !NativeMethods.GetWindowRect(new WindowInteropHelper(this).Handle, out var rect))
        {
            return false;
        }

        return cursor.X >= rect.Left && cursor.X < rect.Right
            && cursor.Y >= rect.Top && cursor.Y < rect.Bottom;
    }

    private void NotifyOwned(string message, SymbolRegular symbol, string heading)
    {
        if (!IsVisible)
        {
            AppLog.Write($"Notify while hidden: symbol={symbol}");
            return;
        }

        var foreground = NativeMethods.GetForegroundWindow();
        var ours = foreground != IntPtr.Zero && PidOf(foreground) == SelfProcessId;
        if (PanelDismissPolicy.UseNonActivatingFeedback(IsPanelPinned, ours))
        {
            // Capture-triggered refresh failures must not activate a modal over the user's app.
            FluentMessageWindow.Toast(message, symbol, heading, owner: this);
            return;
        }

        var generation = _panelSession.Generation;
        using var scope = SuppressAutoHideForOwnedInteraction();
        try
        {
            FluentMessageWindow.Notify(this, message, symbol, heading);
        }
        finally
        {
            RestoreOwnerFocusIfAllowed(generation, closedOutside: false);
        }
    }

    private void ReportRefreshFailure(Exception exception)
    {
        AppLog.Error("Refresh history", exception);
        NotifyOwned(L.Get("Panel.RefreshFailedMessage"), SymbolRegular.Warning24, L.Get("Panel.RefreshFailedTitle"));
    }

    private void ReportMutationFailure(Exception exception)
    {
        AppLog.Error("History mutation", exception);
        NotifyOwned(L.Get("Panel.MutationFailedMessage"), SymbolRegular.Warning24, L.Get("Panel.MutationFailedTitle"));
    }
}

/// <summary>Window/native effects for the interaction lifetime; policy and scope state remain in the panel.</summary>
internal sealed record PanelInteractionEnvironment(
    Func<bool> IsVisible,
    Func<bool> CursorIsOverPanel,
    Func<bool> ForegroundBelongsToSelf,
    Action RestoreFocus,
    Action<Action> QueueInput,
    Action<PanelHideReason> HidePanel);
