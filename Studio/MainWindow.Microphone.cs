using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Media.Capture;
using Windows.Media.MediaProperties;
using Windows.Storage;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

public sealed partial class MainWindow
{
    private readonly Stopwatch micClock = new();
    private MediaCapture? microphone;
    private StorageFile? microphoneDraft;
    private string? microphoneSamplePath;
    private bool changingMicrophone;
    private Action? microphoneChanged;
    private string? microphoneError;
    private bool MicrophoneBusy => changingMicrophone || microphone is not null;

    private async void ToggleMicrophone(object sender, RoutedEventArgs args)
    {
        if (closed || changingMicrophone) return;
        if (microphone is not null)
            await StopMicrophone(keepSample: true);
        else if (IsRawVoiceDraft && !editingVoice && !choosingFile && activeJob is null && setupJob is null)
            await StartMicrophone();
    }

    private async Task StartMicrophone()
    {
        changingMicrophone = true;
        microphoneError = null;
        microphoneChanged?.Invoke();
        StopVoicePreview();
        UpdateActions();
        var capture = new MediaCapture();
        StorageFile? draft = null;
        try
        {
            await capture.InitializeAsync(new MediaCaptureInitializationSettings
            {
                StreamingCaptureMode = StreamingCaptureMode.Audio,
                MediaCategory = MediaCategory.Speech
            });
            if (closed || (Navigation.SelectedItem as PivotItem) != VoicesTab) return;
            Directory.CreateDirectory(voiceTempFolder);
            var folder = await StorageFolder.GetFolderFromPathAsync(voiceTempFolder);
            draft = await folder.CreateFileAsync($"mic-{Guid.NewGuid():N}.m4a");
            if (closed || (Navigation.SelectedItem as PivotItem) != VoicesTab) return;
            await capture.StartRecordToStorageFileAsync(MediaEncodingProfile.CreateM4a(AudioEncodingQuality.High), draft);
            if (closed || (Navigation.SelectedItem as PivotItem) != VoicesTab) return;
            capture.Failed += (_, _) => DispatcherQueue.TryEnqueue(async () =>
            {
                if (closed || microphone != capture) return;
                await StopMicrophone(keepSample: false);
                if (!closed) ShowMicrophoneError(L("MicrophoneFailed"));
            });
            microphone = capture;
            microphoneDraft = draft;
            micClock.Restart();
            ShowMicrophoneRecording(true);
            UpdateMicrophoneTimer();
        }
        catch (UnauthorizedAccessException) { if (!closed) ShowMicrophoneError(L("MicrophoneAccessDenied")); }
        catch (Exception error) { if (!closed) ShowMicrophoneError(L("MicrophoneStartFailed", error.Message)); }
        finally
        {
            if (microphone != capture)
            {
                capture.Dispose();
                DeleteVoiceTempFile(draft?.Path);
            }
            changingMicrophone = false;
            microphoneChanged?.Invoke();
            if (!closed) UpdateActions();
        }
    }

    private async Task StopMicrophone(bool keepSample)
    {
        if (changingMicrophone || microphone is not { } capture) return;
        changingMicrophone = true;
        microphoneChanged?.Invoke();
        UpdateActions();
        micClock.Stop();
        var draft = microphoneDraft;
        try
        {
            await capture.StopRecordAsync();
            if (closed || !keepSample || draft is null) return;
            if (micClock.Elapsed < TimeSpan.FromSeconds(1))
            {
                ShowMicrophoneError(L("MicrophoneTooShort"));
                return;
            }
            var info = await draft.GetBasicPropertiesAsync();
            if (closed) return;
            if (info.Size == 0)
            {
                ShowMicrophoneError(L("MicrophoneFailed"));
                return;
            }
            if (info.Size > ReferenceLimit)
            {
                ShowMicrophoneError(L("ReferenceTooBig"));
                return;
            }
            SetPendingVoiceSample(draft, L("MicrophoneRecorded", ClockTime(micClock.Elapsed)));
            microphoneSamplePath = draft.Path;
        }
        catch (Exception error) { if (!closed && keepSample) ShowMicrophoneError(L("MicrophoneStopFailed", error.Message)); }
        finally
        {
            if (microphone == capture) capture.Dispose();
            microphone = null;
            microphoneDraft = null;
            changingMicrophone = false;
            microphoneChanged?.Invoke();
            if (draft?.Path != microphoneSamplePath) DeleteVoiceTempFile(draft?.Path);
            if (!closed)
            {
                if (draft?.Path != microphoneSamplePath)
                    VoiceSampleName.Text = pendingVoiceSample is { } sample ? sample.Name : L("SampleLength");
                ShowMicrophoneRecording(false);
                UpdateActions();
            }
        }
    }

    private void ShowMicrophoneError(string message)
    {
        microphoneError = message;
        if (microphoneChanged is { } notify) notify();
        else ShowError(message);
    }

    private void ShowMicrophoneRecording(bool recording)
    {
        VoiceRecordIcon.Glyph = recording ? "\uE71A" : "\uE720";
        var title = L(recording ? "StopVoiceRecording" : "RecordVoice");
        ToolTipService.SetToolTip(RecordVoiceButton, title);
        AutomationProperties.SetName(RecordVoiceButton, title);
    }

    private void UpdateMicrophoneTimer()
    {
        if (!micClock.IsRunning || microphone is null) return;
        VoiceSampleName.Text = L("MicrophoneRecording", ClockTime(micClock.Elapsed));
        microphoneChanged?.Invoke();
        if (micClock.Elapsed.TotalSeconds >= 59) _ = StopMicrophone(keepSample: true);
    }

    private void DiscardMicrophoneSample()
    {
        DeleteVoiceTempFile(microphoneSamplePath);
        microphoneSamplePath = null;
    }

    private void PauseVoiceMediaLeavingTab()
    {
        if ((Navigation.SelectedItem as PivotItem) == VoicesTab) return;
        voicePreviewPlayer?.Pause();
        if (microphone is not null && !changingMicrophone) _ = StopMicrophone(keepSample: true);
    }
}
