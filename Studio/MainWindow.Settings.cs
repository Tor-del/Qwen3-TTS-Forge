using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.DataProtection;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

public sealed partial class MainWindow
{
    private bool hardwareInfoRequested;

    private void ResizeAboutSettings(object sender, SizeChangedEventArgs args)
    {
        if (sender is not Grid grid) return;
        var wide = args.NewSize.Width >= 720;
        if (wide == (grid.ColumnSpacing > 0)) return;
        grid.ColumnSpacing = wide ? 16 : 0;
        grid.RowSpacing = wide ? 0 : 12;
        grid.ColumnDefinitions[1].Width = grid.ColumnDefinitions[2].Width =
            wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(InterfaceTheme, wide ? 1 : 0);
        Grid.SetColumn(SegmentBoundarySetting, wide ? 2 : 0);
        Grid.SetRow(InterfaceTheme, wide ? 0 : 1);
        Grid.SetRow(SegmentBoundarySetting, wide ? 0 : 2);
    }

    private async void ShowHardwareInfo(object sender, RoutedEventArgs args)
    {
        if (hardwareInfoRequested) return;
        hardwareInfoRequested = true;
        try
        {
            var info = await Task.Run(HardwareInfo.Read);
            if (closed) return;
            AboutProcessor.Text = string.IsNullOrWhiteSpace(info.Processor) ? L("HardwareUnknown") : info.Processor;
            AboutMemory.Text = info.InstalledRamBytes is { } ram ? L("HardwareGiB", ram / 1073741824d) : L("HardwareUnknown");
            AboutGraphics.Text = info.Graphics.Count == 0 ? L("HardwareUnknown") : string.Join(Environment.NewLine,
                info.Graphics.Select(adapter => L("HardwareGraphicsValue", adapter.Name, L("HardwareGiB", adapter.DedicatedBytes / 1073741824d))));
            HardwareCopyButton.IsEnabled = info.Processor is not null || info.InstalledRamBytes is not null || info.Graphics.Count > 0;
        }
        catch (Exception)
        {
            if (!closed) AboutProcessor.Text = AboutMemory.Text = AboutGraphics.Text = L("HardwareUnknown");
        }
    }

    private void CopyHardwareInfo(object sender, RoutedEventArgs args)
    {
        var text = string.Join(Environment.NewLine,
            L("HardwareCopyLine", L("HardwareProcessor"), AboutProcessor.Text),
            L("HardwareCopyLine", L("HardwareMemory"), AboutMemory.Text),
            L("HardwareCopyLine", L("HardwareGraphics"), AboutGraphics.Text));
        Copy(text, L("HardwareCopied"), HardwareCopyStatus);
    }
    private Preferences preferences;
    private bool initializing = true;
    private bool apiRunning;
    private bool apiChanging;
    private bool apiCredentialsReady = true;
    private bool apiNetwork;
    private string? customApiKey;
    private DispatcherQueueTimer? volumeSaveTimer;
    private int playbackVolume = 100;
    private double PlayerVolume => playbackVolume / 100.0;

    private void InitializeSettings()
    {
        AboutVersion.Text = L("AppVersion", typeof(App).Assembly.GetName().Version!.ToString(3));
        AboutAuthor.Text = L("AboutAuthor", RepositoryOwner);
        AboutRepository.NavigateUri = new Uri(RepositoryUrl);
        var preferredLanguage = preferences.Language is "en-US" or "ru-RU" ? preferences.Language : Localization.DefaultLanguage;
        InterfaceLanguage.SelectedIndex = preferredLanguage == "ru-RU" ? 1 : 0;
        InterfaceTheme.SelectedIndex = preferences.Theme switch { "Dark" => 1, "Light" => 2, _ => 0 };
        ApiScope.SelectedIndex = preferences.ApiNetwork ? 1 : 0;
        ApiPcmStreaming.IsChecked = preferences.ApiPcmStreaming;
        playbackVolume = Math.Clamp(preferences.PlaybackVolume, 0, 100);
        if (PlaybackVolumeSlider is not null) PlaybackVolumeSlider.Value = playbackVolume;
        ApplyPlayerVolume();
        ApplyTheme();
        ApplyEditorZoom(preferences.EditorZoom);
        SegmentBoundaryWidthInput.Value = Math.Clamp(preferences.SegmentBoundaryWidth, 1, 9);
        UpdateSegmentBoundaryPreview();
        QueueBoundaryLayout();
        RefreshStudioVoiceList();
    }

