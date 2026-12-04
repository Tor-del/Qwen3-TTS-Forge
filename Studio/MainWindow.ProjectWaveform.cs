using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Data.Sqlite;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace QwenTtsStudio;

public sealed partial class MainWindow
{
    private const int WaveformHeight = 66;
    private const int WaveformMiddle = 34;
    private const int WaveformDetailWidth = 16;
    private const int WaveformCacheBytes = 48 * 1024 * 1024;
    private const int WaveformBatchSize = 12;
    private static readonly double[] TimelineTickIntervals =
        [0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 10800, 21600, 43200, 86400];

    private readonly Dictionary<string, WaveformPeaks.Peak[]> timelineOverview = [];
    private readonly Dictionary<string, LinkedListNode<(string Key, WaveformPeaks Peaks)>> timelineDetail = [];
    private readonly LinkedList<(string Key, WaveformPeaks Peaks)> timelineDetailOrder = [];
    private readonly HashSet<string> timelineWaveformUnavailable = [];
    private readonly Dictionary<string, long> timelineWaveformRevisions = [];
    private readonly List<TimelineClip> timelineVisibleClips = [];
    private readonly List<(string Key, bool Detail)> timelineWaveformRequests = [];
    private long waveformRevision;
    private int waveformProjectRevision;
    private int timelineDetailBytes;
    private bool timelineWaveformLoading;
    private bool timelinePaintQueued;
    private WriteableBitmap? timelineBitmap;
    private uint[] timelinePixels = [];
    private int timelinePlayingPart = -1;
    private DispatcherQueueTimer? timelineCursorTimer;

    private readonly record struct TimelineClip(int Left, int Right, double Start, double End,
        string Key, uint Voice, bool Ready, bool Rendering, bool Selected, bool Playing);

    private void TimelineViewChanged(object sender, ScrollViewerViewChangedEventArgs args)
    {
        PaintTimelineRangePreview();
        PaintTimelinePlayhead();
        QueueTimelinePaint();
    }

    private void TimelineThemeChanged(FrameworkElement sender, object args) => QueueTimelinePaint();

