using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace RacingHub.App.Views;

/// <summary>E17.3 shared context-menu helpers: bounded submenus are flipped to
/// the left and shifted vertically when the default right placement would
/// leave the current monitor's working area.</summary>
internal static class ContextMenuSupport
{
    /// <summary>Pure placement decision for a submenu anchored to an item.
    /// Returns the preferred side (flip left only when right does not fit and
    /// left does) and the vertical offset needed to stay inside the work area.</summary>
    public static (PlacementMode Placement, double VerticalOffset) ComputeSubmenuPlacement(
        Rect itemBounds,
        Size popupSize,
        Rect workArea)
    {
        bool fitsRight = itemBounds.Right + popupSize.Width <= workArea.Right;
        bool fitsLeft = itemBounds.Left - popupSize.Width >= workArea.Left;
        PlacementMode placement = !fitsRight && fitsLeft
            ? PlacementMode.Left
            : PlacementMode.Right;

        double verticalOffset = 0;
        double maxTop = workArea.Bottom - popupSize.Height;
        if (itemBounds.Top > maxTop)
        {
            verticalOffset = maxTop - itemBounds.Top;
        }

        if (itemBounds.Top + verticalOffset < workArea.Top)
        {
            verticalOffset = workArea.Top - itemBounds.Top;
        }

        return (placement, verticalOffset);
    }

    public static void ScheduleSubmenuPlacement(MenuItem item)
    {
        item.Dispatcher.BeginInvoke(
            DispatcherPriority.Loaded,
            () => AdjustSubmenuPlacement(item));
    }

    public static void AdjustSubmenuPlacement(MenuItem item)
    {
        if (item.Template?.FindName("PART_Popup", item) is not Popup popup)
        {
            return;
        }

        if (PresentationSource.FromVisual(item) is not { CompositionTarget: { } target })
        {
            return;
        }

        popup.Child?.UpdateLayout();
        FrameworkElement? child = popup.Child as FrameworkElement;
        double width = child?.ActualWidth ?? 0;
        double height = child?.ActualHeight ?? 0;
        if (width <= 0 || height <= 0)
        {
            double estimatedWidth = 220;
            double estimatedHeight = Math.Min(220, Math.Max(1, item.Items.Count) * 32 + 8);
            width = width > 0 ? width : estimatedWidth;
            height = height > 0 ? height : estimatedHeight;
        }

        System.Windows.Point itemTopLeftDevice = item.PointToScreen(new System.Windows.Point(0, 0));
        System.Windows.Point itemBottomRightDevice = item.PointToScreen(
            new System.Windows.Point(item.ActualWidth, item.ActualHeight));
        Matrix fromDevice = target.TransformFromDevice;
        System.Windows.Point topLeft = fromDevice.Transform(itemTopLeftDevice);
        System.Windows.Point bottomRight = fromDevice.Transform(itemBottomRightDevice);

        System.Drawing.Rectangle workPx = System.Windows.Forms.Screen.FromPoint(
            new System.Drawing.Point((int)Math.Round(itemTopLeftDevice.X), (int)Math.Round(itemTopLeftDevice.Y))).WorkingArea;
        System.Windows.Point workTopLeft = fromDevice.Transform(new System.Windows.Point(workPx.Left, workPx.Top));
        System.Windows.Point workBottomRight = fromDevice.Transform(new System.Windows.Point(workPx.Right, workPx.Bottom));

        var itemBounds = new Rect(topLeft, bottomRight);
        var workArea = new Rect(workTopLeft, workBottomRight);
        var (placement, verticalOffset) = ComputeSubmenuPlacement(
            itemBounds,
            new Size(width, height),
            workArea);
        popup.Placement = placement;
        popup.HorizontalOffset = placement == PlacementMode.Left ? 2 : -2;
        popup.VerticalOffset = verticalOffset;
    }
}