    private void ChangeSegmentBoundaryWidth(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (initializing || !double.IsFinite(args.NewValue)) return;
        var width = (int)Math.Clamp(Math.Round(args.NewValue), 1, 9);
        if (sender.Value != width)
        {
            sender.Value = width;
            return;
        }
        if (preferences.SegmentBoundaryWidth != width && SavePreferences(preferences with { SegmentBoundaryWidth = width }))
            QueueBoundaryLayout();
        UpdateSegmentBoundaryPreview();
    }

    private void UpdateSegmentBoundaryPreview()
    {
        var width = Math.Clamp(preferences.SegmentBoundaryWidth, 1, 9);
        SegmentBoundaryPreviewBar.Width = width;
        SegmentBoundaryPreviewBar.CornerRadius = new CornerRadius(width / 2.0);
    }

    private void InitializeVolumeSlider(object sender, RoutedEventArgs args) => ((Slider)sender).Value = playbackVolume;

    private void ChangePlaybackVolume(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (initializing || closed || (int)args.NewValue == playbackVolume)
            return;
        playbackVolume = (int)args.NewValue;
        ApplyPlayerVolume();

        if (volumeSaveTimer is null)
        {
            volumeSaveTimer = DispatcherQueue.CreateTimer();
            volumeSaveTimer.Interval = TimeSpan.FromMilliseconds(400);
            volumeSaveTimer.IsRepeating = false;
            volumeSaveTimer.Tick += (_, _) => SavePlaybackVolume();
        }
        volumeSaveTimer.Stop();
        volumeSaveTimer.Start();
    }

    private void ApplyPlayerVolume()
    {
        VolumeIcon.Glyph = playbackVolume == 0 ? "\uE74F" : "\uE767";
        foreach (var card in historyCards)
            card.Volume = PlayerVolume;
        if (voicePreviewPlayer is { } preview)
            preview.Volume = PlayerVolume;
        if (projectPlayer is { } player)
            player.Volume = PlayerVolume;
    }

    private void SavePlaybackVolume()
    {
        volumeSaveTimer?.Stop();
        if (preferences.PlaybackVolume != playbackVolume)
            SavePreferences(preferences with { PlaybackVolume = playbackVolume });
    }

    private bool SavePreferences(Preferences next)
    {
        try
        {
            next.Save();
            preferences = next;
            return true;
        }
        catch (Exception error)
        {
            ShowError(error.Message);
            return false;
        }
    }

    private void ApplyTheme()
    {
        WindowRoot.RequestedTheme = preferences.Theme switch
        {
            "Dark" => ElementTheme.Dark, "Light" => ElementTheme.Light, _ => ElementTheme.Default
        };
        if (AppWindowTitleBar.IsCustomizationSupported())
            AppWindow.TitleBar.PreferredTheme = WindowRoot.RequestedTheme switch
            {
                ElementTheme.Dark => TitleBarTheme.Dark,
                ElementTheme.Light => TitleBarTheme.Light,
                _ => TitleBarTheme.UseDefaultAppMode
            };
    }

    private void ChangeTheme(object sender, SelectionChangedEventArgs args)
    {
        if (initializing || InterfaceTheme.SelectedItem is not ComboBoxItem { Tag: string theme })
            return;
        if (SavePreferences(preferences with { Theme = theme }))
            ApplyTheme();
    }

