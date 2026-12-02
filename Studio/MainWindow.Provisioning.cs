using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

public sealed partial class MainWindow
{
    private static readonly (string Key, string Name)[] ModelNames =
        [(CustomVoice, "CustomVoice 1.7B"), (VoiceDesign, "Voice Design 1.7B"), (VoiceClone, "Base 1.7B"),
         (CustomVoice + "-0.6b", "CustomVoice 0.6B"), (VoiceClone + "-0.6b", "Base 0.6B"), (RussianStressModel, "")];
    private Provisioner? provisioner;
    private string? appRoot;
    private EnginePaths? paths;
    private Dictionary<string, string?> checkpoints = [];
    private string[] requiredModels = [];
    private CancellationTokenSource? setupJob;
    private bool checking;

    private string[] SelectedModels()
    {
        var sizes = project is { } current && current.Voices.Any(range => range.Voice is not null)
            ? current.Voices.Where(range => range.Voice is not null).Select(range => range.Compact ?? current.Compact)
                : projectVoices.Where(voice => !voice.SynthesisSettings.RussianStress).Select(voice => voice.SynthesisSettings.Compact);
        sizes = sizes.DefaultIfEmpty(project?.Compact ?? preferences.CompactModel).Distinct();
        return [CustomVoice, VoiceDesign, ..sizes.Select(compact => ModelId(VoiceClone, compact))];
    }

    private string[] ModelsToDownload() => (requiredModels.Length > 0 ? requiredModels : SelectedModels())
        .Where(key => checkpoints.GetValueOrDefault(key) is null).ToArray();

