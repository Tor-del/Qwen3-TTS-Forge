using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

public sealed partial class MainWindow
{
    private Dictionary<string, double> recordedSegments = [];
    private SpeechPart? SelectedPart => selectedPart >= 0 && selectedPart < projectParts.Count ? projectParts[selectedPart] : null;
    private bool renderingProject;
    private bool canPauseProject;
    private TaskCompletionSource? projectPause;
    private TaskCompletionSource? projectRunEnded;
    private CancellationTokenSource? activeSegment;
    private List<SpeechPart>? pendingSegments;
    private readonly Queue<(string Model, double Work, double Seconds)> recentSegmentTimings = new();
    private TimeSpan? segmentStartedAt;
    private (double QueueSeconds, double CurrentSeconds)? projectEstimate;
    private bool confirmingProjectCancel;
    private bool confirmingProjectRestart;
    private bool resettingProjectAudio;
    private TaskCompletionSource? projectExportFinished;
    private string? renderingPart;
    private int readyPartCount;
    private bool AllProjectPartsReady => projectParts.Count > 0 && readyPartCount == projectParts.Count;
    private bool CanRenderProject => !AllProjectPartsReady && projectParts.Count > 0 &&
        projectParts.All(part => recordedSegments.ContainsKey(part.Key) || FindProjectVoice(part.Settings.Voice) is not null);
    private bool CanRequestProjectRegeneration => ProjectEditable && !pendingProjectPlan && !confirmingProjectRestart &&
        AllProjectPartsReady;