    private async void ChangeInterfaceLanguage(object sender, SelectionChangedEventArgs args)
    {
        if (initializing || InterfaceLanguage.SelectedItem is not ComboBoxItem { Tag: string language } item)
            return;
        await Task.Yield();
        if (closed || (InterfaceLanguage.SelectedItem as ComboBoxItem) != item)
            return;
        if (!SavePreferences(preferences with { Language = language }) || language == Localization.Language)
            return;
        InterfaceLanguage.IsEnabled = false;
        try
        {
            var dialog = CreateDialog("RestartLanguageTitle", L("RestartLanguageMessage"), "RestartNow", "Later");
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && !closed)
            {
                Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true });
                Close();
            }
        }
        catch (Exception error) { if (!closed) ShowError(error.Message); }
        finally { if (!closed) UpdateActions(); }
    }

    private ContentDialog CreateDialog(string title, object content, string primary, string close) => new()
    {
        XamlRoot = WindowRoot.XamlRoot,
        RequestedTheme = WindowRoot.RequestedTheme,
        Title = L(title),
        Content = content is string text ? new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap } : content,
        PrimaryButtonText = L(primary),
        CloseButtonText = L(close),
        DefaultButton = ContentDialogButton.Primary
    };

    private async void ChangeApi(object sender, RoutedEventArgs args)
    {
        var enabled = ApiEnabled.IsChecked == true;
        await ApplyApiSetting(enabled, remember: true, useDraft: enabled);
    }

    private async void SaveApiConfiguration(object sender, RoutedEventArgs args) =>
        await ApplyApiSetting(apiRunning, remember: true, useDraft: true);

    private void GenerateApiKey(object sender, RoutedEventArgs args)
    {
        ApiKeyInput.Password = LocalEngine.NewKey();
        ApiKeyFeedback.Text = L("ApplyGeneratedApiKey");
        ApiKeyFeedback.Visibility = Visibility.Visible;
    }

    private void CopyKey(object sender, RoutedEventArgs args)
    {
        var savedKey = customApiKey ?? engine.Key;
        var key = string.IsNullOrEmpty(ApiKeyInput.Password) ? savedKey : ApiKeyInput.Password;
        Copy(key, L(key == savedKey ? "KeyCopied" : "DraftKeyCopied"), ApiKeyFeedback);
    }

    private void ApiScopeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (ApiNetworkHint is not null)
            ApiNetworkHint.Visibility = ApiScope.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ArrangeSettingsPanels(object sender, SizeChangedEventArgs args)
    {
        if (sender is not Grid { Children.Count: 2 } grid || grid.Children[0] is not FrameworkElement first
            || grid.Children[1] is not FrameworkElement second) return;
        var wide = args.NewSize.Width >= 690;
        Grid.SetColumnSpan(first, wide ? 1 : 2);
        Grid.SetColumnSpan(second, wide ? 1 : 2);
        Grid.SetRow(second, wide ? 0 : 1);
        Grid.SetColumn(second, wide ? 1 : 0);
    }

    private async void ResetPreferences(object sender, RoutedEventArgs args)
    {
        if (apiChanging || activeJob is not null || setupJob is not null || choosingFile || editingVoice || checking)
            return;
        var dialog = CreateDialog("ResetSettingsTitle", L("ResetSettingsMessage"), "ResetSettings", "Cancel");
        dialog.DefaultButton = ContentDialogButton.Close;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(dialog, "ResetSettingsDialog");
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed)
                return;
            apiChanging = true;
            UpdateApiControls();
            if (apiRunning)
            {
                await engine.SetApiEnabledAsync(false, false, false, null, lifetime.Token);
                apiRunning = false;
            }
            if (closed || !SavePreferences(new Preferences()))
                return;

            volumeSaveTimer?.Stop();
            customApiKey = null;
            apiCredentialsReady = true;
            apiNetwork = false;
            ApiKeyInput.Password = "";
            ApiKeyFeedback.Visibility = Visibility.Collapsed;
            CopyStatus.Text = "";
            initializing = true;
            try { InitializeSettings(); }
            finally { initializing = false; }
            UpdateSetupActions();
            AboutSettingsStatus.Text = L(Localization.Language == Localization.DefaultLanguage ? "SettingsReset" : "SettingsResetRestartLanguage");
        }
        catch (Exception error) { if (!closed) ShowError(error.Message); }
        finally
        {
            apiChanging = false;
            if (!closed)
            {
                UpdateApiControls();
                UpdateActions();
            }
        }
    }

    private async Task LoadApiConfiguration()
    {
        apiNetwork = preferences.ApiNetwork;
        if (preferences.ProtectedApiKey is not { } encrypted)
            return;
        try
        {
            var clear = await new DataProtectionProvider().UnprotectAsync(CryptographicBuffer.DecodeFromBase64String(encrypted));
            if (closed) return;
            customApiKey = CryptographicBuffer.ConvertBinaryToString(BinaryStringEncoding.Utf8, clear);
            ApiKeyInput.Password = customApiKey;
        }
        catch (Exception)
        {
            apiCredentialsReady = false;
            if (!closed) ShowError(L("ApiKeyReadFailed"));
        }
    }

    private async Task ApplyApiSetting(bool enabled, bool remember, bool useDraft = false)
    {
        if (apiChanging || closed) return;
        var keyInput = useDraft ? ApiKeyInput.Password : customApiKey;
        var key = string.IsNullOrEmpty(keyInput) ? null : keyInput;
        var network = useDraft ? ApiScope.SelectedIndex == 1 : apiNetwork;
        var pcmStreaming = useDraft ? ApiPcmStreaming.IsChecked == true : preferences.ApiPcmStreaming;
        if (key is not null && key.Any(character => character < '!' || character > '~'))
        {
            ShowError(L("ApiKeyInvalid"));
            UpdateApiControls();
            return;
        }
        apiChanging = true;
        UpdateApiControls();
        try
        {
            var encrypted = preferences.ProtectedApiKey;
            if (useDraft && (key != customApiKey || !apiCredentialsReady))
            {
                encrypted = null;
                if (key is not null)
                {
                    var clear = CryptographicBuffer.ConvertStringToBinary(key, BinaryStringEncoding.Utf8);
                    var protectedBuffer = await new DataProtectionProvider("LOCAL=user").ProtectAsync(clear);
                    encrypted = CryptographicBuffer.EncodeToBase64String(protectedBuffer);
                }
            }
            if (closed) return;
            if (ready)
                await engine.SetApiEnabledAsync(enabled, network, pcmStreaming, key, lifetime.Token);
            if (!closed)
            {
                apiRunning = enabled;
                apiNetwork = network;
                customApiKey = key;
                apiCredentialsReady = true;
                ApiAddress.ItemsSource = engine.ApiAddresses(apiNetwork);
                ApiAddress.SelectedIndex = 0;
                if (remember && SavePreferences(preferences with
                    { ApiEnabled = enabled, ApiNetwork = network, ApiPcmStreaming = pcmStreaming, ProtectedApiKey = encrypted }))
                {
                    if (useDraft) ApiKeyFeedback.Visibility = Visibility.Collapsed;
                    CopyStatus.Text = L("ApiSettingsSaved");
                }
            }
        }
        catch (Exception error)
        {
            if (error is ApiListenerException { Running: { } running }) apiRunning = running;
            if (!closed) ShowError(error.Message);
        }
        finally
        {
            apiChanging = false;
            if (!closed) UpdateApiControls();
        }
    }

    private void UpdateApiControls()
    {
        ApiEnabled.IsEnabled = ready && !apiChanging;
        ApiEnabled.IsChecked = apiRunning;
        ApiKeyInput.IsEnabled = ApiScope.IsEnabled = ApiPcmStreaming.IsEnabled = SaveApiButton.IsEnabled =
            GenerateApiKeyButton.IsEnabled = CopyApiKeyButton.IsEnabled = !apiChanging;
        ApiStatus.Text = L(apiChanging ? "ChangingApi" : apiRunning ? apiNetwork ? "ApiRunningNetwork" : "ApiStarted" : "ApiOff");
        ApiConnection.Visibility = apiRunning ? Visibility.Visible : Visibility.Collapsed;
        ApiConnectionEmpty.Visibility = apiRunning ? Visibility.Collapsed : Visibility.Visible;
        UpdateResetSettingsAction();
    }
}
