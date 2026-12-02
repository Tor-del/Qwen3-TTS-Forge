using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

public sealed partial class MainWindow
{
    private async Task<StorageFile?> ChooseOutput(string name, string extension, string label)
    {
        var sanitized = string.Join("-", name.Split(Path.GetInvalidFileNameChars())).Trim(' ', '.');
        var picker = new FileSavePicker { SuggestedFileName = sanitized.Length == 0 ? "qwen" : sanitized };
        picker.FileTypeChoices.Add(label, [extension]);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        return await picker.PickSaveFileAsync();
    }

    private async void ImportVoiceArchive(object sender, RoutedEventArgs args)
    {
        if (choosingFile || editingVoice || MicrophoneBusy) return;
        choosingFile = true;
        UpdateActions();
        try
        {
            var file = await OpenFile(".q3fv");
            if (file is not null && !closed) await ImportVoiceArchiveFile(file.Path);
        }
        catch (Exception error) { if (!closed) ShowError(error.Message); }
        finally { choosingFile = false; if (!closed) UpdateActions(); }
    }

    private async Task ImportVoiceArchiveFile(string path)
    {
        if (library is null || closed) return;
        Navigation.SelectedItem = VoicesTab;
        var voice = await VoiceArchive.Import(path, library, async name =>
        {
            var dialog = CreateDialog("ImportArchive", L("ConfirmVoiceArchive", name), "ImportArchive", "Cancel");
            dialog.DefaultButton = ContentDialogButton.Close;
            return await dialog.ShowAsync() == ContentDialogResult.Primary && !closed;
        }, lifetime.Token);
        if (voice is not null && !closed)
        {
            RefreshVoices(voice.Id);
            JobStatus.Text = L("VoiceSaved", voice.Name);
        }
    }

    private async void ExportVoiceArchive(object sender, RoutedEventArgs args)
    {
        if (library is null || choosingFile || editingVoice || MicrophoneBusy || activeJob is not null) return;
        var voice = SelectedVoice;
        var synthesis = ReadVoiceSynthesis();
        var transcript = ReadVoiceTranscript();
        var name = voice?.Name ?? VoiceName.Text.Trim();
        if (name.Length == 0) { ShowError(L("VoiceNameRequired")); return; }
        choosingFile = true;
        editingVoice = true;
        UpdateActions();
        try
        {
            var file = await ChooseOutput(name, ".q3fv", L("VoiceArchiveType"));
            if (file is null || closed) return;
            string? path;
            if (voice is not null)
            {
                path = library.SamplePath(voice);
                voice = voice with { Synthesis = synthesis, Transcript = transcript };
            }
            else if (IsRawVoiceDraft && pendingVoiceSample is { } sample)
            {
                path = sample.Path;
                voice = new(Guid.Empty, name, transcript, sample.FileType.ToLowerInvariant(), null, VoiceApiAvailable.IsChecked == true, synthesis);
            }
            else if (BuildVoicePreviewRequest() is { } request)
            {
                path = await GenerateVoicePreview(request);
                voice = new(Guid.Empty, name, request.Text, ".wav", request.Instructions, VoiceApiAvailable.IsChecked == true, synthesis);
            }
            else return;
            if (path is null || closed) return;
            await VoiceArchive.Export(file.Path, voice, path, lifetime.Token);
            if (!closed) JobStatus.Text = L("SavedAs", file.Name);
        }
        catch (Exception error) { if (!closed) ShowError(error.Message); }
        finally { choosingFile = editingVoice = false; if (!closed) UpdateActions(); }
    }
}
