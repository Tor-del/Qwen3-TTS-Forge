using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Storage;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

public sealed partial class MainWindow
{
    private static readonly string[] Speakers =
        ["Vivian", "Serena", "Uncle_Fu", "Dylan", "Eric", "Ryan", "Aiden", "Ono_Anna", "Sohee"];
    private static readonly string[] AudioLanguages = ForgeProject.Languages;
    private VoiceLibrary? library;
    private StorageFile? pendingVoiceSample;
    private bool editingVoice;
    private bool restoringVoiceModel;
    private bool checkingVoiceModel;
    private readonly Dictionary<Guid, Border> libraryVoiceSwatches = [];
    private SavedVoice? SelectedVoice => (SavedVoicesList?.SelectedItem as ListViewItem)?.Tag as SavedVoice;

    private static ComboBoxItem[] LanguageItems() =>
        AudioLanguages.Select(key => new ComboBoxItem { Content = L(key), Tag = key }).ToArray();

    private void InitializeVoices()
    {
        InitializeVoiceSeek();
        PresetVoice.ItemsSource = Speakers;
        PresetVoice.SelectedIndex = 0;
        VoiceLanguage.ItemsSource = LanguageItems();
        VoiceLanguage.SelectedIndex = Localization.Language == "ru-RU" ? 1 : 2;
        VoiceSynthesisLanguage.ItemsSource = LanguageItems();
        VoiceSynthesisLanguage.SelectedIndex = 0;
        VoiceSynthesisModel.SelectedIndex = preferences.CompactModel ? 1 : 0;
        VoiceSource.SelectedIndex = 0;
        try
        {
            library = new VoiceLibrary(Path.Combine(Provisioner.FindRoot(), "studio-data", "voices"));
            RefreshVoices();
        }
        catch (Exception exception)
        {
            ShowError(exception.Message);
        }
    }

    private async Task InitializeStarterVoices()
    {
        if (library is null) return;
        try
        {
            var assets = Path.Combine(AppContext.BaseDirectory, "Assets", "StarterVoices");
            if (await library.SeedStarterVoicesAsync(assets, lifetime.Token) && !closed)
                RefreshVoices(SelectedVoice?.Id);
        }
        catch (OperationCanceledException) when (closed) { }
        catch (Exception error) { if (!closed) ShowError(error.Message); }
    }

    private void RefreshVoices(Guid? select = null)
    {
        var saved = library?.Load() ?? [];
        libraryVoiceSwatches.Clear();
        UpdateProjectVoiceChoices(saved);
        if (project?.IncludeVoices == true) QueueProjectSave();
        SavedVoicesList.ItemsSource = saved.Select(VoiceListItem).ToArray();
        LibraryEmpty.Visibility = saved.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SavedVoicesList.SelectedIndex = select is null ? -1
            : Array.FindIndex(saved.ToArray(), voice => voice.Id == select);
        ResetVoiceEditor();
    }

