using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace QwenTtsStudio;

public sealed partial class MainWindow
{
    private void ScrollHoveredPane(object sender, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(WindowRoot);
        if (point.Properties.IsHorizontalMouseWheel) return;
        var source = args.OriginalSource as DependencyObject;
        for (var element = source; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (element is not ScrollViewer viewer) continue;
            var position = args.GetCurrentPoint(viewer).Position;
            if (position.X >= 0 && position.Y >= 0 && position.X < viewer.ActualWidth && position.Y < viewer.ActualHeight
                && ScrollWheel(viewer, args))
                return;
        }
    }

    private static bool ScrollWheel(ScrollViewer viewer, PointerRoutedEventArgs args)
    {
        var wheel = args.GetCurrentPoint(viewer).Properties;
        if (wheel.IsHorizontalMouseWheel || viewer.VerticalScrollMode == ScrollMode.Disabled ||
            viewer.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled || viewer.ScrollableHeight <= 0)
            return false;
        var target = Math.Clamp(viewer.VerticalOffset - wheel.MouseWheelDelta * (48.0 / 120),
            0, viewer.ScrollableHeight);
        if (target == viewer.VerticalOffset) return false;
        if (!viewer.ChangeView(null, target, null, disableAnimation: true)) return false;
        args.Handled = true;
        return true;
    }
}
