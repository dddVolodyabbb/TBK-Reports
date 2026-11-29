using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.GestureRecognizers;
using Avalonia.Interactivity;

namespace TbkReport.Mobile.Views;

internal sealed class KeyboardAwareScrollController
{
    private const double MinimumKeyboardSpace = 340;
    private const double KeyboardGap = 32;
    private readonly UserControl owner;
    private readonly ScrollViewer scrollViewer;
    private readonly Control? content;
    private readonly Thickness contentMargin;
    private double keyboardScrollSpace = MinimumKeyboardSpace;
    private bool hasKeyboardSpace;

    public KeyboardAwareScrollController(UserControl owner, ScrollViewer scrollViewer)
    {
        this.owner = owner;
        this.scrollViewer = scrollViewer;
        content = scrollViewer.Content as Control;
        contentMargin = content?.Margin ?? default;
        owner.Loaded += (_, _) => MainActivity.KeyboardVisibilityChanged += KeyboardVisibilityChanged;
        owner.Unloaded += (_, _) => MainActivity.KeyboardVisibilityChanged -= KeyboardVisibilityChanged;
    }

    public async void HandleGotFocus(RoutedEventArgs e)
    {
        if (e.Source is not TextBox textBox) return;
        ApplyKeyboardSpace();
        await Task.Delay(350);
        if (textBox.IsFocused)
            await SmoothScrollTo(textBox, true);
    }

