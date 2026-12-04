using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Input;
using Windows.System;
using Windows.UI.Core;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

public sealed partial class MainWindow
{
    private double[] timelineStops = [0];
    private double timelineCursor;
    private double requestedOffset;
    private MediaPlayer? projectPlayer;
    private IRandomAccessStream? projectPlayerStream;
    private int playbackIndex = -1;
    private int hoveredPart = -1;
    private int seekSequence;
    private bool playbackRequested;
    private bool playbackOpening;
    private bool selectingTimelineText;
    private (int Start, int Length)? timelineEditorSelection;
    private enum TimelineTool { Pointer, Range, Hand }
    private TimelineTool timelineTool;
    private (uint Pointer, TimelineTool Tool, double Start, double End)? timelineDrag;
    private (double X, double Offset) timelinePanStart;
    private readonly HashSet<int> selectedTimelineParts = [];
    private const double MaxTimelineWidth = 350_000;
    private const double MaxTimelinePixelsPerSecond = 320;
    private double timelineZoom = 1;
    private double? timelineZoomOffset;
    private double TimelineViewportWidth => TimelineViewport.ActualWidth;
    private double TimelineWidth => TimelineViewportWidth * timelineZoom;
    // Keep the XAML scroll extent bounded while preserving the full resolution of the time axis.
    private double TimelineViewOffset => Math.Max(0, TimelineWidth - TimelineViewportWidth) *
        (ProjectTimelineScroll.ScrollableWidth > 0
            ? Math.Clamp(ProjectTimelineScroll.HorizontalOffset / ProjectTimelineScroll.ScrollableWidth, 0, 1)
            : 0);