    private async void StartWorkspace(object sender, RoutedEventArgs args)
    {
        WindowRoot.Loaded -= StartWorkspace;
        try
        {
            await InitializeStarterVoices();
            if (closed) return;
            await LoadApiConfiguration();
            if (closed) return;
            await CheckEngine();
            if (closed) return;
            InitializeHistory();
            StartupSplash.Visibility = Visibility.Collapsed;
            Workspace.Visibility = Visibility.Visible;
            await InitializeProjects(initialFile);
            if (closed) return;

            if (paths is { Complete: false } missing)
            {
                var details = new StackPanel { Spacing = 12 };
                details.Children.Add(new TextBlock { Text = EngineDetails.Text, TextWrapping = TextWrapping.Wrap });
                var cpu = new CheckBox { Content = L("UseCpu"), Visibility = missing.Python is null ? Visibility.Visible : Visibility.Collapsed };
                details.Children.Add(cpu);
                var dialog = CreateDialog("StartupEngineTitle", details, "Download", "Later");
                if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed)
                    return;
                Navigation.SelectedItem = EngineTab;
                UseCpu.IsChecked = cpu.IsChecked;
                await InstallMissingEngine();
            }
            if (closed || !ready || checkpoints.Count == 0)
                return;

            var models = ModelsToDownload();
            if (models.Length == 0)
                return;
            var names = models.Select(key => ModelNames.First(model => model.Key == key).Name);
            var offer = CreateDialog("StartupModelsTitle", L("StartupModelsMessage", string.Join(", ", names)), "Download", "Later");
            if (await offer.ShowAsync() == ContentDialogResult.Primary && !closed)
            {
                Navigation.SelectedItem = EngineTab;
                await InstallModels(models);
            }
        }
        catch (Exception exception) { if (!closed) ShowError(exception.Message); }
        finally
        {
            if (!closed)
            {
                StartupSplash.Visibility = Visibility.Collapsed;
                Workspace.Visibility = Visibility.Visible;
            }
        }
    }

    private async Task CheckEngine()
    {
        checking = true;
        UpdateSetupActions();
        try
        {
            appRoot ??= Provisioner.FindRoot();
            provisioner ??= new Provisioner(appRoot);
            if (!ready)
            {
                paths = await provisioner.DetectAsync(lifetime.Token);
                if (closed)
                    return;
                if (!paths.Complete)
                {
                    ServerStatus.Text = L("EngineSetupNeeded");
                    Navigation.SelectedItem = EngineTab;
                    return;
                }
                SplashPhase.Text = L("StartingEngine");
                await engine.StartAsync(appRoot, paths, lifetime.Token);
                if (closed)
                    return;
                ready = true;
                ServerStatus.Text = L("EngineReady");
                if (preferences.ApiEnabled && apiCredentialsReady)
                    await ApplyApiSetting(enabled: true, remember: false);
            }
            SplashPhase.Text = L("ScanningModels");
            await RefreshModels(lifetime.Token);
        }
        catch (OperationCanceledException) when (closed) { }
        catch (Exception exception)
        {
            if (!closed)
            {
                ServerStatus.Text = ready ? L("EngineReady") : L("EngineUnavailable");
                ShowError(exception.Message);
            }
        }
        finally
        {
            checking = false;
            if (!closed)
            {
                UpdateApiControls();
                UpdateActions();
            }
        }
    }

    private async Task RefreshModels(CancellationToken token)
    {
        checkpoints = await engine.Client.GetFromJsonAsync<Dictionary<string, string?>>("studio/checkpoints", token) ?? [];
        requiredModels = requiredModels.Where(key => checkpoints.GetValueOrDefault(key) is null).ToArray();
        if (!closed)
            DrawModels();
    }

    private void DrawModels()
    {
        ModelRows.Children.Clear();
        foreach (var (key, label) in ModelNames)
        {
            var name = key == RussianStressModel ? L("RussianStressModel") : label;
            var source = checkpoints.GetValueOrDefault(key);
            var row = new Grid { MinHeight = 32, ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock
            {
                Text = source is not null ? L("ModelReady", name) : requiredModels.Contains(key)
                    ? L("ModelNeeded", name) : L("ModelMissing", name),
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            });
            if (source is not null)
                ToolTipService.SetToolTip(row, source);
            else
            {
                var button = new Button { Content = L("Download"), Tag = key };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, L("DownloadModel", name));
                button.Click += InstallOneModel;
                Grid.SetColumn(button, 1);
                row.Children.Add(button);
            }
            ModelRows.Children.Add(row);
        }
    }

    private void UpdateSetupActions()
    {
        if (EngineDetails is null)
            return;
        var idle = !checking && setupJob is null && activeJob is null;
        RescanButton.IsEnabled = idle;
        ModelFolderButton.IsEnabled = idle && appRoot is not null;
        InstallEngineButton.Visibility = paths is { Complete: false } ? Visibility.Visible : Visibility.Collapsed;
        InstallEngineButton.IsEnabled = idle;
        PythonFolderButton.Visibility = paths is { Python: null } ? Visibility.Visible : Visibility.Collapsed;
        PythonFolderButton.IsEnabled = idle;
        UseCpu.Visibility = paths is { Python: null } ? Visibility.Visible : Visibility.Collapsed;
        UseCpu.IsEnabled = idle;
        ModelRows.IsHitTestVisible = idle && ready;
        foreach (var row in ModelRows.Children.OfType<Grid>())
            foreach (var button in row.Children.OfType<Button>())
                button.IsEnabled = idle && ready;
        InstallAllButton.IsEnabled = idle && ready;
        InstallAllButton.Content = requiredModels.Length > 0 ? L("DownloadRequired") : L("DownloadSelectedModels");
        InstallAllButton.Visibility = checkpoints.Count > 0 && ModelsToDownload().Length > 0
            ? Visibility.Visible : Visibility.Collapsed;
        ModelHint.Text = checkpoints.Count == 0 ? L("ModelsAfterEngine")
            : checkpoints.Values.All(value => value is not null) ? L("AllModelsFound")
            : L("ModelSizeHint");
        if (checking)
            EngineDetails.Text = L("CheckingEngine");
        else if (paths is not null)
            EngineDetails.Text = paths.Complete ? L("EngineFound")
                : paths.Python is null && paths.Ffmpeg is null
                    ? L("EngineMissingBoth")
                    : paths.Python is null ? L("PythonMissing")
                    : L("FfmpegMissing");
    }

    private async void Rescan(object sender, RoutedEventArgs args) => await CheckEngine();

    private async void PickPython(object sender, RoutedEventArgs args)
    {
        if (appRoot is null || checking || setupJob is not null || choosingFile)
            return;
        choosingFile = true;
        UpdateActions();
        try
        {
            var file = await OpenFile(".exe");
            if (file is null || closed)
                return;
            var data = Directory.CreateDirectory(Path.Combine(appRoot, "studio-data"));
            await File.WriteAllTextAsync(Path.Combine(data.FullName, "python-path.txt"), file.Path, lifetime.Token);
            await CheckEngine();
        }
        catch (Exception exception)
        {
            if (!closed) ShowError(exception.Message);
        }
        finally
        {
            choosingFile = false;
            if (!closed) UpdateActions();
        }
    }

    private async void PickModelFolder(object sender, RoutedEventArgs args)
    {
        if (appRoot is null || checking || setupJob is not null)
            return;
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null || closed)
                return;
            var data = Directory.CreateDirectory(Path.Combine(appRoot, "studio-data"));
            var setting = Path.Combine(data.FullName, "model-path.txt");
            var pending = setting + ".pending";
            await File.WriteAllTextAsync(pending, folder.Path, lifetime.Token);
            File.Move(pending, setting, overwrite: true);
            await CheckEngine();
        }
        catch (Exception exception)
        {
            if (!closed)
                ShowError(exception.Message);
        }
    }

    private async void InstallEngine(object sender, RoutedEventArgs args) => await InstallMissingEngine();

    private async Task InstallMissingEngine()
    {
        if (paths is not { Complete: false } missing || provisioner is null)
            return;
        if (await RunSetup((output, token) => provisioner.InstallEngineAsync(
            missing, UseCpu.IsChecked == true, output, token)))
            await CheckEngine();
    }

    private async void InstallAllModels(object sender, RoutedEventArgs args) =>
        await InstallModels(ModelsToDownload());

    private async void InstallOneModel(object sender, RoutedEventArgs args) =>
        await InstallModels([(string)((Button)sender).Tag]);

    private async Task InstallModels(string[] keys)
    {
        if (!ready || keys.Length == 0 || paths?.Python is not { } python || provisioner is null)
            return;
        if (await RunSetup((output, token) => provisioner.InstallModelsAsync(python, keys, output, token)))
        {
            try { await RefreshModels(lifetime.Token); }
            catch (Exception exception) { if (!closed) ShowError(exception.Message); }
            if (!closed)
                UpdateSetupActions();
        }
    }

    private async Task<bool> RunSetup(Func<Action<string>, CancellationToken, Task> action)
    {
        if (setupJob is not null || checking || activeJob is not null)
            return false;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        setupJob = cancellation;
        Notice.IsOpen = false;
        SetupActivity.Visibility = Visibility.Visible;
        SetupProgress.IsIndeterminate = true;
        SetupStatus.Text = L("PreparingDownload");
        CancelSetupButton.IsEnabled = true;
        UpdateActions();
        try
        {
            await action(line => DispatcherQueue.TryEnqueue(() =>
            {
                if (!closed && setupJob == cancellation && !cancellation.IsCancellationRequested)
                    ShowSetupProgress(line);
            }), cancellation.Token);
            if (!closed)
                JobStatus.Text = L("ComponentsReady");
            return !closed;
        }
        catch (OperationCanceledException)
        {
            if (!closed)
                JobStatus.Text = L("DownloadCanceled");
        }
        catch (Exception exception)
        {
            if (!closed)
                ShowError(exception.Message);
        }
        finally
        {
            setupJob = null;
            if (!closed)
            {
                SetupActivity.Visibility = Visibility.Collapsed;
                UpdateActions();
            }
        }
        return false;
    }

    private void ShowSetupProgress(string line)
    {
        if (line.StartsWith("QWEN_STAGE: ", StringComparison.Ordinal))
        {
            SetupProgress.IsIndeterminate = true;
            SetupStatus.Text = line[12..];
        }
        else if (line.StartsWith("QWEN_BYTES: ", StringComparison.Ordinal))
        {
            using var json = JsonDocument.Parse(line[12..]);
            var data = json.RootElement;
            var done = data.GetProperty("done").GetDouble();
            var total = data.GetProperty("total").GetDouble();
            var rate = data.GetProperty("rate").GetDouble();
            SetupProgress.IsIndeterminate = total <= 0;
            if (total > 0)
                SetupProgress.Value = Math.Clamp(100 * done / total, 0, 100);
            var counts = total > 0 ? L("TransferOf", Size(done), Size(total)) : Size(done);
            var speed = rate > 0 ? $" · {L("TransferRate", Size(rate))}" : "";
            SetupStatus.Text = $"{data.GetProperty("file").GetString()} · {counts}{speed}";
        }
    }

    private static string Size(double bytes) => bytes >= 1e9 ? L("SizeGb", bytes / 1e9)
        : bytes >= 1e6 ? L("SizeMb", bytes / 1e6) : L("SizeKb", bytes / 1000);

    private async void CancelSetup(object sender, RoutedEventArgs args)
    {
        CancelSetupButton.IsEnabled = false;
        SetupStatus.Text = L("StoppingDownload");
        if (setupJob is { } current)
            await current.CancelAsync();
    }
}
