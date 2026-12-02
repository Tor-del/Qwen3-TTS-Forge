using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

public sealed partial class MainWindow
{
    private ScrollViewer? editorViewport;
    private bool boundaryLayoutQueued;
    private Border? draggedBoundary;
    private Point boundaryPress;
    private (int Index, int Position)? previousBoundaryCommand;
    private (int Index, int Position)? nextBoundaryCommand;

    private void InitializeBoundaryLayer(object sender, RoutedEventArgs args)
    {
        if (editorViewport is not null) editorViewport.ViewChanged -= OnEditorScrolled;
        editorViewport = FindViewport(SpeechText);
        if (editorViewport is not null) editorViewport.ViewChanged += OnEditorScrolled;
        QueueBoundaryLayout();

        static ScrollViewer? FindViewport(DependencyObject parent)
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                if (child is ScrollViewer viewport) return viewport;
                if (FindViewport(child) is { } nested) return nested;
            }
            return null;
        }
    }

    private void OnEditorScrolled(object? sender, ScrollViewerViewChangedEventArgs args) => QueueBoundaryLayout();
    private void QueueBoundaryLayout(object sender, SizeChangedEventArgs args) => QueueBoundaryLayout();

    private void QueueBoundaryLayout()
    {
        if (boundaryLayoutQueued || ProjectBoundaryLayer is null) return;
        boundaryLayoutQueued = DispatcherQueue.TryEnqueue(() =>
        {
            boundaryLayoutQueued = false;
            if (!closed && draggedBoundary is null) PaintBoundaryLayer();
        });
    }

    private Point EditorTextOrigin(ScrollViewer viewport)
    {
        // RichEdit text geometry uses document coordinates without the viewport padding or scroll offset.
        var offset = viewport.TransformToVisual(ProjectEditorSurface).TransformPoint(new Point());
        return new Point(offset.X + viewport.Padding.Left - viewport.HorizontalOffset,
            offset.Y + viewport.Padding.Top - viewport.VerticalOffset);
    }

    private void PaintBoundaryLayer()
    {
        ProjectBoundaryLayer.Children.Clear();
        if (pendingProjectPlan || projectParts.Count < 2 || ProjectEditorSurface.XamlRoot is null ||
            (Navigation.SelectedItem as PivotItem) != StudioTab ||
            editorViewport is not { ActualWidth: > 4, ActualHeight: > 4 } viewport) return;

        var origin = EditorTextOrigin(viewport);
        var viewportOffset = viewport.TransformToVisual(ProjectEditorSurface).TransformPoint(new Point());
        var right = viewportOffset.X + viewport.ActualWidth;
        var bottom = viewportOffset.Y + viewport.ActualHeight;
        var document = SpeechText.Document;
        var firstCharacter = document.GetRangeFromPoint(
            new Point(Math.Max(0, viewportOffset.X - origin.X), Math.Max(0, viewportOffset.Y - origin.Y)), PointOptions.ClientCoordinates).StartPosition;
        var lastCharacter = document.GetRangeFromPoint(
            new Point(right - origin.X - 2, bottom - origin.Y - 2), PointOptions.ClientCoordinates).StartPosition;
        var first = Math.Max(1, BoundaryAtOrAfter(firstCharacter) - 1);
        var last = Math.Min(projectParts.Count - 1, BoundaryAtOrAfter(lastCharacter) + 1);
        var brush = (Brush)WindowRoot.Resources["SegmentBoundaryBrush"];
        var width = Math.Clamp(preferences.SegmentBoundaryWidth, 1, 9);
        var hitWidth = Math.Max(9, width + 4);

        for (var index = first; index <= last; index++)
        {
            var start = projectParts[index].Start;
            document.GetRange(start, start + 1).GetRect(PointOptions.ClientCoordinates, out var rect, out _);
            var x = rect.X + origin.X;
            var y = rect.Y + origin.Y;
            if (x < viewportOffset.X - 1 || x > right || y < viewportOffset.Y - 1 || y + rect.Height > bottom + 1 || rect.Height < 1) continue;
            var height = rect.Height;
            var marker = new Border
            {
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                Width = hitWidth, Height = height, Tag = index,
                Child = new Border { Background = brush, CornerRadius = new CornerRadius(width / 2.0),
                    Width = width, Height = Math.Max(6, height - 4), HorizontalAlignment = HorizontalAlignment.Center }
            };
            Canvas.SetLeft(marker, Math.Max(0, x - (hitWidth + width + 2) / 2.0));
            Canvas.SetTop(marker, y);
            ToolTipService.SetToolTip(marker, L("SegmentBoundaryHint"));
            marker.PointerPressed += StartBoundaryDrag;
            marker.PointerMoved += ShowBoundaryDrag;
            marker.PointerReleased += FinishBoundaryDrag;
            marker.PointerCaptureLost += CancelBoundaryDrag;
            marker.ContextFlyout = CreateBoundaryMenu(index);
            ProjectBoundaryLayer.Children.Add(marker);
        }
    }

    private MenuFlyout CreateBoundaryMenu(int index)
    {
        var left = projectParts[index - 1];
        var right = projectParts[index];
        var owner = project;
        var menu = new MenuFlyout();
        if (left.Settings == right.Settings)
        {
            menu.Items.Add(CreateDeleteItem("DeleteSegmentBoundary", left.Settings));
        }
        else
        {
            var chooseVoice = new MenuFlyoutSubItem { Text = L("DeleteSegmentBoundary") };
            chooseVoice.Items.Add(CreateDeleteItem("MergeUsingLeftVoice", left.Settings, ProjectVoiceName(left.Settings.Voice)));
            chooseVoice.Items.Add(CreateDeleteItem("MergeUsingRightVoice", right.Settings, ProjectVoiceName(right.Settings.Voice)));
            menu.Items.Add(chooseVoice);
        }
        menu.Opening += (_, _) => menu.Items[0].IsEnabled = ProjectEditable && !pendingProjectPlan;
        return menu;

        MenuFlyoutItem CreateDeleteItem(string key, SpeechSettings settings, string? voiceName = null)
        {
            var item = new MenuFlyoutItem { Text = voiceName is null ? L(key) : L(key, voiceName) };
            AutomationProperties.SetAutomationId(item, key);
            item.Click += (_, _) =>
            {
                if (!ProjectEditable || pendingProjectPlan || project is not { } current || current != owner ||
                    index >= projectParts.Count || projectParts[index - 1] != left || projectParts[index] != right) return;
                current.MergeSegments(left.Start, right.Start + right.Length, settings);
                CommitSegmentChange("SegmentBoundaryDeleted");
            };
            return item;
        }
    }

    private int BoundaryAtOrAfter(int position)
    {
        var left = 0;
        var right = projectParts.Count;
        while (left < right)
        {
            var middle = (left + right) / 2;
            if (projectParts[middle].Start < position) left = middle + 1;
            else right = middle;
        }
        return left;
    }

    private void StartBoundaryDrag(object sender, PointerRoutedEventArgs args)
    {
        if (!ProjectEditable || pendingProjectPlan || draggedBoundary is not null || sender is not Border marker) return;
        var point = args.GetCurrentPoint(ProjectEditorSurface);
        if (!point.Properties.IsLeftButtonPressed || !marker.CapturePointer(args.Pointer)) return;
        draggedBoundary = marker;
        boundaryPress = point.Position;
        marker.Opacity = 0.75;
        args.Handled = true;
    }

    private void ShowBoundaryDrag(object sender, PointerRoutedEventArgs args)
    {
        if (draggedBoundary is not { } marker || (sender as Border) != marker) return;
        var point = args.GetCurrentPoint(ProjectEditorSurface).Position;
        Canvas.SetLeft(marker, Math.Clamp(point.X - marker.Width / 2, 0, Math.Max(0, ProjectEditorSurface.ActualWidth - marker.Width)));
        Canvas.SetTop(marker, Math.Clamp(point.Y - marker.Height / 2, 0, Math.Max(0, ProjectEditorSurface.ActualHeight - marker.Height)));
        args.Handled = true;
    }

    private void FinishBoundaryDrag(object sender, PointerRoutedEventArgs args)
    {
        if (draggedBoundary is not { } marker || (sender as Border) != marker) return;
        draggedBoundary = null;
        marker.ReleasePointerCapture(args.Pointer);
        var point = args.GetCurrentPoint(ProjectEditorSurface).Position;
        if (Math.Abs(point.X - boundaryPress.X) + Math.Abs(point.Y - boundaryPress.Y) >= 3 &&
            point.X >= 0 && point.Y >= 0 && point.X < ProjectEditorSurface.ActualWidth && point.Y < ProjectEditorSurface.ActualHeight &&
            editorViewport is { } viewport)
        {
            var origin = EditorTextOrigin(viewport);
            var clientPoint = new Point(Math.Max(0, point.X - origin.X), Math.Max(0, point.Y - origin.Y));
            var position = SpeechText.Document.GetRangeFromPoint(clientPoint, PointOptions.ClientCoordinates).StartPosition;
            ApplyBoundaryMove((int)marker.Tag, position);
        }
        QueueBoundaryLayout();
        args.Handled = true;
    }

    private void CancelBoundaryDrag(object sender, PointerRoutedEventArgs args)
    {
        if ((sender as Border) != draggedBoundary) return;
        draggedBoundary = null;
        QueueBoundaryLayout();
    }

    private void UpdateEditorBoundaryCommands(bool editable)
    {
        previousBoundaryCommand = nextBoundaryCommand = null;
        if (editable && editorHasCaret && selectionLength == 0 && !pendingProjectPlan && project is { } current)
        {
            var next = BoundaryAtOrAfter(selectionStart);
            if (next > 1 && current.CanMoveBoundary(projectParts[next - 2], projectParts[next - 1], selectionStart))
                previousBoundaryCommand = (next - 1, selectionStart);
            if (next > 0 && next < projectParts.Count && current.CanMoveBoundary(projectParts[next - 1], projectParts[next], selectionStart))
                nextBoundaryCommand = (next, selectionStart);
        }
        EditorMovePreviousBoundary.IsEnabled = previousBoundaryCommand is not null;
        EditorMoveNextBoundary.IsEnabled = nextBoundaryCommand is not null;
        EditorMoveBoundaryMenu.IsEnabled = previousBoundaryCommand is not null || nextBoundaryCommand is not null;
    }

    private void MoveEditorBoundary(object sender, RoutedEventArgs args)
    {
        var command = (sender as MenuFlyoutItem) == EditorMovePreviousBoundary ? previousBoundaryCommand : nextBoundaryCommand;
        if (command is { } move) ApplyBoundaryMove(move.Index, move.Position);
    }

    private void ApplyBoundaryMove(int index, int position)
    {
        if (!ProjectEditable || pendingProjectPlan || project is null || index <= 0 || index >= projectParts.Count ||
            !project.MoveBoundary(projectParts[index - 1], projectParts[index], position)) return;
        QueueProjectSave();
        ReplanProject();
        SelectProjectText(position, 0);
        SpeechText.Focus(FocusState.Programmatic);
        JobStatus.Text = L("SegmentBoundaryMoved");
    }
}