    private void ChangeTimelineZoom(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string delta })
            SetTimelineZoom(delta switch { "-1" => timelineZoom / 2, "1" => timelineZoom * 2, _ => 1 });
    }

    private double MaxTimelineZoom => Math.Max(1, TimelineDuration * MaxTimelinePixelsPerSecond /
        Math.Max(1, TimelineViewportWidth));

    private void SetTimelineZoom(double zoom, double? centerTime = null)
    {
        var viewport = TimelineViewportWidth;
        var width = TimelineWidth;
        var offset = TimelineViewOffset;
        var screenX = TimelineDuration > 0 ? timelineCursor / TimelineDuration * width - offset : 0;
        if (screenX < 0 || screenX > viewport || centerTime.HasValue) screenX = viewport / 2;
        var anchor = centerTime is { } time && TimelineDuration > 0 ? time / TimelineDuration :
            width > 0 ? (offset + screenX) / width : 0;
        timelineZoom = Math.Clamp(zoom, 1, MaxTimelineZoom);
        timelineZoomOffset = anchor * TimelineWidth - screenX;
        UpdateTimelineWidth();
    }

    private void ZoomToTimelineSelection(object sender, RoutedEventArgs args)
    {
        if (pendingProjectPlan || selectedPart < 0 || selectedPart >= projectParts.Count) return;
        var first = selectedTimelineParts.Count > 1 ? selectedTimelineParts.Min() : selectedPart;
        var last = selectedTimelineParts.Count > 1 ? selectedTimelineParts.Max() : selectedPart;
        if (first < 0 || last >= projectParts.Count) return;
        var start = timelineStops[first];
        var end = timelineStops[last + 1];
        SetTimelineZoom(0.84 * TimelineDuration / (end - start), (start + end) / 2);
    }

    private void TimelineViewportChanged(object sender, SizeChangedEventArgs args)
    {
        UpdateTimelineWidth();
        if (TimelineTools is null || TimelineControls is null) return;
        var compact = args.NewSize.Width < 800;
        var row = compact ? 1 : 0;
        if (Grid.GetRow(TimelineTools) == row) return;
        Grid.SetRow(TimelineTools, row);
        Grid.SetColumnSpan(TimelineTools, compact ? 3 : 1);
        Grid.SetColumn(TimelineControls, compact ? 0 : 1);
        Grid.SetColumnSpan(TimelineControls, compact ? 2 : 1);
        TimelineControls.HorizontalAlignment = compact ? HorizontalAlignment.Left : HorizontalAlignment.Center;
    }

    private void UpdateTimelineWidth()
    {
        if (ProjectTimelineContent is null || TimelineZoomReset is null) return;
        var viewport = TimelineViewportWidth;
        if (viewport > 0)
        {
            timelineZoom = Math.Min(timelineZoom, MaxTimelineZoom);
            var width = Math.Min(TimelineWidth, Math.Max(viewport, MaxTimelineWidth));
            if (ProjectTimelineContent.Width != width) ProjectTimelineContent.Width = width;
            else ApplyTimelineZoomOffset();
        }
        var hasParts = projectParts.Count > 0;
        TimelineZoomReset.Content = timelineZoom == 1 ? L("FitTimeline") : $"{timelineZoom:0.#}×";
        TimelineZoomReset.IsEnabled = TimelineZoomOut.IsEnabled = hasParts && timelineZoom > 1;
        TimelineZoomIn.IsEnabled = hasParts && timelineZoom < MaxTimelineZoom;
        QueueTimelinePaint();
    }

    private void TimelineContentChanged(object sender, SizeChangedEventArgs args) => ApplyTimelineZoomOffset();

    private void ApplyTimelineZoomOffset()
    {
        if (timelineZoomOffset is null) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (timelineZoomOffset is not { } offset) return;
            timelineZoomOffset = null;
            ScrollTimelineTo(offset);
        });
    }

    private void ScrollTimelineTo(double offset)
    {
        var range = TimelineWidth - TimelineViewportWidth;
        var fraction = range > 0 ? Math.Clamp(offset / range, 0, 1) : 0;
        ProjectTimelineScroll.ChangeView(fraction * ProjectTimelineScroll.ScrollableWidth, null, null, true);
    }

    private double TimelineDuration => timelineStops[^1];
    private bool CanPlayAtCursor => projectParts.Count > 0 && (playbackRequested ||
        recordedSegments.ContainsKey(projectParts[Math.Min(projectParts.Count - 1,
            PartAt(timelineCursor >= TimelineDuration ? 0 : timelineCursor))].Key));

    private void RebuildTimeline()
    {
        var oldIndex = PartAt(timelineCursor);
        var oldOffset = timelineCursor - timelineStops[oldIndex];
        var wasAtEnd = timelineCursor > 0 && timelineCursor >= TimelineDuration;
        timelineStops = new double[projectParts.Count + 1];
        for (var index = 0; index < projectParts.Count; index++)
        {
            var part = projectParts[index];
            var complete = recordedSegments.TryGetValue(part.Key, out var seconds) && double.IsFinite(seconds);
            var duration = complete ? Math.Max(0.10, seconds) : Math.Clamp(part.Length / (13.0 * part.Settings.Speed), 0.6, 90);
            timelineStops[index + 1] = timelineStops[index] + duration;
        }
        ProjectPlaybackRow.Visibility = projectParts.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        UpdateTimelineWidth();
        timelineCursor = projectParts.Count == 0 ? 0 : wasAtEnd ? TimelineDuration :
            Math.Min(timelineStops[Math.Min(oldIndex + 1, projectParts.Count)], timelineStops[Math.Min(oldIndex, projectParts.Count)] + oldOffset);
        UpdateProjectPlayback();
        if (hoveredPart >= 0 && hoveredPart < projectParts.Count)
            ToolTipService.SetToolTip(ProjectTimelineContent, DescribeSegment(hoveredPart));
    }

    private int PartAt(double position)
    {
        if (timelineStops.Length <= 1) return 0;
        var match = Array.BinarySearch(timelineStops, position);
        return Math.Clamp(match < 0 ? ~match - 1 : match, 0, timelineStops.Length - 2);
    }

    private bool IsTimelinePartSelected(int index) => selectedTimelineParts.Contains(index) || selectedPart == index;

    private void MarkSelectedPart(int index, bool keepSelection = false)
    {
        if (index < 0 || index >= projectParts.Count) return;
        if (!keepSelection) SetTimelineSelection(index);
        var first = index;
        var last = index;
        if (selectedTimelineParts.Count > 1)
        {
            var minimum = selectedTimelineParts.Min();
            var maximum = selectedTimelineParts.Max();
            if (maximum - minimum + 1 == selectedTimelineParts.Count)
                (first, last) = (minimum, maximum);
        }
        var start = projectParts[first].Start;
        var length = projectParts[last].Start + projectParts[last].Length - start;
        timelineEditorSelection = (start, length);
        selectingTimelineText = true;
        try { SelectProjectText(start, length); }
        finally { selectingTimelineText = false; }
        UpdateTimelineTextPaint();
        AutomationProperties.SetHelpText(ProjectTimelineScroll, DescribeSegment(index));
    }

    private void SetTimelineSelection(int index)
        => SetTimelineSelection(index, []);

    private void SetTimelineSelection(int index, int[] parts)
    {
        if (selectedPart == index && selectedTimelineParts.SetEquals(parts)) return;
        selectedPart = index;
        selectedTimelineParts.Clear();
        selectedTimelineParts.UnionWith(parts);
        QueueTimelinePaint();
    }

    private static bool ControlSelectingTimeline =>
        InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);

    private double TimelineTimeAt(double x) => Math.Clamp((TimelineViewOffset + x) / TimelineWidth, 0, 1) * TimelineDuration;

    private void ChangeTimelineTool(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string tag } || !Enum.TryParse(tag, out TimelineTool tool)) return;
        timelineTool = tool;
        foreach (var button in new[] { TimelinePointerTool, TimelineRangeTool, TimelineHandTool })
        {
            var active = ReferenceEquals(button, sender);
            button.Style = (Style)WindowRoot.Resources[active ? "ActiveTimelineToolStyle" : "RecordingActionStyle"];
            AutomationProperties.SetItemStatus(button, active ? L("TimelineActiveTool") : "");
        }
    }

    private (int First, int Last) TimelineSegmentRange(double start, double end)
    {
        var lower = Math.Min(start, end);
        var upper = Math.Max(start, end);
        return (PartAt(lower), PartAt(upper > lower ? Math.BitDecrement(upper) : upper));
    }

    private void SelectTimelineRange(double start, double end)
    {
        var (first, last) = TimelineSegmentRange(start, end);
        if (first == last) MarkSelectedPart(first);
        else
        {
            SetTimelineSelection(first, Enumerable.Range(first, last - first + 1).ToArray());
            MarkSelectedPart(first, keepSelection: true);
        }
    }

    private void PressTimeline(object sender, PointerRoutedEventArgs args)
    {
        if (closed || pendingProjectPlan || projectParts.Count == 0 || TimelineWidth <= 0 || timelineDrag.HasValue) return;
        var point = args.GetCurrentPoint(TimelineViewport);
        var tool = args.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift) ? TimelineTool.Range : timelineTool;
        if (args.Pointer.PointerDeviceType == PointerDeviceType.Touch
                ? tool != TimelineTool.Range || !point.IsInContact
                : !point.Properties.IsLeftButtonPressed) return;

        ProjectTimelineScroll.Focus(FocusState.Pointer);
        var time = TimelineTimeAt(point.Position.X);
        if (!args.KeyModifiers.HasFlag(VirtualKeyModifiers.Control) && !ControlSelectingTimeline)
        {
            if (ProjectTimelineContent.CapturePointer(args.Pointer))
            {
                timelineDrag = (args.Pointer.PointerId, tool, time, time);
                if (tool == TimelineTool.Hand) timelinePanStart = (point.Position.X, TimelineViewOffset);
                PaintTimelineRangePreview();
                PaintTimelinePlayhead();
            }
            else if (tool == TimelineTool.Range) SelectTimelineRange(time, time);
            else if (tool == TimelineTool.Pointer) SeekProjectTo(time);
            args.Handled = true;
            return;
        }

        var index = PartAt(time);
        if (selectedTimelineParts.Count == 0 && selectedPart >= 0) selectedTimelineParts.Add(selectedPart);
        if (!selectedTimelineParts.Remove(index)) selectedTimelineParts.Add(index);
        selectedPart = selectedTimelineParts.Contains(index) ? index : selectedTimelineParts.DefaultIfEmpty(-1).Max();
        QueueTimelinePaint();
        if (selectedPart >= 0) MarkSelectedPart(selectedPart, keepSelection: true);
        else ClearTimelineSelection(index);
        UpdateProjectPlayback();
        UpdateProjectActions();
        args.Handled = true;
    }

    private void ClearTimelineSelection(int index)
    {
        SetTimelineSelection(-1);
        var start = projectParts[index].Start;
        timelineEditorSelection = (start, 0);
        selectingTimelineText = true;
        try { SelectProjectText(start, 0); }
        finally { selectingTimelineText = false; }
        UpdateTimelineTextPaint();
        AutomationProperties.SetHelpText(ProjectTimelineScroll, "");
    }

    private void TapTimeline(object sender, TappedRoutedEventArgs args)
    {
        if (args.PointerDeviceType != PointerDeviceType.Touch || closed || pendingProjectPlan ||
            projectParts.Count == 0 || TimelineWidth <= 0) return;
        var time = TimelineTimeAt(args.GetPosition(TimelineViewport).X);
        if (timelineTool == TimelineTool.Range) SelectTimelineRange(time, time);
        else if (timelineTool == TimelineTool.Pointer) SeekProjectTo(time);
        args.Handled = true;
    }

    private void ReleaseTimeline(object sender, PointerRoutedEventArgs args)
    {
        if (timelineDrag is not { } drag || drag.Pointer != args.Pointer.PointerId) return;
        timelineDrag = null;
        ProjectTimelineContent.ReleasePointerCapture(args.Pointer);
        PaintTimelineRangePreview();
        if (!closed && !pendingProjectPlan && projectParts.Count > 0 && TimelineWidth > 0)
        {
            var x = args.GetCurrentPoint(TimelineViewport).Position.X;
            if (drag.Tool == TimelineTool.Hand) PanTimeline(x);
            else if (drag.Tool == TimelineTool.Range) SelectTimelineRange(drag.Start, TimelineTimeAt(x));
            else SeekProjectTo(TimelineTimeAt(x));
        }
        else PaintTimelinePlayhead();
        args.Handled = true;
    }

    private void CancelTimelineDrag(object sender, PointerRoutedEventArgs args)
    {
        if (timelineDrag?.Pointer != args.Pointer.PointerId) return;
        timelineDrag = null;
        PaintTimelineRangePreview();
        PaintTimelinePlayhead();
    }

    private string DescribeSegment(int index)
    {
        var part = projectParts[index];
        var status = renderingPart == part.Key ? "TimelineRendering" :
            recordedSegments.ContainsKey(part.Key) ? "TimelineReady" : "TimelinePending";
        return L("TimelineSegment", index + 1, ProjectVoiceName(part.Settings.Voice), L(status));
    }

    private void ProjectTimelineHover(object sender, PointerRoutedEventArgs args)
    {
        if (projectParts.Count == 0 || TimelineWidth <= 0) return;
        var x = args.GetCurrentPoint(TimelineViewport).Position.X;
        if (timelineDrag is { } drag && drag.Pointer == args.Pointer.PointerId)
        {
            if (drag.Tool == TimelineTool.Hand)
            {
                PanTimeline(x);
                return;
            }
            timelineDrag = drag with { End = TimelineTimeAt(x) };
            if (drag.Tool == TimelineTool.Range) PaintTimelineRangePreview();
            else PaintTimelinePlayhead();
            return;
        }
        var index = PartAt(TimelineTimeAt(x));
        if (hoveredPart == index) return;
        hoveredPart = index;
        ToolTipService.SetToolTip(ProjectTimelineContent, DescribeSegment(index));
    }

    private void PanTimeline(double x) => ScrollTimelineTo(timelinePanStart.Offset + timelinePanStart.X - x);

    private void ProjectTimelineLeave(object sender, PointerRoutedEventArgs args)
    {
        hoveredPart = -1;
    }

    private void OpenTimelineSegmentMenu(object sender, RightTappedRoutedEventArgs args)
    {
        if (pendingProjectPlan || projectParts.Count == 0 || TimelineWidth <= 0) return;
        var index = PartAt(TimelineTimeAt(args.GetPosition(TimelineViewport).X));
        var part = projectParts[index];
        if (!IsTimelinePartSelected(index))
        {
            MarkSelectedPart(index);
        }
        UpdateProjectActions();
        var menu = new MenuFlyout();
        var play = new MenuFlyoutItem { Text = L("PlayThisSegment"), Icon = new SymbolIcon(Symbol.Play),
            IsEnabled = recordedSegments.ContainsKey(part.Key) };
        play.Click += (_, _) =>
        {
            var current = projectParts.IndexOf(part);
            if (!pendingProjectPlan && current >= 0) StartProjectAt(timelineStops[current]);
        };
        var regenerate = new MenuFlyoutItem { Text = L(SegmentSynthesisAction(part)), Icon = new SymbolIcon(Symbol.Refresh), IsEnabled = CanRequestSegmentSynthesis(part) };
        regenerate.Click += async (_, _) => { if (projectParts.Contains(part)) await RegeneratePart(part); };
        var selection = selectedTimelineParts.Count > 1
            ? selectedTimelineParts.Order().Select(position => projectParts[position]).ToArray() : [part];
        var export = new MenuFlyoutItem { Text = L(selection.Length > 1 ? "ExportSelectedSegments" : "ExportSegment"),
            Icon = new SymbolIcon(Symbol.Save), IsEnabled = CanExportSegments(selection) };
        export.Click += async (_, _) => await ExportProjectAudio(selection);
        menu.Items.Add(play);
        menu.Items.Add(regenerate);
        menu.Items.Add(export);
        menu.ShowAt(ProjectTimelineScroll, new FlyoutShowOptions { Position = args.GetPosition(ProjectTimelineScroll) });
        args.Handled = true;
    }

    private void UpdateTimelineNavigation()
    {
        var hasParts = !pendingProjectPlan && projectParts.Count > 0;
        StartTimelineButton.IsEnabled = StopProjectButton.IsEnabled = hasParts;
        var current = PartAt(timelineCursor);
        PreviousSegmentButton.IsEnabled = hasParts && current > 0;
        NextSegmentButton.IsEnabled = hasParts && current + 1 < projectParts.Count;
        TimelinePointerTool.IsEnabled = TimelineRangeTool.IsEnabled = TimelineHandTool.IsEnabled = hasParts;
        TimelineZoomSelection.IsEnabled = hasParts && selectedPart >= 0 && selectedPart < projectParts.Count;
    }

    private void JumpOnTimeline(object sender, RoutedEventArgs args)
    {
        if (pendingProjectPlan || projectParts.Count == 0 || sender is not Button { Tag: string target }) return;
        var current = target == "stop" && playbackRequested && playbackIndex >= 0
            ? playbackIndex : PartAt(CurrentTimelinePlaybackPosition());
        var index = target switch { "track" => 0, "previous" => current - 1, "next" => current + 1, _ => current };
        if (index < 0 || index >= projectParts.Count) return;
        SeekProjectTo(timelineStops[index], selectSegment: target != "stop", stopPlayback: target == "stop");
        RevealTimelineCursor();
    }

    private void RevealTimelineCursor()
    {
        var x = timelineCursor / TimelineDuration * TimelineWidth;
        var offset = TimelineViewOffset;
        if (x < offset || x > offset + TimelineViewportWidth) ScrollTimelineTo(x - 20);
    }

    private void TimelineKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (closed || pendingProjectPlan || projectParts.Count == 0 || TimelineWidth <= 0 ||
            !ReferenceEquals(FocusManager.GetFocusedElement(ProjectTimelineScroll.XamlRoot), ProjectTimelineScroll)) return;
        if (args.Key == VirtualKey.Escape && selectedPart >= 0 && selectedPart < projectParts.Count)
            ClearTimelineSelection(selectedPart);
        else if (args.Key == VirtualKey.Space)
        {
            if (!CanPlayAtCursor) return;
            PlayProject(sender, args);
        }
        else
        {
            var step = Math.Max(0.01, TimelineDuration / TimelineWidth * 10);
            var target = args.Key switch
            {
                VirtualKey.Left => timelineCursor - step,
                VirtualKey.Right => timelineCursor + step,
                VirtualKey.Home => 0,
                VirtualKey.End => TimelineDuration,
                _ => double.NaN
            };
            if (double.IsNaN(target)) return;
            SeekProjectTo(target);
            RevealTimelineCursor();
        }
        args.Handled = true;
    }

    private void SeekProjectTo(double value, bool selectSegment = false, bool stopPlayback = false)
    {
        timelineCursor = Math.Clamp(value, 0, TimelineDuration);
        var index = PartAt(timelineCursor);
        if (selectSegment && (selectedPart != index || selectedTimelineParts.Count > 0 || timelineEditorSelection is null))
            MarkSelectedPart(index);
        if (playbackRequested && !stopPlayback) StartProjectAt(timelineCursor);
        else ReleaseProjectMedia();
        UpdateProjectPlayback();
        UpdateProjectActions();
    }

    private void PlayProject(object sender, RoutedEventArgs args)
    {
        if (playbackRequested) PauseProjectPlayback();
        else StartProjectAt(timelineCursor >= TimelineDuration ? 0 : timelineCursor);
    }

    private void StartProjectAt(double position)
    {
        if (closed || projectDatabase is null || projectParts.Count == 0) return;
        timelineCursor = Math.Clamp(position, 0, TimelineDuration);
        var index = PartAt(timelineCursor);
        if (timelineCursor >= TimelineDuration || !recordedSegments.ContainsKey(projectParts[index].Key))
        {
            ReleaseProjectMedia();
            UpdateProjectActions();
            return;
        }

        var offset = timelineCursor - timelineStops[index];
        if (playbackIndex == index && projectPlayer is { } current)
        {
            playbackRequested = true;
            requestedOffset = offset;
            if (!playbackOpening && current.PlaybackSession.CanSeek)
            {
                current.PlaybackSession.Position = TimeSpan.FromSeconds(offset);
                current.Play();
            }
            UpdateProjectPlayback();
            return;
        }

        ReleaseProjectMedia();
        playbackRequested = playbackOpening = true;
        requestedOffset = offset;
        playbackIndex = index;
        var sequence = seekSequence;
        _ = LoadTimelineAudio(projectDatabase, projectParts[index].Key, sequence);
        UpdateProjectPlayback();
    }

    private async Task LoadTimelineAudio(ProjectFiles database, string key, int sequence)
    {
        try
        {
            var audio = await Task.Run(() => database.ReadSegment(key));
            if (closed || sequence != seekSequence) return;
            projectPlayerStream = new MemoryStream(audio, writable: false).AsRandomAccessStream();
            var player = new MediaPlayer { Volume = PlayerVolume };
            projectPlayer = player;
            player.CommandManager.IsEnabled = false;
            player.MediaOpened += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (closed || projectPlayer != player) return;
                playbackOpening = false;
                if (player.PlaybackSession.CanSeek)
                    player.PlaybackSession.Position = TimeSpan.FromSeconds(requestedOffset);
                if (playbackRequested) player.Play();
            });
            player.MediaEnded += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (closed || projectPlayer != player || !playbackRequested) return;
                var end = timelineStops[Math.Min(playbackIndex + 1, projectParts.Count)];
                StartProjectAt(end);
            });
            player.MediaFailed += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (closed || projectPlayer != player) return;
                ReleaseProjectMedia();
                UpdateProjectActions();
                ShowError(L("HistoryPlaybackFailed"));
            });
            player.Source = MediaSource.CreateFromStream(projectPlayerStream, "audio/wav");
        }
        catch (Exception error)
        {
            if (closed || sequence != seekSequence) return;
            ReleaseProjectMedia();
            UpdateProjectActions();
            ShowError(error.Message);
        }
    }

    private void PauseProjectPlayback()
    {
        if (playbackRequested) UpdateProjectPlayback();
        playbackRequested = false;
        projectPlayer?.Pause();
        UpdateProjectPlayback();
        UpdateProjectActions();
    }

    private void UpdateProjectPlayback()
    {
        if (TimelinePlayhead is null) return;
        timelineCursor = CurrentTimelinePlaybackPosition();
        SyncTimelineCursorTimer();
        PaintTimelinePlayhead();
        var playingPart = playbackRequested ? playbackIndex : -1;
        if (timelinePlayingPart != playingPart)
        {
            timelinePlayingPart = playingPart;
            QueueTimelinePaint();
        }
        var estimated = AllProjectPartsReady ? "" : "≈ ";
        var time = $"{ClockTime(TimeSpan.FromSeconds(timelineCursor))} / {estimated}{ClockTime(TimeSpan.FromSeconds(TimelineDuration))}";
        if (ProjectPlaybackTime.Text != time) ProjectPlaybackTime.Text = time;
        UpdateTimelineNavigation();
        var pauseVisibility = playbackRequested ? Visibility.Visible : Visibility.Collapsed;
        if (PauseProjectIcon.Visibility == pauseVisibility) return;
        PauseProjectIcon.Visibility = pauseVisibility;
        PlayProjectIcon.Visibility = playbackRequested ? Visibility.Collapsed : Visibility.Visible;
        var title = L(playbackRequested ? "PauseRecording" : "PlayProject");
        ToolTipService.SetToolTip(PlayProjectButton, title);
        AutomationProperties.SetName(PlayProjectButton, title);
    }

    private double CurrentTimelinePlaybackPosition() =>
        playbackRequested && !playbackOpening && playbackIndex >= 0 && playbackIndex + 1 < timelineStops.Length &&
        projectPlayer?.PlaybackSession is { PlaybackState: MediaPlaybackState.Playing } session
            ? Math.Min(timelineStops[playbackIndex + 1], timelineStops[playbackIndex] + session.Position.TotalSeconds)
            : timelineCursor;

    private void ReleaseProjectMedia()
    {
        seekSequence++;
        playbackRequested = playbackOpening = false;
        playbackIndex = -1;
        if (projectPlayer is { } player)
        {
            projectPlayer = null;
            player.Pause();
            player.Source = null;
            player.Dispose();
        }
        projectPlayerStream?.Dispose();
        projectPlayerStream = null;
        UpdateProjectPlayback();
    }
}