    private ListViewItem VoiceListItem(SavedVoice voice)
    {
        var swatch = CreateVoiceSwatch(voice.Id);
        libraryVoiceSwatches[voice.Id] = swatch;
        var name = new TextBlock { Text = voice.Name, TextTrimming = TextTrimming.CharacterEllipsis };
        var row = new Grid { ColumnSpacing = 10, Children = { swatch, name } };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(name, 1);
        var item = new ListViewItem { Content = row, Tag = voice, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(item, voice.Name);
        var delete = new MenuFlyoutItem { Text = L("DeleteVoice"), Tag = item };
        delete.Click += DeleteVoice;
        item.ContextFlyout = new MenuFlyout { Items = { delete } };
        return item;
    }

    private void SavedVoiceChanged(object sender, SelectionChangedEventArgs args) => ResetVoiceEditor();

    private void NewVoice(object sender, RoutedEventArgs args)
    {
        SavedVoicesList.SelectedIndex = -1;
        ResetVoiceEditor();
        VoiceName.Focus(FocusState.Programmatic);
    }

    private void ResetVoiceEditor()
    {
        var selected = SelectedVoice;
        StopVoicePreview();
        DiscardMicrophoneSample();
        pendingVoiceSample = null;
        VoiceName.Text = selected?.Name ?? "";
        VoiceDescription.Text = selected?.Description ?? "";
        VoiceTranscript.Text = "";
        VoiceSource.SelectedIndex = 0;
        VoiceApiAvailable.IsChecked = selected?.ApiAvailable ?? true;
        VoiceApiIdentifier.Text = selected?.ApiId ?? "";
        VoiceSampleName.Text = selected?.Name ?? L("SampleLength");
        var synthesis = selected?.SynthesisSettings ?? new VoiceSynthesis(Compact: preferences.CompactModel);
        VoiceSynthesisLanguage.SelectedIndex = Math.Max(0, Array.IndexOf(AudioLanguages, synthesis.Language));
        restoringVoiceModel = true;
        VoiceSynthesisModel.SelectedIndex = synthesis.RussianStress ? 2 : synthesis.Compact ? 1 : 0;
        restoringVoiceModel = false;
        VoiceSynthesisSpeed.Value = synthesis.Speed;
        VoiceSynthesisSpeedValue.Text = $"{synthesis.Speed:0.##}×";
        if (selected is not null && synthesis.Language != "Auto")
            VoiceLanguage.SelectedIndex = VoiceSynthesisLanguage.SelectedIndex;
        SetVoiceExample(force: true);
        UpdateVoiceActions();
    }

    private void VoiceNameEdited(object sender, TextChangedEventArgs args) => UpdateVoiceActions();

    private string ReadVoiceTranscript() => SelectedVoice?.Transcript ?? VoiceTranscript.Text.Trim();

    private VoiceSynthesis ReadVoiceSynthesis() => new(
        VoiceSynthesisModel.SelectedIndex == 2 ? "Russian" : (VoiceSynthesisLanguage.SelectedItem as ComboBoxItem)?.Tag as string ?? "Auto",
        VoiceSynthesisModel.SelectedIndex == 1, Math.Round(VoiceSynthesisSpeed.Value, 2), VoiceSynthesisModel.SelectedIndex == 2);

    private async void ChangeVoiceModel(object sender, SelectionChangedEventArgs args)
    {
        VoiceSynthesisChanged(sender, args);
        if (VoiceSynthesisModel is not { SelectedIndex: 2 } || restoringVoiceModel || initializing || checkingVoiceModel) return;
        var previous = args.RemovedItems.FirstOrDefault();
        var oldLanguage = VoiceSynthesisLanguage.SelectedIndex;
        checkingVoiceModel = true;
        var available = false;
        try
        {
            await Task.Yield();
            if (closed || VoiceSynthesisModel.SelectedIndex != 2) return;
            VoiceSynthesisLanguage.SelectedIndex = Array.IndexOf(AudioLanguages, "Russian");
            UpdateVoiceActions();
            if (!ready) { ShowError(L("RussianStressEngineNeeded")); return; }
            await RefreshModels(lifetime.Token);
            if (closed) return;
            available = checkpoints.GetValueOrDefault(RussianStressModel) is not null;
            if (available) return;
            var dialog = CreateDialog("RussianStressModel", L("RussianStressDownloadPrompt"), "Download", "Cancel");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(dialog, "RussianStressDownloadDialog");
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed) return;
            await InstallModels([RussianStressModel]);
            available = checkpoints.GetValueOrDefault(RussianStressModel) is not null;
        }
        catch (Exception error) { if (!closed) ShowError(error.Message); }
        finally
        {
            checkingVoiceModel = false;
            if (!closed)
            {
                if (!available && VoiceSynthesisModel.SelectedIndex == 2)
                {
                    VoiceSynthesisModel.SelectedIndex = previous is null ? 0 : Math.Max(0, VoiceSynthesisModel.Items.IndexOf(previous));
                    VoiceSynthesisLanguage.SelectedIndex = oldLanguage;
                }
                UpdateVoiceActions();
            }
        }
    }

    private void VoiceSynthesisChanged(object sender, SelectionChangedEventArgs args)
    {
        StopVoicePreview();
        UpdateVoiceActions();
    }

    private void VoiceSynthesisSpeedChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (VoiceSynthesisSpeedValue is not null) VoiceSynthesisSpeedValue.Text = $"{args.NewValue:0.##}×";
        StopVoicePreview();
        UpdateVoiceActions();
    }

    private void VoiceSourceChanged(object sender, SelectionChangedEventArgs args)
    {
        VoicePreviewParametersChanged(sender, args);
        SetVoiceExample(force: false);
        UpdateVoiceActions();
    }

    private void UpdateVoiceActions()
    {
        if (VoicePage is not null) VoicePage.IsEnabled = activeJob is null;
        if (VoicePlayButton is null || SaveVoiceButton is null || VoiceSynthesisLanguage is null)
            return;
        var selected = SelectedVoice;
        var existing = selected is not null;
        var design = !existing && VoiceSource.SelectedIndex == 1;
        var preset = !existing && VoiceSource.SelectedIndex == 2;
        var generated = design || preset;
        var available = !editingVoice && !checkingVoiceModel && !choosingFile && activeJob is null && setupJob is null && !MicrophoneBusy;
        NewVoiceButton.IsEnabled = available;
        ImportVoiceArchiveButton.IsEnabled = available && library is not null;
        ExportVoiceArchiveButton.IsEnabled = available && (existing || (generated && ready) || pendingVoiceSample is not null);
        SavedVoicesList.IsEnabled = available;
        VoiceSource.IsEnabled = available;
        VoiceSource.Visibility = existing ? Visibility.Collapsed : Visibility.Visible;
        VoiceImport.Visibility = existing || generated ? Visibility.Collapsed : Visibility.Visible;
        VoiceDesignSettings.Visibility = generated ? Visibility.Visible : Visibility.Collapsed;
        PresetVoice.Visibility = preset ? Visibility.Visible : Visibility.Collapsed;
        VoiceDescription.Header = preset ? L("Style") : L("DesignDescription");
        VoiceDescription.PlaceholderText = preset ? L("StyleExample") : L("DesignExample");
        var rawDraft = IsRawVoiceDraft;
        VoiceTranscript.Visibility = VoiceSampleActions.Visibility = rawDraft ? Visibility.Visible : Visibility.Collapsed;
        VoiceTranscript.IsReadOnly = !available || pendingVoiceSample is null;
        VoicePreviewTitle.Text = L(rawDraft ? "VoiceReferenceSelection" : "AudioPreview");
        VoiceLanguage.Visibility = VoicePreviewText.Visibility = rawDraft ? Visibility.Collapsed : Visibility.Visible;
        VoicePreviewText.IsReadOnly = !available;
        VoiceApiAvailable.IsEnabled = available;
        VoiceApiIdentifier.Visibility = existing && selected!.ApiAvailable ? Visibility.Visible : Visibility.Collapsed;
        VoiceName.IsReadOnly = VoiceDescription.IsReadOnly = !available;
        VoiceLanguage.IsEnabled = ChooseVoiceSampleButton.IsEnabled = PresetVoice.IsEnabled = available;
        VoiceRecordingExample.IsEnabled = available || microphone is not null;
        VoiceSynthesisModel.IsEnabled = VoiceSynthesisSpeed.IsEnabled = available;
        VoiceSynthesisLanguage.IsEnabled = available && VoiceSynthesisModel.SelectedIndex != 2;
        RecordVoiceButton.IsEnabled = microphone is not null ? !changingMicrophone : available;
        SaveVoiceButton.Content = existing ? L("SaveVoiceChanges") : generated ? L("CreateVoice") : L("SaveVoice");
        SaveVoiceButton.Visibility = !existing || VoiceName.Text.Trim() != selected!.Name ||
            ReadVoiceSynthesis() != selected.SynthesisSettings
            ? Visibility.Visible : Visibility.Collapsed;
        SaveVoiceButton.IsEnabled = available && library is not null && (!generated || ready);
        VoiceEngineButton.Visibility = (generated || existing) && !ready ? Visibility.Visible : Visibility.Collapsed;
        VoiceEngineButton.IsEnabled = available;
        UseSavedVoiceButton.Visibility = existing ? Visibility.Visible : Visibility.Collapsed;
        UseSavedVoiceButton.IsEnabled = available;
        VoicePlayButton.IsEnabled = available && (IsRawVoiceDraft ? pendingVoiceSample is not null : ready);
        VoiceStopButton.IsEnabled = available && voicePreviewPlayer is not null;
    }

    private void LoadVoicePage(object sender, RoutedEventArgs args) => UpdateVoiceActions();

    private void OpenVoiceEngine(object sender, RoutedEventArgs args) => Navigation.SelectedItem = EngineTab;

    private async void ChangeVoiceApiAvailability(object sender, RoutedEventArgs args)
    {
        if (library is null || editingVoice || SavedVoicesList.SelectedItem is not ListViewItem { Tag: SavedVoice voice } item)
            return;
        editingVoice = true;
        UpdateActions();
        try
        {
            var updated = voice with { ApiAvailable = VoiceApiAvailable.IsChecked == true };
            await library.UpdateAsync(updated, lifetime.Token);
            item.Tag = updated;
        }
        catch (Exception error)
        {
            if (!closed)
            {
                VoiceApiAvailable.IsChecked = voice.ApiAvailable;
                ShowError(error.Message);
            }
        }
        finally
        {
            editingVoice = false;
            if (!closed) UpdateActions();
        }
    }

    private async void ChooseVoiceSample(object sender, RoutedEventArgs args)
    {
        choosingFile = true;
        UpdateActions();
        try
        {
            var file = await OpenFile(VoiceLibrary.AudioExtensions);
            if (file is null || closed)
                return;
            if ((await file.GetBasicPropertiesAsync()).Size > VoiceLibrary.MaxSampleBytes)
                throw new InvalidOperationException(L("ReferenceTooBig"));
            SetPendingVoiceSample(file, file.Name);
            if (string.IsNullOrWhiteSpace(VoiceName.Text))
            {
                var name = Path.GetFileNameWithoutExtension(file.Name);
                VoiceName.Text = name[..Math.Min(80, name.Length)];
            }
        }
        catch (Exception exception) { if (!closed) ShowError(exception.Message); }
        finally
        {
            choosingFile = false;
            if (!closed) UpdateActions();
        }
    }

    private void SetPendingVoiceSample(StorageFile file, string label)
    {
        if (!string.Equals(pendingVoiceSample?.Path, file.Path, StringComparison.OrdinalIgnoreCase))
        {
            StopVoicePreview();
            DiscardMicrophoneSample();
            pendingVoiceSample = file;
            VoiceTranscript.Text = "";
        }
        VoiceSampleName.Text = label;
    }

    private async void SaveVoice(object sender, RoutedEventArgs args)
    {
        if (library is null || editingVoice || activeJob is not null)
            return;
        var name = VoiceName.Text.Trim();
        var synthesis = ReadVoiceSynthesis();
        var transcript = ReadVoiceTranscript();
        if (name.Length == 0)
        {
            ShowError(L("VoiceNameRequired"));
            return;
        }
        Notice.IsOpen = false;
        editingVoice = true;
        UpdateActions();
        try
        {
            SavedVoice? saved;
            if (SelectedVoice is { } existing)
            {
                saved = existing with { Name = name, Synthesis = synthesis };
                await library.UpdateAsync(saved, lifetime.Token);
            }
            else if (VoiceSource.SelectedIndex is 1 or 2)
            {
                var request = BuildVoicePreviewRequest();
                if (request is null) return;
                var preview = await GenerateVoicePreview(request);
                if (preview is null || closed) return;
                using var audio = File.OpenRead(preview);
                saved = await library.CreateAsync(name, request.Text, ".wav", request.Instructions, audio,
                    lifetime.Token, VoiceApiAvailable.IsChecked == true, synthesis: synthesis);
            }
            else if (pendingVoiceSample is { } sample)
            {
                using var audio = File.OpenRead(sample.Path);
                saved = await library.CreateAsync(name, transcript, sample.FileType, null, audio,
                    lifetime.Token, VoiceApiAvailable.IsChecked == true, synthesis: synthesis);
            }
            else
            {
                ShowError(L("ReferenceRequired"));
                return;
            }
            if (saved is not null && !closed)
            {
                RefreshVoices(saved.Id);
                JobStatus.Text = L("VoiceSaved", saved.Name);
            }
        }
        catch (OperationCanceledException) when (closed) { }
        catch (Exception exception) { if (!closed) ShowError(exception.Message); }
        finally
        {
            editingVoice = false;
            if (!closed) UpdateActions();
        }
    }

    private void UseSavedVoice(object sender, RoutedEventArgs args)
    {
        if (SelectedVoice is not { } selected)
            return;
        StopVoicePreview();
        AssignProjectVoice(selected);
        Navigation.SelectedItem = StudioTab;
    }

    private async void DeleteVoice(object sender, RoutedEventArgs args)
    {
        if (sender is not MenuFlyoutItem { Tag: ListViewItem { Tag: SavedVoice selected } }
            || library is null || editingVoice || activeJob is not null || MicrophoneBusy)
            return;
        editingVoice = true;
        UpdateActions();
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = VoiceName.XamlRoot,
                Title = L("ConfirmDeleteVoice", selected.Name),
                PrimaryButtonText = L("DeleteVoice"),
                CloseButtonText = L("Cancel"),
                DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed)
                return;
            StopVoicePreview();
            library.Delete(selected);
            RefreshVoices(SelectedVoice?.Id == selected.Id ? null : SelectedVoice?.Id);
            JobStatus.Text = L("VoiceDeleted");
        }
        catch (Exception exception) { if (!closed) ShowError(exception.Message); }
        finally
        {
            editingVoice = false;
            if (!closed) UpdateActions();
        }
    }

}
