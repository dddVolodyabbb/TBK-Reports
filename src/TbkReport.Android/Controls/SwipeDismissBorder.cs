using System;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace TbkReport.Mobile.Controls;

/// <summary>A message plate that the finger can swipe away left, right or down.</summary>
public sealed class SwipeDismissBorder : Border
{
    public static readonly StyledProperty<ICommand?> DismissCommandProperty =
        AvaloniaProperty.Register<SwipeDismissBorder, ICommand?>(nameof(DismissCommand));

    // Device-independent pixels; a shorter move returns the plate to its place.
    private const double DismissDistance = 48;
    private const double AnimationMilliseconds = 150;

    private readonly TranslateTransform translate = new();
    private IPointer? pointer;
    private Point start;
    private bool animating;

    public SwipeDismissBorder() => RenderTransform = translate;

    public ICommand? DismissCommand
    {
        get => GetValue(DismissCommandProperty);
        set => SetValue(DismissCommandProperty, value);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (animating || pointer is not null) return;
        e.Pointer.Capture(this);
        pointer = e.Pointer;
        start = Position(e);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (pointer != e.Pointer) return;
        MoveTo(Offset(e));
        e.Handled = true;
    }

    protected override async void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (pointer != e.Pointer) return;
        // Cleared before releasing the capture, so the capture-lost event is ignored.
        pointer = null;
        e.Pointer.Capture(null);
        e.Handled = true;
        var offset = Offset(e);
        MoveTo(offset);
        if (Math.Max(Math.Abs(offset.X), offset.Y) < DismissDistance)
        {
            await AnimateTo(default);
            return;
        }
        await AnimateTo(offset.X != 0
            ? new Point(Math.Sign(offset.X) * (Bounds.Width + 48), 0)
            : new Point(0, Bounds.Height + 48));
        if (DismissCommand?.CanExecute(null) == true) DismissCommand.Execute(null);
        // The hidden plate goes back to its place for the next message.
        MoveTo(default);
    }

    protected override async void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (pointer != e.Pointer) return;
        pointer = null;
        await AnimateTo(default);
    }

    // Measured against the parent: the plate itself moves with the finger.
    private Point Position(PointerEventArgs e) => e.GetPosition(Parent as Visual);

    // The plate follows the main direction of the finger; up is not a dismiss direction.
    private Point Offset(PointerEventArgs e)
    {
        var delta = Position(e) - start;
        return Math.Abs(delta.X) >= Math.Abs(delta.Y)
            ? new Point(delta.X, 0)
            : new Point(0, Math.Max(0, delta.Y));
    }

    private void MoveTo(Point offset)
    {
        translate.X = offset.X;
        translate.Y = offset.Y;
    }

    private async Task AnimateTo(Point target)
    {
        animating = true;
        try
        {
            var from = new Point(translate.X, translate.Y);
            var started = DateTime.UtcNow;
            while ((DateTime.UtcNow - started).TotalMilliseconds < AnimationMilliseconds)
            {
                var progress = (DateTime.UtcNow - started).TotalMilliseconds / AnimationMilliseconds;
                MoveTo(from + (target - from) * progress);
                await Task.Delay(16);
            }
            MoveTo(target);
        }
        finally { animating = false; }
    }
}