    /// <summary>
    /// A spare part list with its search field above it. The page first slides smoothly so the field is at the top of
    /// the screen, and only then the list opens, with the room below it: a tap on the list is held back until the
    /// page is there; a tap on the search field brings the search field to the top (typing then opens the list right
    /// under it). The open list is as wide as its field, so long and short names do not change its width.
    /// </summary>
    public void AttachSpareList(ComboBox list, TextBox search)
    {
        Popup? popup = null;
        list.TemplateApplied += (_, e) =>
        {
            if (e.NameScope.Find<Popup>("PART_Popup") is not { } found) return;
            popup = found;
            found.Width = list.Bounds.Width;
        };
        list.PropertyChanged += (_, args) =>
        {
            if (args.Property == Visual.BoundsProperty && popup is not null) popup.Width = list.Bounds.Width;
        };
        // Tunnel: before the ComboBox itself opens the list on the same tap. A swipe of the page that started on
        // the field is not a tap and opens nothing.
        Point? pressedAt = null;
        list.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (!list.IsDropDownOpen) pressedAt = e.GetPosition(owner);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        list.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if (list.IsDropDownOpen || isOpeningList) return;
            var start = pressedAt;
            pressedAt = null;
            e.Handled = true;
            if (start is not { } from) return;
            var moved = e.GetPosition(owner) - from;
            if (Math.Abs(moved.X) > 12 || Math.Abs(moved.Y) > 12) return;
            OpenAtTop(list);
        }, RoutingStrategies.Tunnel);
        list.DropDownOpened += (_, _) =>
        {
            isListOpen = true;
            SetPageSwipe(false);
            // A swipe that reaches the list's first or last item must not pass on to the page behind it.
            if (popup?.Child is { } child)
                foreach (var viewer in child.GetSelfAndLogicalDescendants().Concat(child.GetSelfAndVisualDescendants())
                             .OfType<ScrollViewer>().Distinct())
                    viewer.IsScrollChainingEnabled = false;
        };
        list.DropDownClosed += (_, _) =>
        {
            isListOpen = false;
            SetPageSwipe(true);
        };
        search.GotFocus += async (_, _) =>
        {
            ApplyKeyboardSpace();
            await Task.Delay(100);
            if (search.IsFocused) await SmoothScrollTo(search);
        };
    }

    /// <summary>
    /// Touches in an open list travel on to the page through the list's field, so the page's own swipe recognizer
    /// could take a swipe meant for the list (the page moved, the list stayed). While a list is open the page's
    /// vertical swipe is switched off; the list keeps its own.
    /// </summary>
    private void SetPageSwipe(bool enabled)
    {
        var presenter = scrollViewer.GetVisualDescendants().OfType<ScrollContentPresenter>().FirstOrDefault();
        if (presenter is null) return;
        // The template binds the value; setting it replaces the binding, so the previous value is kept and put back
        // (ClearValue would leave the default, false, and the page would never swipe again).
        foreach (var recognizer in presenter.GestureRecognizers.OfType<ScrollGestureRecognizer>())
        {
            if (enabled)
            {
                if (savedPageSwipe.Remove(recognizer, out var previous)) recognizer.CanVerticallyScroll = previous;
            }
            else if (savedPageSwipe.TryAdd(recognizer, recognizer.CanVerticallyScroll))
                recognizer.CanVerticallyScroll = false;
        }
    }

    private readonly Dictionary<ScrollGestureRecognizer, bool> savedPageSwipe = new();

    private async void OpenAtTop(ComboBox list)
    {
        isOpeningList = true;
        isListOpen = true;
        try
        {
            // Room below the field, otherwise a field near the end of the page cannot reach the top.
            ApplyKeyboardSpace();
            var hadTextFocus = TopLevel.GetTopLevel(owner)?.FocusManager?.GetFocusedElement() is TextBox;
            // Leaving the search field closes the on-screen keyboard; wait until the screen has its full height.
            list.Focus();
            await Task.Delay(hadTextFocus ? 300 : 30);
            await SmoothScrollTo(list);
            list.IsDropDownOpen = true;
        }
        finally { isOpeningList = false; }
    }

    // While a spare list is opening or open the page must not move under it (the open list stays where it opened).
    private bool isOpeningList;
    private bool isListOpen;
    private int scrollAnimation;

    public async void HandleLostFocus()
    {
        await Task.Delay(250);
        if (isListOpen) return;
        if (TopLevel.GetTopLevel(owner)?.FocusManager?.GetFocusedElement() is TextBox) return;
        RemoveKeyboardSpace();
    }

    public async Task SmoothScrollTo(Control control, bool keepAboveKeyboard = false)
    {
        var point = control.TranslatePoint(default, scrollViewer);
        if (point is null) return;

        var start = scrollViewer.Offset.Y;
        double target;
        if (keepAboveKeyboard)
        {
            const double gap = 24;
            var visibleBottom = Math.Max(80, scrollViewer.Viewport.Height - keyboardScrollSpace - gap);
            var controlBottom = point.Value.Y + control.Bounds.Height;
            if (controlBottom > visibleBottom)
                target = start + controlBottom - visibleBottom;
            else if (point.Value.Y < gap)
                target = start + point.Value.Y - gap;
            else
                return;
        }
        else
        {
            target = start + point.Value.Y - 24;
        }

        target = Math.Clamp(target, 0, Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height));
        if (Math.Abs(target - start) < 1) return;

        // A newer slide (keyboard, focus, list) takes over instead of both moving the page at once.
        var animation = ++scrollAnimation;
        var stopwatch = Stopwatch.StartNew();
        const double duration = 260;
        while (stopwatch.Elapsed.TotalMilliseconds < duration)
        {
            if (animation != scrollAnimation) return;
            var progress = stopwatch.Elapsed.TotalMilliseconds / duration;
            var eased = 1 - Math.Pow(1 - progress, 3);
            scrollViewer.Offset = new Vector(scrollViewer.Offset.X, start + ((target - start) * eased));
            await Task.Delay(16);
        }
        if (animation != scrollAnimation) return;
        scrollViewer.Offset = new Vector(scrollViewer.Offset.X, target);
    }

    private async void KeyboardVisibilityChanged(bool isVisible, double keyboardHeight)
    {
        if (!isVisible)
        {
            if (!hasKeyboardSpace || isListOpen) return;
            RemoveKeyboardSpace();
            scrollViewer.Focus();
            return;
        }

        if (!owner.IsVisible || TopLevel.GetTopLevel(owner)?.FocusManager?.GetFocusedElement() is not TextBox textBox)
            return;
        keyboardScrollSpace = Math.Max(MinimumKeyboardSpace, keyboardHeight + KeyboardGap);
        ApplyKeyboardSpace();
        await Task.Delay(80);
        if (textBox.IsFocused) await SmoothScrollTo(textBox, true);
    }

    private void ApplyKeyboardSpace()
    {
        hasKeyboardSpace = true;
        if (content is not null)
            content.Margin = new Thickness(contentMargin.Left, contentMargin.Top, contentMargin.Right,
                contentMargin.Bottom + keyboardScrollSpace);
        else
            scrollViewer.Padding = new Thickness(0, 0, 0, keyboardScrollSpace);
    }

    private void RemoveKeyboardSpace()
    {
        hasKeyboardSpace = false;
        if (content is not null) content.Margin = contentMargin;
        else scrollViewer.Padding = default;
    }
}
