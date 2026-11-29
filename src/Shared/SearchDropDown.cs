using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;

namespace TbkReport.SharedViews;

/// <summary>
/// A search field above a drop-down list: while the user types in the field, the list opens by itself and shows what
/// was found, and the cursor stays in the field so typing can go on. An empty search closes the list. The open list is
/// as wide as its field, so its width does not change while long and short names scroll by.
/// </summary>
/// <remarks>
/// Screen behaviour, so it needs Avalonia and cannot live in Core (which has no UI references). This one file is
/// linked into both applications (Windows and Android project files) instead of keeping a copy in each.
/// </remarks>
internal static class SearchDropDown
{
    public static void Attach(TextBox search, ComboBox list)
    {
        KeepFieldWidth(list);
        search.TextChanged += (_, _) =>
        {
            // Only typing opens the list; text set by the program (a cleared form) does not.
            if (!search.IsKeyboardFocusWithin) return;
            // After the view model has narrowed the list for the new text.
            Dispatcher.UIThread.Post(() =>
            {
                var open = !string.IsNullOrWhiteSpace(search.Text) && list.ItemCount > 0;
                if (list.IsDropDownOpen == open) return;
                list.IsDropDownOpen = open;
                // Opening the list moves the focus into it, and closing it (the search was erased, or found nothing)
                // focuses the ComboBox itself: give the focus back so typing and erasing go on in the search (and on
                // Android the on-screen keyboard stays open).
                ReturnFocus(search);
                Dispatcher.UIThread.Post(() => ReturnFocus(search), DispatcherPriority.Input);
            }, DispatcherPriority.Background);
        };
    }

    private static void ReturnFocus(TextBox search)
    {
        if (!search.IsKeyboardFocusWithin) search.Focus();
        search.CaretIndex = search.Text?.Length ?? 0;
    }

    /// <summary>
    /// The list's popup («PART_Popup» of the ComboBox template) otherwise sizes to the widest name shown, and the
    /// virtualised list measures only the names on screen, so its width jumped while scrolling.
    /// </summary>
    private static void KeepFieldWidth(ComboBox list)
    {
        Popup? popup = null;
        list.TemplateApplied += (_, e) =>
        {
            popup = e.NameScope.Find<Popup>("PART_Popup");
            if (popup is not null) popup.Width = list.Bounds.Width;
        };
        list.PropertyChanged += (_, args) =>
        {
            if (args.Property == Visual.BoundsProperty && popup is not null) popup.Width = list.Bounds.Width;
        };
    }
}
