using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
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
    private bool updatingProjectSeek;
    private bool selectingTimelineText;
    private (int Start, int Length)? timelineEditorSelection;
    private bool selectingTimelineWithControl;
    private readonly HashSet<int> selectedTimelineParts = [];
    private static readonly int[] TimelineScales = [1, 2, 4, 8, 16, 32, 64, 128, 256, 512];
    private const double MaxTimelineWidth = 350_000;
    private int timelineZoomIndex;
    private (double Ratio, double ScreenOffset)? zoomAnchor;

    private void ChangeTimelineZoom(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string delta })
            SetTimelineZoom(delta switch { "-1" => timelineZoomIndex - 1, "1" => timelineZoomIndex + 1, _ => 0 });
    }

    private void SetTimelineZoom(int index)
    {
        var viewport = ProjectTimelineScroll.ActualWidth;
        var width = ProjectTimelineContent.ActualWidth;
        var offset = ProjectTimelineScroll.HorizontalOffset;
        if (width > 0 && viewport > 0 && TimelineDuration > 0)
        {
            var playhead = Math.Clamp(timelineCursor / TimelineDuration, 0, 1) * width;
            var screenOffset = playhead - offset;
            if (screenOffset < 0 || screenOffset > viewport) screenOffset = viewport / 2;
            zoomAnchor = (Math.Clamp((offset + screenOffset) / width, 0, 1), screenOffset);
        }
        timelineZoomIndex = Math.Clamp(index, 0, TimelineScales.Length - 1);
        UpdateTimelineWidth();
    }

    private void TimelineViewportChanged(object sender, SizeChangedEventArgs args) => UpdateTimelineWidth();

    private void UpdateTimelineWidth()
    {
        if (ProjectTimelineContent is null || TimelineZoomReset is null) return;
        var viewport = ProjectTimelineScroll.ActualWidth;
        if (viewport > 0)
        {
            var width = Math.Clamp(viewport * TimelineScales[timelineZoomIndex], viewport, Math.Max(viewport, MaxTimelineWidth));
            if (ProjectTimelineContent.Width != width)
                ProjectTimelineContent.Width = width;
            else if (timelineZoomIndex == 0)
                ProjectTimelineScroll.ChangeView(0, null, null, true);
        }
        var hasParts = projectParts.Count > 0;
        var scale = viewport > 0 ? Math.Min(TimelineScales[timelineZoomIndex], MaxTimelineWidth / viewport) : TimelineScales[timelineZoomIndex];
        TimelineZoomReset.Content = timelineZoomIndex == 0 ? L("FitTimeline") : $"{scale:0.#}×";
        TimelineZoomReset.IsEnabled = TimelineZoomOut.IsEnabled = hasParts && timelineZoomIndex > 0;
        TimelineZoomIn.IsEnabled = hasParts && timelineZoomIndex < TimelineScales.Length - 1 &&
            (viewport == 0 || viewport * TimelineScales[timelineZoomIndex] < MaxTimelineWidth);
    }

    private void TimelineContentChanged(object sender, SizeChangedEventArgs args)
    {
        if (zoomAnchor is not { } anchor) return;
        zoomAnchor = null;
        var offset = timelineZoomIndex == 0 ? 0 : Math.Max(0, anchor.Ratio * args.NewSize.Width - anchor.ScreenOffset);
        DispatcherQueue.TryEnqueue(() => ProjectTimelineScroll.ChangeView(offset, null, null, true));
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
        if (ProjectTimeline.ColumnDefinitions.Count != projectParts.Count)
        {
            ProjectTimeline.Children.Clear();
            ProjectTimeline.ColumnDefinitions.Clear();
            for (var index = 0; index < projectParts.Count; index++)
            {
                ProjectTimeline.ColumnDefinitions.Add(new ColumnDefinition());
                var section = new Border { Margin = new Thickness(0, 0, 1, 0), CornerRadius = new CornerRadius(2) };
                Grid.SetColumn(section, index);
                ProjectTimeline.Children.Add(section);
            }
        }
        for (var index = 0; index < projectParts.Count; index++)
        {
            var part = projectParts[index];
            var complete = recordedSegments.TryGetValue(part.Key, out var seconds) && double.IsFinite(seconds);
            var current = renderingPart == part.Key;
            var duration = complete ? Math.Max(0.10, seconds) : Math.Clamp(part.Length / (13.0 * part.Settings.Speed), 0.6, 90);
            timelineStops[index + 1] = timelineStops[index] + duration;
            ProjectTimeline.ColumnDefinitions[index].Width = new GridLength(duration, GridUnitType.Star);
            var section = (Border)ProjectTimeline.Children[index];
            section.Background = new SolidColorBrush(VoiceColor(part.Settings.Voice));
            section.Opacity = complete || current || IsTimelinePartSelected(index) ? 1 : 0.32;
            section.BorderThickness = TimelinePartOutline(index);
            section.BorderBrush = current ? (Brush)ProjectTimeline.Resources["RenderingSegmentBrush"] :
                new SolidColorBrush(Windows.UI.Color.FromArgb(255, 104, 151, 221));
            section.Height = current ? 14 : 8;
        }
        ProjectPlaybackRow.Visibility = projectParts.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        UpdateTimelineWidth();
        timelineCursor = projectParts.Count == 0 ? 0 : wasAtEnd ? TimelineDuration :
            Math.Min(timelineStops[Math.Min(oldIndex + 1, projectParts.Count)], timelineStops[Math.Min(oldIndex, projectParts.Count)] + oldOffset);
        UpdateProjectPlayback();
        if (hoveredPart >= 0 && hoveredPart < projectParts.Count) ToolTipService.SetToolTip(ProjectSeek, DescribeSegment(hoveredPart));
    }

    private int PartAt(double position)
    {
        if (timelineStops.Length <= 1) return 0;
        var match = Array.BinarySearch(timelineStops, position);
        return Math.Clamp(match < 0 ? ~match - 1 : match, 0, timelineStops.Length - 2);
    }

    private bool IsTimelinePartSelected(int index) => selectedTimelineParts.Contains(index) || selectedPart == index;

    private Thickness TimelinePartOutline(int index) =>
        new(IsTimelinePartSelected(index) || projectParts[index].Key == renderingPart ? 2 : 0);

    private void PaintTimelinePartSelection(int index)
    {
        if (index >= 0 && index < ProjectTimeline.Children.Count && index < projectParts.Count)
        {
            var part = projectParts[index];
            var section = (Border)ProjectTimeline.Children[index];
            section.BorderThickness = TimelinePartOutline(index);
            section.Opacity = IsTimelinePartSelected(index) || part.Key == renderingPart || recordedSegments.ContainsKey(part.Key) ? 1 : 0.32;
        }
    }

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
        AutomationProperties.SetHelpText(ProjectSeek, DescribeSegment(index));
    }

    private void SetTimelineSelection(int index)
        => SetTimelineSelection(index, []);

    private void SetTimelineSelection(int index, int[] parts)
    {
        if (selectedPart == index && selectedTimelineParts.SetEquals(parts)) return;
        var previous = selectedPart;
        selectedPart = index;
        var oldSelection = selectedTimelineParts.ToArray();
        selectedTimelineParts.Clear();
        selectedTimelineParts.UnionWith(parts);
        foreach (var old in oldSelection) PaintTimelinePartSelection(old);
        foreach (var part in parts) PaintTimelinePartSelection(part);
        PaintTimelinePartSelection(previous);
        PaintTimelinePartSelection(index);
    }

    private static bool ControlSelectingTimeline =>
        InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);

    private void PressTimeline(object sender, PointerRoutedEventArgs args)
    {
        if (pendingProjectPlan || projectParts.Count == 0 || ProjectTimeline.ActualWidth <= 0 ||
            !args.GetCurrentPoint(ProjectSeek).Properties.IsLeftButtonPressed) return;
        var index = PartAt(Math.Clamp(args.GetCurrentPoint(ProjectTimeline).Position.X / ProjectTimeline.ActualWidth, 0, 1) * TimelineDuration);
        if (!args.KeyModifiers.HasFlag(VirtualKeyModifiers.Control) && !ControlSelectingTimeline)
        {
            if (selectedTimelineParts.Count > 0 || timelineEditorSelection is null) MarkSelectedPart(index);
            return;
        }

        selectingTimelineWithControl = true;
        if (selectedTimelineParts.Count == 0 && selectedPart >= 0) selectedTimelineParts.Add(selectedPart);
        if (!selectedTimelineParts.Remove(index)) selectedTimelineParts.Add(index);
        selectedPart = selectedTimelineParts.Contains(index) ? index : selectedTimelineParts.DefaultIfEmpty(-1).Max();
        PaintTimelinePartSelection(index);
        if (selectedPart >= 0) MarkSelectedPart(selectedPart, keepSelection: true);
        else
        {
            timelineEditorSelection = (projectParts[index].Start, 0);
            selectingTimelineText = true;
            try { SelectProjectText(projectParts[index].Start, 0); }
            finally { selectingTimelineText = false; }
            UpdateTimelineTextPaint();
        }
        UpdateProjectPlayback();
        UpdateProjectActions();
        args.Handled = true;
    }

    private void ReleaseTimeline(object sender, PointerRoutedEventArgs args)
    {
        if (!selectingTimelineWithControl) return;
        selectingTimelineWithControl = false;
        UpdateProjectPlayback();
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
        if (projectParts.Count == 0 || ProjectTimeline.ActualWidth <= 0) return;
        var point = args.GetCurrentPoint(ProjectTimeline).Position;
        var index = PartAt(Math.Clamp(point.X / ProjectTimeline.ActualWidth, 0, 1) * TimelineDuration);
        if (hoveredPart == index) return;
        hoveredPart = index;
        ToolTipService.SetToolTip(ProjectSeek, DescribeSegment(index));
    }

    private void ProjectTimelineLeave(object sender, PointerRoutedEventArgs args)
    {
        hoveredPart = -1;
        ReleaseTimeline(sender, args);
    }

    private void OpenTimelineSegmentMenu(object sender, RightTappedRoutedEventArgs args)
    {
        if (pendingProjectPlan || projectParts.Count == 0 || ProjectTimeline.ActualWidth <= 0) return;
        var index = PartAt(Math.Clamp(args.GetPosition(ProjectTimeline).X / ProjectTimeline.ActualWidth, 0, 1) * TimelineDuration);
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
        var regenerate = new MenuFlyoutItem { Text = L("RegenerateSegment"), Icon = new SymbolIcon(Symbol.Refresh), IsEnabled = CanRegeneratePart(part) };
        regenerate.Click += async (_, _) => { if (projectParts.Contains(part)) await RegeneratePart(part); };
        var selection = selectedTimelineParts.Count > 1
            ? selectedTimelineParts.Order().Select(position => projectParts[position]).ToArray() : [part];
        var export = new MenuFlyoutItem { Text = L(selection.Length > 1 ? "ExportSelectedSegments" : "ExportSegment"),
            Icon = new SymbolIcon(Symbol.Save), IsEnabled = CanExportSegments(selection) };
        export.Click += async (_, _) => await ExportProjectAudio(selection);
        menu.Items.Add(play);
        menu.Items.Add(regenerate);
        menu.Items.Add(export);
        menu.ShowAt(ProjectSeek, new FlyoutShowOptions { Position = args.GetPosition(ProjectSeek) });
        args.Handled = true;
    }

    private void UpdateTimelineNavigation()
    {
        var hasParts = !pendingProjectPlan && projectParts.Count > 0;
        StartTimelineButton.IsEnabled = StartSegmentButton.IsEnabled = hasParts;
        NextSegmentButton.IsEnabled = hasParts && PartAt(timelineCursor) + 1 < projectParts.Count;
    }

    private void JumpOnTimeline(object sender, RoutedEventArgs args)
    {
        if (pendingProjectPlan || projectParts.Count == 0 || sender is not Button { Tag: string target }) return;
        var index = target == "track" ? 0 : PartAt(timelineCursor) + (target == "next" ? 1 : 0);
        if (index >= projectParts.Count) return;
        SeekProjectTo(timelineStops[index]);
        var offset = TimelineDuration > 0 ? timelineCursor / TimelineDuration * ProjectTimelineContent.ActualWidth : 0;
        if (offset < ProjectTimelineScroll.HorizontalOffset || offset > ProjectTimelineScroll.HorizontalOffset + ProjectTimelineScroll.ActualWidth)
            ProjectTimelineScroll.ChangeView(Math.Max(0, offset - 20), null, null, true);
    }

    private void SeekProject(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (updatingProjectSeek || selectingTimelineWithControl || ControlSelectingTimeline ||
            pendingProjectPlan || projectParts.Count == 0 || closed) return;
        SeekProjectTo(args.NewValue);
    }

    private void SeekProjectTo(double value)
    {
        timelineCursor = Math.Clamp(value, 0, TimelineDuration);
        var index = PartAt(timelineCursor);
        MarkSelectedPart(index);
        if (playbackRequested) StartProjectAt(timelineCursor);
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
        if (ProjectSeek is null) return;
        if (playbackRequested && !playbackOpening && playbackIndex >= 0 && playbackIndex < projectParts.Count &&
            projectPlayer?.PlaybackSession is { PlaybackState: MediaPlaybackState.Playing } session)
            timelineCursor = Math.Min(timelineStops[playbackIndex + 1], timelineStops[playbackIndex] + session.Position.TotalSeconds);
        updatingProjectSeek = true;
        ProjectSeek.Maximum = Math.Max(0.01, TimelineDuration);
        ProjectSeek.Value = Math.Clamp(timelineCursor, 0, ProjectSeek.Maximum);
        updatingProjectSeek = false;
        var estimated = AllProjectPartsReady ? "" : "≈ ";
        ProjectPlaybackTime.Text = $"{ClockTime(TimeSpan.FromSeconds(timelineCursor))} / {estimated}{ClockTime(TimeSpan.FromSeconds(TimelineDuration))}";
        UpdateTimelineNavigation();
        var glyph = playbackRequested ? "\uE769" : "\uE768";
        if ((string)PlayProjectButton.Content == glyph) return;
        PlayProjectButton.Content = glyph;
        var title = L(playbackRequested ? "PauseRecording" : "PlayProject");
        ToolTipService.SetToolTip(PlayProjectButton, title);
        AutomationProperties.SetName(PlayProjectButton, title);
    }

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
