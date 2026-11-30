using Radzen;

using PoRepoLineTracker.Client.Layout;

namespace PoRepoLineTracker.Client.Services;

/// <summary>
/// Opens the quick switcher (Ctrl/Cmd+K, or the header's search button): one dialog that jumps to any tracked
/// repository or any page. The dialog itself is <see cref="QuickSwitcherPanel"/>.
/// </summary>
public sealed class QuickSwitcherService(DialogService dialogs)
{
    private bool _open;

    public async Task OpenAsync()
    {
        if (_open) return; // a second Ctrl+K while it is showing does nothing
        _open = true;
        try
        {
            await dialogs.OpenAsync<QuickSwitcherPanel>(string.Empty, null, new DialogOptions
            {
                ShowTitle = false,
                Width = "min(560px, calc(100vw - 2rem))",
                CloseDialogOnOverlayClick = true,
                CloseDialogOnEsc = true,
                CssClass = "po-quick-switcher",
                Style = "top: 12vh; position: fixed; align-self: flex-start;",
            });
        }
        finally
        {
            _open = false;
        }
    }
}
