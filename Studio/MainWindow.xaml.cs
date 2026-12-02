using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

public sealed partial class MainWindow : Window
{
    private const string CustomVoice = "qwen3-tts-customvoice";
    private const string VoiceDesign = "qwen3-tts-voicedesign";
    private const string VoiceClone = "qwen3-tts-clone";
    private const string RussianStressModel = "qwen3-tts-clone-ru-stress";
    private const long ReferenceLimit = VoiceLibrary.MaxSampleBytes;
    private readonly LocalEngine engine = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly Stopwatch jobClock = new();
    private CancellationTokenSource? activeJob;
    private bool ready;
    private bool choosingFile;
    private bool closed;
    private static string ModelId(string mode, bool compact) => compact && mode != VoiceDesign ? mode + "-0.6b" : mode;
    private static string CloneModel(bool compact, bool russianStress) => russianStress ? RussianStressModel : ModelId(VoiceClone, compact);

    private readonly string? initialFile;

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetDpiForWindow(IntPtr window);

    internal MainWindow(Preferences initialPreferences, string? initialFile)
    {
        this.initialFile = initialFile;
        preferences = initialPreferences;
        InitializeComponent();
        IncludeProjectVoices.RegisterPropertyChangedCallback(ToggleMenuFlyoutItem.IsCheckedProperty, ProjectVoiceEmbeddingChanged);
        LongSectionWarningsOption.RegisterPropertyChangedCallback(ToggleMenuFlyoutItem.IsCheckedProperty, ProjectLongWarningsChanged);
        ProjectSeek.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(PressTimeline), true);
        ProjectSeek.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(ReleaseTimeline), true);
        ProjectSeek.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(ReleaseTimeline), true);
        WindowRoot.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(ScrollHoveredPane), true);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "QwenTtsStudio.ico"));
        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var dpi = GetDpiForWindow(WindowNative.GetWindowHandle(this));
        var scale = dpi == 0 ? 1 : dpi / 96.0;
        var width = (int)Math.Round(1110 * scale);
        var height = (int)Math.Round(980 * scale);
        if (display is null)
            AppWindow.Resize(new Windows.Graphics.SizeInt32(width, height));
        else
        {
            var area = display.WorkArea;
            var margin = (int)Math.Round(32 * scale);
            width = Math.Min(width, Math.Max(1, area.Width - margin));
            height = Math.Min(height, Math.Max(1, area.Height - margin));
            AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(area.X + (area.Width - width) / 2,
                area.Y + (area.Height - height) / 2, width, height), display);
        }
        InitializeVoices();
        InitializeSettings();
        initializing = false;
        TextCount.Text = L("Characters", 0);
        Closed += OnClosed;
        WindowRoot.Loaded += StartWorkspace;
    }

    private void TextChanged(object sender, RoutedEventArgs args)
    {
        ProjectTextChanged();
        UpdateActions();
    }

    private void Navigate(object sender, SelectionChangedEventArgs args)
    {
        if (SpeakButton is not null)
        {
            SpeakButton.Visibility = RegenerateSegmentButton.Visibility =
                renderingProject || (Navigation.SelectedItem as PivotItem) == StudioTab ? Visibility.Visible : Visibility.Collapsed;
            ProjectRecordingPanel.Visibility = (Navigation.SelectedItem as PivotItem) == StudioTab && project is not null
                ? Visibility.Visible : Visibility.Collapsed;
            if ((Navigation.SelectedItem as PivotItem) != StudioTab) PauseProjectPlayback();
            QueueBoundaryLayout();
            PauseVoiceMediaLeavingTab();
            if (!initializing) UpdateActions();
        }
    }

    private void UpdateActions()
    {
        if (SpeakButton is null)
            return;
        var available = activeJob is null && !confirmingProjectCancel && !choosingFile && setupJob is null && !editingVoice && !MicrophoneBusy;
        SpeakButton.Visibility = RegenerateSegmentButton.Visibility =
            renderingProject || (Navigation.SelectedItem as PivotItem) == StudioTab ? Visibility.Visible : Visibility.Collapsed;
        var action = renderingProject ? projectPause is null ? "PauseSynthesis" : "ResumeSynthesis" :
            !pendingProjectPlan && AllProjectPartsReady ? "ExportSynthesis" : readyPartCount > 0 ? "ResumeSynthesis" : "Generate";
        SpeakButtonText.Text = L(action);
        SpeakButtonIcon.Glyph = action switch { "PauseSynthesis" => "\uE769", "Generate" => "\uE189", "ExportSynthesis" => "\uE74E", _ => "\uE768" };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SpeakButton, SpeakButtonText.Text);
        var canClear = (Navigation.SelectedItem as PivotItem) == StudioTab && CanClearProjectAudio;
        CancelButton.Visibility = activeJob is not null || canClear ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.IsEnabled = !confirmingProjectCancel && (activeJob is { IsCancellationRequested: false } || canClear);
        CancelButtonText.Text = L(renderingProject ? "ClearSynthesis" : canClear ? "ClearAudio" : "Cancel");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CancelButton, CancelButtonText.Text);
        SpeakButton.IsEnabled = renderingProject ? !confirmingProjectCancel && canPauseProject && activeJob is { IsCancellationRequested: false } :
            action == "ExportSynthesis" ? CanExportProjectAudio : ready && available && !pendingProjectPlan && CanRenderProject;
        InterfaceLanguage.IsEnabled = available && !checking;
        UpdateSetupActions();
        UpdateVoiceActions();
        UpdateProjectActions();
        UpdateResetSettingsAction();
    }

    private void UpdateResetSettingsAction()
    {
        if (ResetSettingsButton is not null)
            ResetSettingsButton.IsEnabled = !apiChanging && activeJob is null && setupJob is null && !choosingFile && !editingVoice && !checking;
    }

    private void ShowError(string message)
    {
        Notice.Message = message;
        Notice.Severity = InfoBarSeverity.Error;
        Notice.IsOpen = true;
    }

    private async Task<StorageFile?> OpenFile(params string[] types)
    {
        var picker = new FileOpenPicker();
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        foreach (var type in types)
            picker.FileTypeFilter.Add(type);
        return await picker.PickSingleFileAsync();
    }

    private async void Synthesize(object sender, RoutedEventArgs args)
    {
        if (renderingProject) ToggleProjectPause();
        else if (CanExportProjectAudio) await ExportProjectAudio();
        else await RenderProject();
    }

    private async Task<bool> CheckSpeechResponse(HttpResponseMessage response, CancellationToken token)
    {
        if (response.IsSuccessStatusCode)
            return true;
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var parsed = await JsonDocument.ParseAsync(stream, cancellationToken: token);
        var detail = parsed.RootElement.GetProperty("error");
        if (!detail.TryGetProperty("missing_models", out var missing))
            throw new InvalidOperationException(detail.GetProperty("message").GetString());
        requiredModels = missing.Deserialize<string[]>() ?? [];
        await RefreshModels(token);
        Navigation.SelectedItem = EngineTab;
        JobStatus.Text = L("ModelsNeeded");
        return false;
    }

    private async Task WatchProgress(Guid id, CancellationToken token)
    {
        try
        {
            while (true)
            {
                await Task.Delay(500, token);
                using var response = await engine.Client.GetAsync($"studio/jobs/{id}", token);
                if (!response.IsSuccessStatusCode)
                    continue;
                await using var stream = await response.Content.ReadAsStreamAsync(token);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
                token.ThrowIfCancellationRequested();
                var progress = document.RootElement;
                switch (progress.GetProperty("stage").GetString())
                {
                    case "queued":
                        JobStatus.Text = L("Queued");
                        break;
                    case "loading":
                        Progress.IsIndeterminate = true;
                        JobStatus.Text = L("LoadingModel");
                        break;
                    case "synthesizing":
                        var completed = progress.GetProperty("completed").GetInt32();
                        var total = progress.GetProperty("total").GetInt32();
                        Progress.IsIndeterminate = false;
                        Progress.Value = 100.0 * completed / total;
                        JobStatus.Text = L("GeneratingProgress", completed + 1, total, Progress.Value);
                        break;
                    case "encoding":
                        Progress.IsIndeterminate = true;
                        JobStatus.Text = L("Encoding");
                        break;
                }
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or HttpRequestException or ObjectDisposedException or JsonException)
        {
        }
    }

    private void SetBusy(bool busy)
    {
        Progress.Visibility = JobElapsed.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        Progress.IsIndeterminate = busy;
        if (busy)
        {
            jobClock.Restart();
            UpdateJobElapsed();
        }
        else jobClock.Stop();
        UpdateActions();
    }

    private void UpdateJobElapsed()
    {
        var elapsed = ClockTime(jobClock.Elapsed);
        var label = EstimatedProjectTimeLeft() is { } remaining
            ? L("ElapsedWithEstimate", elapsed, ClockTime(remaining))
            : L("Elapsed", elapsed);
        if (JobElapsed.Text != label) JobElapsed.Text = label;
    }

    private async void CancelSpeech(object sender, RoutedEventArgs args)
    {
        if (renderingProject || CanClearProjectAudio) { await CancelProjectAndClear(); return; }
        if (activeJob is not { IsCancellationRequested: false } job) return;
        CancelButton.IsEnabled = false;
        job.Cancel();
        UpdateActions();
    }

    private async Task SaveAudio(string path, string suggestedName)
    {
        if (choosingFile)
            return;
        choosingFile = true;
        UpdateActions();
        try
        {
            var extension = Path.GetExtension(path);
            var picker = new FileSavePicker { SuggestedFileName = suggestedName };
            picker.FileTypeChoices.Add(extension[1..].ToUpperInvariant(), new[] { extension });
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSaveFileAsync();
            if (file is not null && !closed)
            {
                var source = await StorageFile.GetFileFromPathAsync(path);
                await source.CopyAndReplaceAsync(file);
                JobStatus.Text = L("SavedAs", file.Name);
            }
        }
        catch (Exception exception)
        {
            if (!closed)
                ShowError(exception.Message);
        }
        finally
        {
            choosingFile = false;
            if (!closed)
                UpdateActions();
        }
    }

    private void CopyAddress(object sender, RoutedEventArgs args)
    {
        if (ApiAddress.SelectedItem is string address)
            Copy(address, L("AddressCopied"));
    }

    private void Copy(string value, string message, TextBlock? feedback = null)
    {
        try
        {
            var data = new DataPackage();
            data.SetText(value);
            Clipboard.SetContent(data);
            var status = feedback ?? CopyStatus;
            status.Text = message;
            status.Visibility = Visibility.Visible;
        }
        catch (Exception exception)
        {
            ShowError(exception.Message);
        }
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        CommitProjectTitle();
        projectSaveTimer?.Stop();
        SaveProjectChanges();
        ReleaseProjectMedia();
        ReleaseProjectLock();
        SavePlaybackVolume();
        closed = true;
        lifetime.Cancel();
        CloseHistory();
        CloseVoiceMedia();
        engine.Dispose();
        lifetime.Dispose();
    }
}