    private void ProjectActionBarSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (ProjectCommands is null) return;
        var compact = args.NewSize.Width < 720;
        Grid.SetRow(ProjectCommands, compact ? 1 : 0);
        Grid.SetColumn(ProjectCommands, compact ? 0 : 2);
        Grid.SetColumnSpan(ProjectCommands, compact ? 3 : 1);
    }

    private void UpdateProjectAudioActions()
    {
        var studio = (Navigation.SelectedItem as PivotItem) == StudioTab && project is not null;
        var complete = AllProjectPartsReady;
        SpeakButton.Visibility = renderingProject && canPauseProject || studio && !renderingProject && !complete
            ? Visibility.Visible : Visibility.Collapsed;
        SpeakButton.IsEnabled = renderingProject
            ? canPauseProject && !confirmingProjectCancel && activeJob is { IsCancellationRequested: false }
            : ready && ProjectEditable && !pendingProjectPlan && CanRenderProject;
        var action = renderingProject ? projectPause is null ? "PauseSynthesis" : "ResumeSynthesis" :
            readyPartCount > 0 ? "ContinueSynthesis" : "Generate";
        SpeakButtonText.Text = L(action);
        SpeakButtonIcon.Glyph = action switch { "PauseSynthesis" => "\uE769", "Generate" => "\uE189", _ => "\uE768" };
        AutomationProperties.SetName(SpeakButton, SpeakButtonText.Text);

        RegenerateSegmentButton.Visibility = studio && projectParts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RegenerateProjectButton.Visibility = studio && complete && !renderingProject ? Visibility.Visible : Visibility.Collapsed;
        RegenerateProjectButton.IsEnabled = CanRequestProjectRegeneration;

        ExportProjectButton.Visibility = studio && readyPartCount > 0 && !resettingProjectAudio ? Visibility.Visible : Visibility.Collapsed;
        ExportProjectButton.IsEnabled = CanExportProjectAudio;
        ExportProjectText.Text = L(complete ? "ExportSynthesis" : "ExportReadySegments");
        AutomationProperties.SetName(ExportProjectButton, ExportProjectText.Text);
        var exportStyle = (Style)WindowRoot.Resources[complete && !renderingProject ? "PrimaryProjectActionStyle" : "SecondaryProjectActionStyle"];
        if (ExportProjectButton.Style != exportStyle) ExportProjectButton.Style = exportStyle;
    }

    private void UpdateSegmentSynthesisAction()
    {
        var selected = SegmentSynthesisTarget;
        RegenerateSegmentButton.IsEnabled = selected is not null && CanRequestSegmentSynthesis(selected);
        var action = selected is null ? "RegenerateSegment" : SegmentSynthesisAction(selected);
        RegenerateSegmentText.Text = L(action);
        RegenerateSegmentIcon.Glyph = action == "GenerateSegment" ? "\uE189" : "\uE72C";
        AutomationProperties.SetName(RegenerateSegmentButton, RegenerateSegmentText.Text);
        ToolTipService.SetToolTip(RegenerateSegmentButton, selected is null ? L("ChooseSegmentForSynthesis") : RegenerateSegmentText.Text);
    }

    private SpeechPart? SegmentSynthesisTarget => projectParts.Count == 0 || selectedTimelineParts.Count > 1
        ? null : SelectedPart ?? projectParts[PartAt(timelineCursor)];

    private string SegmentSynthesisAction(SpeechPart part) =>
        recordedSegments.ContainsKey(part.Key) ? "RegenerateSegment" : "GenerateSegment";

    private void RefreshProjectAudio()
    {
        readyPartCount = projectParts.Count(part => recordedSegments.ContainsKey(part.Key));
        UnassignedVoiceWarning.IsOpen = projectParts.Any(part => part.Settings.Voice is null);
        ProjectProgress.Text = projectParts.Count == 0 ? L("NoProjectSegments") :
            L("ProjectSegmentCount", readyPartCount, projectParts.Count);
        RebuildTimeline();
        UpdateActions();
    }

    private void SelectUnassignedText(object sender, RoutedEventArgs args)
    {
        var index = projectParts.FindIndex(part => part.Settings.Voice is null);
        if (index >= 0) MarkSelectedPart(index);
    }

    private void MergeEditorSegments(object sender, RoutedEventArgs args)
    {
        if (!ProjectEditable || pendingProjectPlan || project is null || editorMergeBounds is not { } bounds) return;
        var first = projectParts.First(part => part.Start == bounds.Start);
        project.MergeSegments(bounds.Start, bounds.End, first.Settings);
        QueueProjectSave();
        ReplanProject();
        JobStatus.Text = L("ProjectSegmentsRecalculated");
    }

    private void SplitEditorSegment(object sender, RoutedEventArgs args)
    {
        if (!ProjectEditable || pendingProjectPlan || project is null || editorSplitPosition is not { } position) return;
        if (EditorSplitBounds(position) is not { } bounds || !project.Split(bounds.Start, bounds.End, position)) return;
        QueueProjectSave();
        ReplanProject();
        JobStatus.Text = L("ProjectSegmentSplit");
    }

    private void UpdateEditorSegmentCommands(bool editable)
    {
        editorMergeBounds = editable ? EditorMergeBounds() : null;
        editorSplitPosition = null;
        if (editable && !pendingProjectPlan && (editorHasCaret || selectionLength > 0))
        {
            if (EditorSplitBounds(selectionStart) is not null) editorSplitPosition = selectionStart;
            else if (selectionLength > 0 && EditorSplitBounds(selectionStart + selectionLength) is not null)
                editorSplitPosition = selectionStart + selectionLength;
        }
        MergeSegmentsButton.IsEnabled = editorMergeBounds is not null;
        SplitSegmentButton.IsEnabled = editorSplitPosition is not null;
    }

    private (int Start, int End)? EditorSplitBounds(int position)
    {
        if (project is null) return null;
        var next = BoundaryAtOrAfter(position);
        if (next == 0) return null;
        var previous = projectParts[next - 1];
        if (project.CanSplit(previous.Start, previous.Start + previous.Length, position))
            return (previous.Start, previous.Start + previous.Length);
        if (next < projectParts.Count)
        {
            var part = projectParts[next];
            if (previous.Settings == part.Settings &&
                !project.ManualCuts.Any(cut => cut >= previous.Start + previous.Length && cut <= part.Start) &&
                project.CanSplit(previous.Start, part.Start + part.Length, position))
                return (previous.Start, part.Start + part.Length);
        }
        return null;
    }

    private async void RecalculateProjectSegments(object sender, RoutedEventArgs args)
    {
        if (!ProjectEditable || pendingProjectPlan || project is not { } current || confirmingSegmentRecalculation) return;
        confirmingSegmentRecalculation = true;
        UpdateProjectActions();
        try
        {
            var dialog = CreateDialog("ConfirmRecalculateTitle", L("ConfirmRecalculateMessage"), "RecalculateSegments", "Cancel");
            dialog.DefaultButton = ContentDialogButton.Close;
            AutomationProperties.SetAutomationId(dialog, "RecalculateSegmentsDialog");
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed || project != current ||
                !ProjectEditable || pendingProjectPlan) return;
            if (current.RecalculateSegments()) CommitSegmentChange("ProjectSegmentsRecalculated");
            else JobStatus.Text = L("ProjectSegmentsUnchanged");
        }
        catch (Exception error) { if (!closed) ShowError(error.Message); }
        finally
        {
            confirmingSegmentRecalculation = false;
            if (!closed) UpdateProjectActions();
        }
    }

    private bool confirmingSegmentRecalculation;

    private SpeechPart[] LongSegmentsInSelection()
    {
        var (start, length) = editorMenuSelection;
        return projectParts.Where(part => part.Length > ForgeProject.SegmentLengthLimit &&
            part.Start < start + Math.Max(1, length) && part.Start + part.Length > start).ToArray();
    }

    private void RecalculateSelectedSegments(object sender, RoutedEventArgs args)
    {
        if (!ProjectEditable || pendingProjectPlan || project is null || (!editorHasCaret && editorMenuSelection.Length == 0)) return;
        var selected = LongSegmentsInSelection();
        if (selected.Length == 0) return;
        project.RecalculateLongSegments(selected);
        CommitSegmentChange("SelectedSegmentsRecalculated");
    }

    private void CommitSegmentChange(string status)
    {
        QueueProjectSave();
        ReplanProject();
        JobStatus.Text = L(status);
    }

    private void ToggleProjectPause()
    {
        if (!canPauseProject || activeJob is not { IsCancellationRequested: false }) return;
        if (projectPause is { } paused)
        {
            projectPause = null;
            paused.TrySetResult();
            JobStatus.Text = L("SpeechResuming");
        }
        else
        {
            projectPause = new(TaskCreationOptions.RunContinuationsAsynchronously);
            JobStatus.Text = L("SpeechPausing");
            activeSegment?.Cancel();
        }
        UpdateJobElapsed();
        UpdateActions();
    }

    private async Task WaitForProjectResume(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (projectPause is not { } paused) return;
        jobClock.Stop();
        JobStatus.Text = L("SpeechPaused");
        await paused.Task.WaitAsync(token);
        jobClock.Start();
    }

    private (int Start, int End)? EditorMergeBounds()
    {
        if (pendingProjectPlan || project is null) return null;
        int first, last;
        if (selectedTimelineParts.Count > 1)
        {
            first = selectedTimelineParts.Min();
            last = selectedTimelineParts.Max();
            if (last >= projectParts.Count || last - first + 1 != selectedTimelineParts.Count) return null;
        }
        else
        {
            if (selectionLength == 0) return null;
            var end = selectionStart + selectionLength;
            first = projectParts.FindIndex(part => part.Start + part.Length > selectionStart && part.Start < end);
            if (first < 0) return null;
            last = first;
            while (last + 1 < projectParts.Count && projectParts[last + 1].Start < end) last++;
        }
        if (first == last) return null;
        for (var index = first; index < last; index++)
            if (projectParts[index].Settings != projectParts[index + 1].Settings) return null;
        return (projectParts[first].Start, projectParts[last].Start + projectParts[last].Length);
    }

    private async void RegenerateSegment(object sender, RoutedEventArgs args)
    {
        if (SegmentSynthesisTarget is { } target) await RegeneratePart(target);
    }

    private bool CanRequestSegmentSynthesis(SpeechPart part) => !pendingProjectPlan && !confirmingProjectCancel && !confirmingProjectRestart &&
        (ProjectEditable || renderingProject && canPauseProject && renderingPart != part.Key &&
            activeJob is { IsCancellationRequested: false });

    private async Task RegeneratePart(SpeechPart target)
    {
        if (!CanRequestSegmentSynthesis(target)) return;
        if (FindProjectVoice(target.Settings.Voice) is null)
        {
            MarkSelectedPart(projectParts.IndexOf(target));
            ShowError(L("RegenerationVoiceRequired"));
            return;
        }
        if (!ready)
        {
            ShowError(L("RegenerationEngineRequired"));
            return;
        }
        if (pendingSegments is not { } queue) { await RenderProject(target); return; }
        var index = renderingPart is null ? 0 : 1;
        var existing = queue.FindIndex(index, part => part.Key == target.Key);
        if (existing >= 0) queue.RemoveAt(existing);
        queue.Insert(index, target);
        UpdateProjectEstimate();
        JobStatus.Text = L("RegenerationQueued", projectParts.IndexOf(target) + 1);
        RebuildTimeline();
    }

    private async void ClearProjectAudio(object sender, RoutedEventArgs args)
    {
        if (projectDatabase is not { } database || !CanRequestProjectClear) return;
        var active = renderingProject;
        confirmingProjectCancel = true;
        UpdateActions();
        try
        {
            var dialog = CreateDialog(active ? "ClearSynthesisTitle" : "ClearAudioTitle",
                L(active ? "ClearSynthesisPrompt" : "ClearAudioPrompt"), active ? "ClearSynthesis" : "ClearAudio", "KeepSynthesis");
            dialog.DefaultButton = ContentDialogButton.None;
            dialog.PrimaryButtonStyle = (Style)WindowRoot.Resources["DestructivePrimaryButtonStyle"];
            dialog.Resources["AccentButtonBackgroundPointerOver"] = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                Windows.UI.Color.FromArgb(255, 170, 35, 29));
            dialog.Resources["AccentButtonBackgroundPressed"] = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                Windows.UI.Color.FromArgb(255, 144, 28, 23));
            AutomationProperties.SetAutomationId(dialog, "ClearSynthesisDialog");
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed || projectDatabase != database) return;
            if (activeJob is { } job && projectRunEnded is { } ended)
            {
                JobStatus.Text = L("SpeechCanceling");
                job.Cancel();
                await ended.Task;
            }
            if (closed) return;
            await ClearRecordedProjectAudio(database);
            if (closed) return;
            JobStatus.Text = L(active ? "ProjectSynthesisCleared" : "ProjectAudioCleared");
        }
        catch (Exception error) { if (!closed) ShowError(error.Message); }
        finally
        {
            confirmingProjectCancel = false;
            if (!closed) UpdateActions();
        }
    }

    private async Task ClearRecordedProjectAudio(ProjectFiles database)
    {
        ReleaseProjectMedia();
        await Task.Run(database.ClearSegments);
        if (closed) return;
        recordedSegments.Clear();
        ResetTimelineWaveforms();
        timelineCursor = 0;
        RefreshProjectAudio();
    }

    private async void RegenerateProject(object sender, RoutedEventArgs args)
    {
        if (!CanRequestProjectRegeneration || projectDatabase is not { } database) return;
        var missingVoice = FirstSegmentWithoutSynthesisVoice();
        var blocker = RegenerationBlocker(missingVoice);
        confirmingProjectRestart = true;
        UpdateActions();
        ContentDialogResult result;
        try
        {
            var prompt = L("RegenerateProjectPrompt");
            if (blocker is not null) prompt += $"\n\n{blocker}";
            var dialog = CreateDialog("RegenerateProjectTitle", prompt, "RegenerateProject", "Cancel");
            dialog.DefaultButton = ContentDialogButton.Close;
            dialog.PrimaryButtonStyle = (Style)WindowRoot.Resources["DestructivePrimaryButtonStyle"];
            dialog.IsPrimaryButtonEnabled = blocker is null;
            if (missingVoice >= 0) dialog.SecondaryButtonText = L("FindMissingVoiceSegment");
            AutomationProperties.SetAutomationId(dialog, "RegenerateProjectDialog");
            result = await dialog.ShowAsync();
        }
        catch (Exception error)
        {
            if (!closed) ShowError(error.Message);
            return;
        }
        finally
        {
            confirmingProjectRestart = false;
            if (!closed) UpdateActions();
        }
        if (closed || projectDatabase != database || !CanRequestProjectRegeneration) return;
        if (result == ContentDialogResult.Secondary)
        {
            MarkSelectedPart(FirstSegmentWithoutSynthesisVoice());
            return;
        }
        if (result != ContentDialogResult.Primary) return;
        if (RegenerationBlocker(FirstSegmentWithoutSynthesisVoice()) is { } currentBlocker)
            ShowError(currentBlocker);
        else await RenderProject(restart: true);
    }

    private int FirstSegmentWithoutSynthesisVoice() => projectParts.FindIndex(part => FindProjectVoice(part.Settings.Voice) is null);

    private string? RegenerationBlocker(int missingVoice)
    {
        if (missingVoice >= 0) return L("RegenerationVoiceRequired");
        if (!ready) return L("RegenerationEngineRequired");
        return projectParts.Any(part => checkpoints.TryGetValue(ModelId(VoiceClone, part.Settings.Compact), out var source) && source is null)
            ? L("RegenerationModelsRequired") : null;
    }

    private async Task RenderProject(SpeechPart? regenerate = null, bool restart = false)
    {
        if (!ready || !ProjectEditable || pendingProjectPlan || project is null || projectDatabase is null || !SaveProjectChanges()) return;
        var wasComplete = AllProjectPartsReady;
        List<SpeechPart> pending = regenerate is not null ? [regenerate] :
            restart ? [..projectParts] : projectParts.Where(part => !recordedSegments.ContainsKey(part.Key)).ToList();
        if (pending.Count == 0) return;
        if (pending.Any(part => FindProjectVoice(part.Settings.Voice) is null))
        {
            ShowError(L("ProjectVoicesRequired"));
            return;
        }
        var database = projectDatabase;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = cancellation.Token;
        activeJob = cancellation;
        renderingProject = true;
        canPauseProject = !restart;
        resettingProjectAudio = restart;
        pendingSegments = pending;
        recentSegmentTimings.Clear();
        projectEstimate = null;
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        projectRunEnded = ended;
        SetBusy(true);
        Progress.IsIndeterminate = false;
        Notice.IsOpen = false;
        SpeechRecording? completed = null;
        try
        {
            if (restart)
            {
                JobStatus.Text = L("PreparingRegeneration");
                await ClearRecordedProjectAudio(database);
                if (closed) return;
                resettingProjectAudio = false;
                canPauseProject = true;
                UpdateActions();
            }
            string? reference = null;
            Guid? lastVoice = null;
            while (true)
            {
                await WaitForProjectResume(token);
                if (pending.Count == 0) break;
                var part = pending[0];
                using var segment = CancellationTokenSource.CreateLinkedTokenSource(token);
                activeSegment = segment;
                var segmentToken = segment.Token;
                var voice = FindProjectVoice(part.Settings.Voice)!;
                var rendered = regenerate is null ? readyPartCount : 0;
                var total = regenerate is null ? projectParts.Count : 1;
                Progress.Value = 100.0 * rendered / total;
                JobStatus.Text = L("RenderingSegment", rendered + 1, total, voice.Name);
                renderingPart = part.Key;
                RebuildTimeline();
                UpdateSegmentSynthesisAction();
                var startedAt = jobClock.Elapsed;
                segmentStartedAt = startedAt;
                try
                {
                    if (lastVoice != voice.Id)
                    {
                        if (library is not null && localProjectVoices.Any(local => local.Id == voice.Id) &&
                            File.Exists(library.SamplePath(voice)))
                            reference = await EncodeVoiceReference(library.SamplePath(voice), segmentToken);
                        else
                            reference = await Task.Run(() => Convert.ToBase64String(database.ReadVoice(voice.Id)), segmentToken);
                        lastVoice = voice.Id;
                    }
                    var audio = await RenderPart(part, voice, reference!, segmentToken);
                    segmentToken.ThrowIfCancellationRequested();
                    if (audio is null) return;
                    var (duration, peaks) = await Task.Run(() =>
                    {
                        segmentToken.ThrowIfCancellationRequested();
                        return (database.AddSegment(part.Key, audio), WaveformPeaks.Read(audio));
                    }, segmentToken);
                    if (closed) return;
                    recordedSegments[part.Key] = duration;
                    ReplaceTimelineWaveform(part.Key, peaks);
                    pending.RemoveAt(0);
                    RecordSegmentTiming(part, jobClock.Elapsed - startedAt);
                }
                catch (Exception) when (segment.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    // Keep the interrupted segment queued for a fresh attempt.
                }
                finally
                {
                    activeSegment = null;
                    renderingPart = null;
                    segmentStartedAt = null;
                    if (!closed) RefreshProjectAudio();
                }
            }
            canPauseProject = false;
            pendingSegments = null;
            UpdateProjectEstimate();
            UpdateActions();
            var completedTrack = AllProjectPartsReady && (regenerate is null || !wasComplete);
            if (completedTrack && history is not null)
            {
                JobStatus.Text = L("Encoding");
                Progress.IsIndeterminate = true;
                var output = Path.Combine(Path.GetTempPath(), $"forge-{Guid.NewGuid():N}.wav");
                try
                {
                    await JoinProjectAudio(database, projectParts.ToArray(), output, token);
                    await using var audio = File.OpenRead(output);
                    completed = await history.AddAsync(Guid.NewGuid(), project.Text, "wav", audio, jobClock, token);
                    if (closed) return;
                    AddHistoryCard(completed);
                }
                finally { File.Delete(output); }
            }
            JobStatus.Text = L(completedTrack ? "AudioReady" : "SegmentGenerated");
        }
        catch (Exception error) when (error is OperationCanceledException || token.IsCancellationRequested)
        {
            if (!closed) JobStatus.Text = L("ProjectSpeechCanceled");
        }
        catch (Exception error)
        {
            if (!closed)
            {
                JobStatus.Text = L("SpeechFailed");
                ShowError(error.Message);
            }
        }
        finally
        {
            activeJob = null;
            renderingPart = null;
            renderingProject = false;
            canPauseProject = false;
            resettingProjectAudio = false;
            projectPause = null;
            pendingSegments = null;
            segmentStartedAt = null;
            projectEstimate = null;
            projectRunEnded = null;
            ended.TrySetResult();
            if (!closed)
            {
                SetBusy(false);
                RefreshProjectAudio();
            }
        }
        if (!closed && completed is not null && !confirmingProjectCancel)
        {
            try
            {
                while (projectExportFinished is { } export) await export.Task;
                if (closed || projectDatabase != database || !AllProjectPartsReady || confirmingProjectCancel || renderingProject) return;
                var dialog = CreateDialog("SpeechCompletedTitle", L("SpeechCompletedMessage", ClockTime(completed.GenerationTime)),
                    "Listen", "CloseDialog");
                dialog.SecondaryButtonText = L("ExportProjectAudio");
                dialog.IsSecondaryButtonEnabled = CanExportProjectAudio;
                AutomationProperties.SetAutomationId(dialog, "SpeechCompletedDialog");
                var result = await dialog.ShowAsync();
                if (closed || projectDatabase != database) return;
                if (result == ContentDialogResult.Primary) StartProjectAt(0);
                else if (result == ContentDialogResult.Secondary) await ExportProjectAudio();
            }
            catch (Exception error) { if (!closed) ShowError(error.Message); }
        }
    }

    // Text length approximates synthesis work. The extra weight allows for per-segment overhead.
    private static double SegmentWork(SpeechPart part) => part.Length + 40.0;

    private void RecordSegmentTiming(SpeechPart part, TimeSpan elapsed)
    {
        if (recentSegmentTimings.Count == 8) recentSegmentTimings.Dequeue();
        recentSegmentTimings.Enqueue((ModelId(VoiceClone, part.Settings.Compact),
            SegmentWork(part), elapsed.TotalSeconds));
        segmentStartedAt = null;
        UpdateProjectEstimate();
    }

    private void UpdateProjectEstimate()
    {
        projectEstimate = null;
        if (pendingSegments is { Count: > 0 } pending && recentSegmentTimings.Count > 0)
        {
            var average = recentSegmentTimings.Sum(timing => timing.Seconds) / recentSegmentTimings.Sum(timing => timing.Work);
            var byModel = recentSegmentTimings.GroupBy(timing => timing.Model).ToDictionary(group => group.Key,
                group => group.Sum(timing => timing.Seconds) / group.Sum(timing => timing.Work));
            double Estimate(SpeechPart part) =>
                SegmentWork(part) * byModel.GetValueOrDefault(ModelId(VoiceClone, part.Settings.Compact), average);

            projectEstimate = (pending.Sum(Estimate), Estimate(pending[0]));
        }
        UpdateJobElapsed();
    }

    private TimeSpan? EstimatedProjectTimeLeft()
    {
        if (projectEstimate is not { } estimate) return null;
        var spent = projectPause is null && segmentStartedAt is { } start
            ? Math.Min(estimate.CurrentSeconds, (jobClock.Elapsed - start).TotalSeconds) : 0;
        return TimeSpan.FromSeconds(Math.Max(1, Math.Ceiling(estimate.QueueSeconds - spent)));
    }

    private async Task<byte[]?> RenderPart(SpeechPart part, SavedVoice voice, string reference, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "studio/speech");
        request.Headers.Add("X-Qwen-Job-Id", Guid.NewGuid().ToString());
        request.Content = JsonContent.Create(new
        {
            model = ModelId(VoiceClone, part.Settings.Compact),
            input = part.Text,
            language = part.Settings.Language,
            reference_audio = reference,
            reference_text = voice.Transcript,
            response_format = "wav",
            speed = part.Settings.Speed
        });
        using var response = await engine.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if ((int)response.StatusCode == 499) throw new OperationCanceledException(token);
        return await CheckSpeechResponse(response, token) ? await response.Content.ReadAsByteArrayAsync(token) : null;
    }

    private bool CanRequestProjectClear => !choosingFile && !confirmingProjectCancel && !confirmingProjectRestart && !resettingProjectAudio &&
        (renderingProject ? activeJob is { IsCancellationRequested: false } : ProjectEditable && !pendingProjectPlan && readyPartCount > 0);

    private bool CanExportRecordedAudio => !pendingProjectPlan && !confirmingProjectRestart && paths?.Ffmpeg is not null &&
        (ProjectEditable || renderingProject && canPauseProject && !choosingFile && !confirmingProjectCancel &&
            activeJob is { IsCancellationRequested: false });

    private bool CanExportProjectAudio => readyPartCount > 0 && CanExportRecordedAudio;

    private bool CanExportSegments(IReadOnlyList<SpeechPart> segments) => CanExportRecordedAudio &&
        segments.Count > 0 && segments.All(part => projectParts.Contains(part) && recordedSegments.ContainsKey(part.Key));

    private async void ExportProject(object sender, RoutedEventArgs args) => await ExportProjectAudio();

    private async Task ExportProjectAudio(IReadOnlyList<SpeechPart>? segments = null)
    {
        if (!(segments is null ? CanExportProjectAudio : CanExportSegments(segments)) ||
            projectDatabase is not { } database || project is null) return;
        var parts = segments?.ToArray() ?? projectParts.Where(part => recordedSegments.ContainsKey(part.Key)).ToArray();
        var name = segments is null
            ? parts.Length == projectParts.Count ? project.Title : L("PartialProjectExportName", project.Title)
            : segments.Count == 1 ? L("SegmentExportName", project.Title, projectParts.IndexOf(segments[0]) + 1)
                : L("SelectedSegmentsExportName", project.Title);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        projectExportFinished = finished;
        choosingFile = true;
        UpdateActions();
        try
        {
            var title = string.Join("-", name.Split(Path.GetInvalidFileNameChars())).Trim(' ', '.');
            var picker = new FileSavePicker { SuggestedFileName = title.Length > 0 ? title : "qwen" };
            foreach (var format in new[] { "wav", "mp3", "flac" }) picker.FileTypeChoices.Add(format.ToUpperInvariant(), ["." + format]);
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var target = await picker.PickSaveFileAsync();
            if (target is null || closed) return;
            var path = target.Path;
            var stage = path + $".{Guid.NewGuid():N}" + Path.GetExtension(path);
            try
            {
                if (!renderingProject) JobStatus.Text = L("Encoding");
                await JoinProjectAudio(database, parts, stage, lifetime.Token);
                if (closed) return;
                File.Move(stage, path, overwrite: true);
                if (!renderingProject) JobStatus.Text = L("SavedAs", target.Name);
            }
            finally { File.Delete(stage); }
        }
        catch (OperationCanceledException) when (closed) { }
        catch (Exception error) { if (!closed) ShowError(error.Message); }
        finally
        {
            choosingFile = false;
            projectExportFinished = null;
            finished.TrySetResult();
            if (!closed) UpdateActions();
        }
    }

    private async Task JoinProjectAudio(ProjectFiles database, IReadOnlyList<SpeechPart> parts, string destination, CancellationToken token)
    {
        var ffmpeg = paths!.Ffmpeg!;
        await Task.Run(async () =>
        {
            var tmp = Directory.CreateTempSubdirectory("forge-audio-").FullName;
            var list = Path.Combine(tmp, "concat.txt");
            try
            {
                var lines = new string[parts.Count];
                for (var index = 0; index < parts.Count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var name = $"{index}.wav";
                    await File.WriteAllBytesAsync(Path.Combine(tmp, name), database.ReadSegment(parts[index].Key), token);
                    lines[index] = $"file '{name}'";
                }
                await File.WriteAllLinesAsync(list, lines, token);
                var info = new ProcessStartInfo(ffmpeg)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
                };
                var encoder = Path.GetExtension(destination).ToLowerInvariant() switch
                {
                    ".mp3" => "libmp3lame",
                    ".flac" => "flac",
                    ".wav" => "pcm_s16le",
                    _ => throw new IOException(L("AudioJoinFailed"))
                };
                foreach (var argument in new[] { "-nostdin", "-hide_banner", "-loglevel", "error", "-f", "concat",
                    "-safe", "1", "-i", list, "-vn", "-c:a", encoder, destination })
                    info.ArgumentList.Add(argument);
                using var process = Process.Start(info) ?? throw new IOException(L("AudioJoinFailed"));
                var errors = process.StandardError.ReadToEndAsync();
                try { await process.WaitForExitAsync(token); }
                catch (OperationCanceledException)
                {
                    if (!process.HasExited) process.Kill();
                    await process.WaitForExitAsync();
                    throw;
                }
                if (process.ExitCode != 0 || !File.Exists(destination) || new FileInfo(destination).Length == 0)
                    throw new IOException(L("AudioJoinFailed") + " " + await errors);
                token.ThrowIfCancellationRequested();
            }
            finally
            {
                foreach (var file in Directory.EnumerateFiles(tmp)) File.Delete(file);
                Directory.Delete(tmp);
            }
        }, token);
    }
}
