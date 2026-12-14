using System.Windows;
using System.Windows.Interop;

namespace ClipBar.App.Services;

internal static class SaveImageDialogOwner
{
    internal static bool? Show(bool panelPinned, Window panel, Func<Window, bool?> showDialog)
    {
        if (!panelPinned)
        {
            return showDialog(panel);
        }

        // A parameterless dialog can pick the active panel as owner and reactivate it on close.
        // Give pinned mode an explicit, unshown owner that has no relationship to the panel.
        var temporaryOwner = new Window
        {
            ShowActivated = false,
            ShowInTaskbar = false,
            Owner = null,
        };
        try
        {
            new WindowInteropHelper(temporaryOwner).EnsureHandle();
            return showDialog(temporaryOwner);
        }
        finally
        {
            temporaryOwner.Close();
        }
    }
}