    private void QueueTimelinePaint()
    {
        if (closed || timelinePaintQueued || TimelineWaveImage is null) return;
        timelinePaintQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            timelinePaintQueued = false;
            if (!closed) PaintTimeline();
        });
    }

    private void SyncTimelineCursorTimer()
    {
        if (!playbackRequested)
        {
            timelineCursorTimer?.Stop();
            return;
        }
        if (timelineCursorTimer is null)
        {
            timelineCursorTimer = DispatcherQueue.CreateTimer();
            timelineCursorTimer.Interval = TimeSpan.FromMilliseconds(33);
            timelineCursorTimer.Tick += (_, _) => PaintTimelinePlayhead();
        }
        if (!timelineCursorTimer.IsRunning) timelineCursorTimer.Start();
    }

    private void PaintTimelinePlayhead()
    {
        if (TimelinePlayhead is null) return;
        var viewport = TimelineViewportWidth;
        var time = timelineDrag is { Tool: TimelineTool.Pointer } drag ? drag.End : CurrentTimelinePlaybackPosition();
        var x = TimelineDuration > 0 ? time / TimelineDuration * TimelineWidth - TimelineViewOffset : -1;
        var visibility = viewport > 0 && x >= -0.5 && x <= viewport + 0.5 ? Visibility.Visible : Visibility.Collapsed;
        if (TimelinePlayhead.Visibility != visibility) TimelinePlayhead.Visibility = visibility;
        if (visibility == Visibility.Visible)
            TimelinePlayheadOffset.X = Math.Clamp(x - 1, 0, Math.Max(0, viewport - 2));
    }

    private void PaintTimelineRangePreview()
    {
        if (TimelineRangePreview is null) return;
        if (timelineDrag is not { Tool: TimelineTool.Range } drag || TimelineDuration <= 0 || TimelineViewportWidth <= 0)
        {
            TimelineRangePreview.Visibility = Visibility.Collapsed;
            return;
        }
        var (first, last) = TimelineSegmentRange(drag.Start, drag.End);
        var scale = TimelineWidth / TimelineDuration;
        var offset = TimelineViewOffset;
        var left = Math.Clamp(timelineStops[first] * scale - offset, 0, TimelineViewportWidth);
        var right = Math.Clamp(timelineStops[last + 1] * scale - offset, 0, TimelineViewportWidth);
        TimelineRangePreview.Visibility = right > left ? Visibility.Visible : Visibility.Collapsed;
        Canvas.SetLeft(TimelineRangePreview, left);
        TimelineRangePreview.Width = Math.Min(Math.Max(1, right - left), TimelineViewportWidth - left);
    }

    private void PaintTimeline()
    {
        var viewport = TimelineViewportWidth;
        if (viewport < 1 || TimelineDuration <= 0 || !ProjectPlaybackRow.IsLoaded ||
            ProjectRecordingPanel.Visibility != Visibility.Visible) return;

        var width = Math.Clamp((int)Math.Ceiling(viewport), 1, 4096);
        if (timelineBitmap?.PixelWidth != width)
        {
            timelineBitmap = new WriteableBitmap(width, WaveformHeight);
            timelinePixels = new uint[width * WaveformHeight];
            TimelineWaveImage.Source = timelineBitmap;
        }
        var dark = TimelineViewport.ActualTheme == ElementTheme.Dark;
        var background = dark ? 0xFF202126u : 0xFFF4F5F8u;
        var pixelsPerSecond = TimelineWidth / TimelineDuration * width / viewport;
        var offset = TimelineViewOffset * width / viewport;
        Array.Fill(timelinePixels, background);
        timelineVisibleClips.Clear();
        var first = PartAt(offset / pixelsPerSecond);
        for (var index = first; index < projectParts.Count; index++)
        {
            var start = timelineStops[index] * pixelsPerSecond - offset;
            if (start >= width) break;
            var end = timelineStops[index + 1] * pixelsPerSecond - offset;
            var left = Math.Clamp((int)Math.Round(start), 0, width - 1);
            var right = Math.Clamp((int)Math.Round(end), left + 1, width);
            var part = projectParts[index];
            var ready = recordedSegments.ContainsKey(part.Key);
            var voice = VoiceColor(part.Settings.Voice);
            var color = 0xFF000000u | (uint)voice.R << 16 | (uint)voice.G << 8 | voice.B;
            var selected = IsTimelinePartSelected(index);
            timelineVisibleClips.Add(new TimelineClip(left, right, start, end, part.Key, color, ready,
                part.Key == renderingPart, selected, index == timelinePlayingPart));
            var clipBackground = BlendTimelineColor(background, color, ready ? 47u : 21u);
            if (selected)
                clipBackground = BlendTimelineColor(clipBackground, dark ? 0xFF589CFFu : 0xFF3271CCu, 57);
            FillWaveRect(left, right, 0, WaveformHeight, clipBackground);
        }

        FillWaveRect(0, width, WaveformMiddle, WaveformMiddle + 1, BlendTimelineColor(background, dark ? 0xFFFFFFFFu : 0xFF000000u, 57));
        DrawTimelineRuler(viewport, offset, pixelsPerSecond, background, dark);
        timelineWaveformRequests.Clear();
        foreach (var clip in timelineVisibleClips)
            PaintTimelineClip(clip, background, dark);
        foreach (var clip in timelineVisibleClips)
        {
            if (clip.Selected) FillWaveRect(clip.Left, clip.Right, 2, 4, dark ? 0xFFB4D2FFu : 0xFF235CB0u);
            if (clip.Playing) FillWaveRect(clip.Left, clip.Right, 4, 6, dark ? 0xFFEAF9FFu : 0xFF21475Du);
            if (clip.Rendering)
            {
                var amber = dark ? 0xFFFFB545u : 0xFF9C5200u;
                FillWaveRect(clip.Left, clip.Right, 0, 3, amber);
                FillWaveRect(clip.Left, clip.Right, WaveformHeight - 3, WaveformHeight, amber);
                FillWaveRect(clip.Left, clip.Left + 1, 0, WaveformHeight, amber);
                FillWaveRect(clip.Right - 1, clip.Right, 0, WaveformHeight, amber);
            }
        }

        using (var buffer = timelineBitmap.PixelBuffer.AsStream())
            buffer.Write(MemoryMarshal.AsBytes(timelinePixels.AsSpan()));
        timelineBitmap.Invalidate();
        PaintTimelineRangePreview();
        PaintTimelinePlayhead();
        StartTimelineWaveformLoad();
    }

    private void PaintTimelineClip(TimelineClip clip, uint background, bool dark)
    {
        var left = clip.Left;
        var right = clip.Right;
        var span = right - left;
        if (clip.Start >= 0 && span > 3)
            FillWaveRect(left, left + 1, 6, WaveformHeight - 2, BlendTimelineColor(background, clip.Voice, 118));
        var ink = dark ? clip.Voice : BlendTimelineColor(clip.Voice, 0xFF111827, 116);
        if (!clip.Ready)
        {
            var hatch = BlendTimelineColor(background, ink, 62);
            for (var x = left; x < right; x++)
                for (var y = 9 + x % 9; y < WaveformHeight - 7; y += 9)
                    timelinePixels[y * timelineBitmap!.PixelWidth + x] = hatch;
            FillWaveRect(left, right, WaveformHeight - 5, WaveformHeight - 3, ink);
            return;
        }

        FillWaveRect(left, right, 0, 1, ink);
        var detailWanted = span >= WaveformDetailWidth;
        var detail = detailWanted ? FindTimelineDetail(clip.Key) : null;
        timelineOverview.TryGetValue(clip.Key, out var overview);
        if (detail is null && (detailWanted || overview is null) &&
            !timelineWaveformUnavailable.Contains(clip.Key))
            timelineWaveformRequests.Add((clip.Key, detailWanted));
        if (detail is null && overview is null) return;
        var duration = clip.End - clip.Start;
        for (var x = left; x < right; x++)
        {
            var start = (x - 0.5 - clip.Start) / duration;
            var end = (x + 0.5 - clip.Start) / duration;
            var peak = detail?.ReadRange(start, end) ?? WaveformPeaks.ReadOverview(overview!, start, end);
            var top = WaveformMiddle - (int)Math.Round(peak.Max * (25.0 / short.MaxValue));
            var bottom = WaveformMiddle - (int)Math.Round(peak.Min * (25.0 / short.MaxValue));
            FillWaveRect(x, x + 1, top, bottom + 1, ink);
        }
    }

    private void DrawTimelineRuler(double viewport, double offset, double pixelsPerSecond, uint background, bool dark)
    {
        var width = timelineBitmap!.PixelWidth;
        var wanted = 80 * width / viewport / pixelsPerSecond;
        var step = TimelineTickIntervals.FirstOrDefault(interval => interval >= wanted);
        if (step == 0) step = 86400 * Math.Ceiling(wanted / 86400);
        var first = Math.Max(0, (long)Math.Ceiling(offset / pixelsPerSecond / step - 1e-8));
        var used = 0;
        var tickColor = BlendTimelineColor(background, dark ? 0xFFFFFFFFu : 0xFF000000u, 36);
        for (var tick = first; ; tick++)
        {
            var seconds = tick * step;
            var x = seconds * pixelsPerSecond - offset;
            if (x >= width || seconds >= TimelineDuration) break;
            var column = Math.Clamp((int)Math.Round(x), 0, width - 1);
            FillWaveRect(column, column + 1, 1, WaveformHeight - 1, tickColor);
            var labelX = x * viewport / width + 4;
            if (labelX > viewport - 52) break;
            if (used == TimelineRuler.Children.Count)
            {
                var label = new TextBlock { FontSize = 11 };
                TimelineRuler.Children.Add(label);
            }
            var text = (TextBlock)TimelineRuler.Children[used++];
            var time = TimeSpan.FromSeconds(seconds);
            var stamp = ClockTime(time);
            if (step < 1) stamp += CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator + $"{time.Milliseconds / 100:0}";
            if (text.Text != stamp) text.Text = stamp;
            text.Visibility = Visibility.Visible;
            Canvas.SetLeft(text, labelX);
            Canvas.SetTop(text, 3);
        }
        for (var i = used; i < TimelineRuler.Children.Count; i++)
            TimelineRuler.Children[i].Visibility = Visibility.Collapsed;
    }

    private void FillWaveRect(int left, int right, int top, int bottom, uint color)
    {
        var width = timelineBitmap!.PixelWidth;
        for (var y = top; y < bottom; y++)
            timelinePixels.AsSpan(y * width + left, right - left).Fill(color);
    }

    private static uint BlendTimelineColor(uint from, uint to, uint weight)
    {
        var inverse = 255 - weight;
        var red = ((from >> 16 & 255) * inverse + (to >> 16 & 255) * weight) / 255;
        var green = ((from >> 8 & 255) * inverse + (to >> 8 & 255) * weight) / 255;
        var blue = ((from & 255) * inverse + (to & 255) * weight) / 255;
        return 0xFF000000 | red << 16 | green << 8 | blue;
    }

    private WaveformPeaks? FindTimelineDetail(string key)
    {
        if (!timelineDetail.TryGetValue(key, out var node)) return null;
        timelineDetailOrder.Remove(node);
        timelineDetailOrder.AddFirst(node);
        return node.Value.Peaks;
    }

    private void StoreTimelineWaveform(string key, WaveformPeaks? peaks, bool detail)
    {
        if (peaks is null)
        {
            timelineWaveformUnavailable.Add(key);
            return;
        }
        timelineOverview[key] = peaks.CreateOverview();
        if (!detail) return;
        RemoveTimelineDetail(key);
        timelineDetail[key] = timelineDetailOrder.AddFirst((key, peaks));
        timelineDetailBytes += peaks.Bytes;
        while (timelineDetailBytes > WaveformCacheBytes)
            RemoveTimelineDetail(timelineDetailOrder.Last!.Value.Key);
    }

    private void RemoveTimelineDetail(string key)
    {
        if (!timelineDetail.Remove(key, out var node)) return;
        timelineDetailBytes -= node.Value.Peaks.Bytes;
        timelineDetailOrder.Remove(node);
    }

    private void ResetTimelineWaveforms()
    {
        waveformProjectRevision++;
        timelineOverview.Clear();
        timelineWaveformUnavailable.Clear();
        timelineWaveformRevisions.Clear();
        timelineDetail.Clear();
        timelineDetailOrder.Clear();
        timelineDetailBytes = 0;
        timelineDrag = null;
        PaintTimelineRangePreview();
        hoveredPart = -1;
    }

    private void ReplaceTimelineWaveform(string key, WaveformPeaks? peaks)
    {
        timelineWaveformRevisions[key] = ++waveformRevision;
        timelineOverview.Remove(key);
        timelineWaveformUnavailable.Remove(key);
        RemoveTimelineDetail(key);
        StoreTimelineWaveform(key, peaks, detail: true);
    }

    private async void StartTimelineWaveformLoad()
    {
        if (timelineWaveformLoading || projectDatabase is not { } database || timelineWaveformRequests.Count == 0) return;
        var revision = waveformRevision;
        var projectRevision = waveformProjectRevision;
        var requests = timelineWaveformRequests.Where(request => request.Detail).Take(WaveformBatchSize).ToList();
        if (requests.Count < WaveformBatchSize)
        {
            // Fill the overview across the visible range even while older WAVs are still being read.
            var overview = timelineWaveformRequests.Where(request => !request.Detail).ToArray();
            var count = Math.Min(overview.Length, WaveformBatchSize - requests.Count);
            for (var index = 0; index < count; index++)
                requests.Add(overview[(int)((index + 0.5) * overview.Length / count)]);
        }
        var keys = requests.Select(request => request.Key).ToArray();
        var token = lifetime.Token;
        timelineWaveformLoading = true;
        try
        {
            var results = await Task.Run(() => database.ReadSegmentWaveforms(keys, token), token);
            if (closed || projectRevision != waveformProjectRevision) return;
            for (var i = 0; i < requests.Count; i++)
            {
                var (key, detail) = requests[i];
                if (timelineWaveformRevisions.GetValueOrDefault(key) <= revision)
                    StoreTimelineWaveform(key, results[i], detail);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(300));
        }
        catch (Exception error) when (error is IOException or SqliteException)
        {
            if (projectRevision == waveformProjectRevision)
                foreach (var key in keys)
                    if (timelineWaveformRevisions.GetValueOrDefault(key) <= revision)
                        timelineWaveformUnavailable.Add(key);
        }
        finally
        {
            timelineWaveformLoading = false;
            QueueTimelinePaint();
        }
    }
}
