using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

public sealed partial class MainWindow
{
    private sealed record VoicePreviewRequest(string Model, string Text, string Language, string? Instructions = null,
        string? Speaker = null, string? ReferencePath = null, string? ReferenceText = null, double Speed = 1);

    private readonly string voiceTempFolder = Path.Combine(Path.GetTempPath(), $"qwen-voice-{Guid.NewGuid():N}");
    private string? voiceExample;
    private string? renderedVoicePath;
    private VoicePreviewRequest? renderedVoiceRequest;
    private MediaPlayer? voicePreviewPlayer;
    private MediaSource? voicePreviewSource;
    private string? voicePlayingPath;
    private bool updatingVoiceSeek;
    private bool scrubbingVoiceSeek;
    private bool IsRawVoiceDraft => SelectedVoice is null && VoiceSource?.SelectedIndex is 0 or -1;

    private string VoicePreviewLanguage => (VoiceLanguage?.SelectedItem as ComboBoxItem)?.Tag as string ?? "Auto";

    private void InitializeVoiceSeek()
    {
        VoiceSeek.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => scrubbingVoiceSeek = true), true);
        VoiceSeek.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => scrubbingVoiceSeek = false), true);
        VoiceSeek.PointerCaptureLost += (_, _) => scrubbingVoiceSeek = false;
    }

    private void SetVoiceExample(bool force)
    {
        if (VoicePreviewText is null) return;
        var replace = force || string.IsNullOrWhiteSpace(VoicePreviewText.Text) || VoicePreviewText.Text == voiceExample;
        voiceExample = VoiceExampleSentence(VoicePreviewLanguage);
        if (replace) VoicePreviewText.Text = voiceExample;
    }

    private static string VoiceExampleSentence(string language)
    {
        if (language == "Auto") language = Localization.Language == "ru-RU" ? "Russian" : "English";
        return language switch
        {
            "Russian" => "Сегодня ясное утро. Я открыл окно и услышал, как в саду поют птицы.",
            "Chinese" => "今天早晨天气晴朗。我打开窗户，听见花园里有鸟在唱歌。",
            "Japanese" => "今日は晴れた朝です。窓を開けると、庭から鳥のさえずりが聞こえました。",
            "Korean" => "오늘은 맑은 아침입니다. 창문을 열자 정원에서 새들이 지저귀는 소리가 들렸습니다.",
            "German" => "Heute ist ein klarer Morgen. Ich öffnete das Fenster und hörte die Vögel im Garten singen.",
            "French" => "Ce matin, le ciel est dégagé. J’ai ouvert la fenêtre et entendu les oiseaux chanter dans le jardin.",
            "Portuguese" => "A manhã está clara. Abri a janela e ouvi os pássaros cantando no jardim.",
            "Spanish" => "Esta mañana está despejada. Abrí la ventana y oí cantar a los pájaros en el jardín.",
            "Italian" => "Questa mattina il cielo è sereno. Ho aperto la finestra e ho sentito gli uccelli cantare in giardino.",
            _ => "It is a clear morning. I opened the window and heard birds singing in the garden."
        };
    }

    private void VoicePreviewLanguageChanged(object sender, SelectionChangedEventArgs args)
    {
        SetVoiceExample(force: false);
        StopVoicePreview();
    }

    private void VoicePreviewParametersChanged(object sender, RoutedEventArgs args) => StopVoicePreview();

    private VoicePreviewRequest? BuildVoicePreviewRequest()
    {
        var text = VoicePreviewText.Text.Trim();
        if (text.EnumerateRunes().Count() is 0 or > 280)
        {
            ShowError(L("VoicePreviewRequired"));
            return null;
        }
        var language = VoicePreviewLanguage;
        if (SelectedVoice is { } selected && library is not null)
        {
            var synthesis = ReadVoiceSynthesis();
            return new(CloneModel(synthesis.Compact, synthesis.RussianStress), text, synthesis.RussianStress ? "Russian" : language,
                ReferencePath: library.SamplePath(selected), ReferenceText: ReadVoiceTranscript(), Speed: synthesis.Speed);
        }

        var fromPreset = VoiceSource.SelectedIndex == 2;
        var instructions = VoiceDescription.Text.Trim();
        if (!fromPreset && instructions.Length == 0)
        {
            ShowError(L("DescriptionRequired"));
            return null;
        }
        return new(fromPreset ? CustomVoice : VoiceDesign, text, language, instructions,
            fromPreset ? PresetVoice.SelectedItem as string : null);
    }

    private static async Task<string> EncodeVoiceReference(string path, CancellationToken token)
    {
        using var file = File.OpenRead(path);
        if (file.Length > ReferenceLimit)
            throw new InvalidOperationException(L("ReferenceTooBig"));
        var bytes = new byte[(int)file.Length];
        await file.ReadExactlyAsync(bytes, token);
        return Convert.ToBase64String(bytes);
    }

    private async Task<string?> GenerateVoicePreview(VoicePreviewRequest selected)
    {
        if (renderedVoiceRequest == selected && renderedVoicePath is { } cached && File.Exists(cached))
            return cached;
        if (!ready) return null;
        StopVoicePreview();
        var id = Guid.NewGuid();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = cancellation.Token;
        activeJob = cancellation;
        SetBusy(true);
        JobStatus.Text = L("VoiceCreating");
        var progress = WatchProgress(id, token);
        var path = Path.Combine(voiceTempFolder, $"{id:N}.wav");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "studio/speech")
            {
                Content = JsonContent.Create(new
                {
                    model = selected.Model, input = selected.Text, instructions = selected.Instructions,
                    voice = selected.Speaker, language = selected.Language, response_format = "wav",
                    reference_audio = selected.ReferencePath is { } reference ? await EncodeVoiceReference(reference, token) : null,
                    reference_text = selected.ReferenceText, speed = selected.Speed
                })
            };
            request.Headers.Add("X-Qwen-Job-Id", id.ToString());
            using var response = await engine.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (!await CheckSpeechResponse(response, token)) return null;
            Directory.CreateDirectory(voiceTempFolder);
            await using (var file = File.Create(path))
                await response.Content.CopyToAsync(file, token);
            token.ThrowIfCancellationRequested();
            renderedVoiceRequest = selected;
            renderedVoicePath = path;
            JobStatus.Text = L("AudioReady");
            return path;
        }
        catch (OperationCanceledException)
        {
            if (!closed) JobStatus.Text = L("SpeechCanceled");
            return null;
        }
        catch
        {
            if (!closed) JobStatus.Text = L("VoiceCreateFailed");
            throw;
        }
        finally
        {
            cancellation.Cancel();
            await progress;
            activeJob = null;
            if (path != renderedVoicePath) DeleteVoiceTempFile(path);
            if (!closed) SetBusy(false);
        }
    }

    private async void PlayVoicePreview(object sender, RoutedEventArgs args)
    {
        if (editingVoice || closed || MicrophoneBusy) return;
        if (voicePreviewPlayer?.PlaybackSession.PlaybackState is MediaPlaybackState.Playing or MediaPlaybackState.Buffering)
        {
            voicePreviewPlayer.Pause();
            UpdateVoicePlayback();
            return;
        }
        editingVoice = true;
        UpdateActions();
        try
        {
            string? path;
            if (IsRawVoiceDraft)
                path = pendingVoiceSample?.Path;
            else if (BuildVoicePreviewRequest() is { } request)
                path = await GenerateVoicePreview(request);
            else
                return;
            if (path is null || closed) return;
            if (path != voicePlayingPath || voicePreviewPlayer is null)
            {
                ReleaseVoicePlayback();
                var file = await StorageFile.GetFileFromPathAsync(path);
                if (closed) return;
                var player = new MediaPlayer { AutoPlay = false, Volume = PlayerVolume };
                player.CommandManager.IsEnabled = false;
                player.MediaFailed += (_, _) => DispatcherQueue.TryEnqueue(() =>
                {
                    if (closed || voicePreviewPlayer != player) return;
                    ReleaseVoicePlayback();
                    ShowError(L("VoicePlaybackFailed"));
                });
                voicePreviewPlayer = player;
                voicePreviewSource = MediaSource.CreateFromStorageFile(file);
                player.Source = voicePreviewSource;
                voicePlayingPath = path;
            }
            if ((Navigation.SelectedItem as PivotItem) == VoicesTab) voicePreviewPlayer.Play();
            UpdateVoicePlayback();
        }
        catch (Exception error) { if (!closed) ShowError(error.Message); }
        finally
        {
            editingVoice = false;
            if (!closed) UpdateActions();
        }
    }

    private void SeekVoicePreview(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (!updatingVoiceSeek && voicePreviewPlayer?.PlaybackSession is { CanSeek: true } session)
            session.Position = TimeSpan.FromSeconds(args.NewValue);
    }

    private void StopVoicePlayback(object sender, RoutedEventArgs args)
    {
        ReleaseVoicePlayback();
        UpdateVoiceActions();
    }

    private void UpdateVoicePlayback()
    {
        if (VoiceSeek is null) return;
        var session = voicePreviewPlayer?.PlaybackSession;
        var playing = session?.PlaybackState is MediaPlaybackState.Playing or MediaPlaybackState.Buffering;
        var glyph = playing ? "\uE769" : "\uE768";
        if (VoicePlayIcon.Glyph != glyph)
        {
            VoicePlayIcon.Glyph = glyph;
            var label = L(playing ? "PauseRecording" : "PlayRecording");
            ToolTipService.SetToolTip(VoicePlayButton, label);
            AutomationProperties.SetName(VoicePlayButton, label);
        }
        updatingVoiceSeek = true;
        VoiceSeek.IsEnabled = session is { CanSeek: true } && session.NaturalDuration > TimeSpan.Zero;
        VoiceSeek.Maximum = Math.Max(0.1, session?.NaturalDuration.TotalSeconds ?? 0);
        if (!scrubbingVoiceSeek)
            VoiceSeek.Value = Math.Clamp(session?.Position.TotalSeconds ?? 0, 0, VoiceSeek.Maximum);
        updatingVoiceSeek = false;
        VoicePosition.Text = session is null || session.NaturalDuration <= TimeSpan.Zero ? "00:00 / –"
            : $"{ClockTime(session.Position)} / {ClockTime(session.NaturalDuration)}";
    }

    private void ReleaseVoicePlayback()
    {
        if (voicePreviewPlayer is { } player)
        {
            voicePreviewPlayer = null;
            player.Source = null;
            player.Dispose();
        }
        voicePreviewSource?.Dispose();
        voicePreviewSource = null;
        voicePlayingPath = null;
        scrubbingVoiceSeek = false;
        if (!closed)
        {
            if (VoiceStopButton is not null) VoiceStopButton.IsEnabled = false;
            UpdateVoicePlayback();
        }
    }

    private void StopVoicePreview()
    {
        ReleaseVoicePlayback();
        DeleteVoiceTempFile(renderedVoicePath);
        renderedVoicePath = null;
        renderedVoiceRequest = null;
    }

    private static void DeleteVoiceTempFile(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void CloseVoiceMedia()
    {
        StopVoicePreview();
        microphone?.Dispose();
        microphone = null;
        DiscardMicrophoneSample();
        if (!Directory.Exists(voiceTempFolder)) return;
        try { Directory.Delete(voiceTempFolder, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
