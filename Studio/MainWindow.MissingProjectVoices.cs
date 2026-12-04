using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

public sealed partial class MainWindow
{
    private sealed record MissingVoice(Guid Id, int Number, int SegmentCount, int ReadyCount, string Preview);

    private async Task<(Dictionary<Guid, Guid> Replacements, bool Imported)?> ResolveMissingProjectVoices(
        ForgeProject next, IReadOnlyList<SavedVoice> embedded, IReadOnlyDictionary<string, double> recorded)
    {
        var available = localProjectVoices.Concat(embedded).DistinctBy(voice => voice.Id).ToArray();
        var availableIds = available.Select(voice => voice.Id).ToHashSet();
        var replacements = new Dictionary<Guid, Guid>();
        if (next.Voices.All(range => range.Voice is not { } id || availableIds.Contains(id)))
            return (replacements, false);

        var remaining = await Task.Run(() => next.Parts()
            .Where(part => part.Settings.Voice is { } id && !availableIds.Contains(id))
            .GroupBy(part => part.Settings.Voice!.Value)
            .Select((group, index) => new MissingVoice(group.Key, index + 1, group.Count(),
                group.Count(part => recorded.ContainsKey(part.Key)), group.First().Text))
            .ToList());
        if (closed) return null;
        if (remaining.Count == 0) return (replacements, false);

        var token = lifetime.Token;
        var stagedVoices = new List<SavedVoice>();
        DirectoryInfo? stagingFolder = null;
        VoiceLibrary? stagedLibrary = null;
        Task? pendingImport = null;
        var busy = false;
        var count = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var missing = new ComboBox { Header = L("MissingProjectVoice"), HorizontalAlignment = HorizontalAlignment.Stretch };
        var preview = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis };
        var import = new Button { Content = L("ImportMissingVoice") };
        var existing = new ComboBox { Header = L("AvailableVoice"), HorizontalAlignment = HorizontalAlignment.Stretch };
        var replace = new Button { Content = L("UseExistingVoice") };
        var effect = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var feedback = new InfoBar { IsClosable = false };
        var options = new StackPanel
        {
            Spacing = 8, Children = { missing, preview, import, existing, effect, replace }
        };
        var layout = new StackPanel { Spacing = 10, Children = { count, options, feedback } };
        var dialog = CreateDialog("MissingVoicesTitle", layout, "SkipMissingVoices", "CancelProjectOpen");
        AutomationProperties.SetAutomationId(dialog, "MissingProjectVoicesDialog");
        AutomationProperties.SetAutomationId(missing, "MissingVoicePicker");
        AutomationProperties.SetAutomationId(existing, "ExistingVoicePicker");
        AutomationProperties.SetAutomationId(import, "ImportMissingVoiceButton");
        AutomationProperties.SetAutomationId(replace, "UseExistingVoiceButton");
        AutomationProperties.SetAutomationId(feedback, "MissingVoiceFeedback");

        missing.SelectionChanged += (_, _) => UpdateControls();
        existing.SelectionChanged += (_, _) => UpdateControls();
        import.Click += async (_, _) => await (pendingImport = StageSelectedArchive());
        dialog.Closing += (_, args) => { if (busy && !closed) args.Cancel = true; };
        replace.Click += (_, _) =>
        {
            if (missing.SelectedItem is not ComboBoxItem { Tag: MissingVoice original } ||
                existing.SelectedItem is not ComboBoxItem { Tag: SavedVoice voice }) return;
            replacements[original.Id] = voice.Id;
            remaining.Remove(original);
            feedback.IsOpen = false;
            RefreshOptions();
        };

        try
        {
            RefreshOptions();
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed) return null;
            if (stagedLibrary is not null && library is { } target)
            {
                foreach (var voice in stagedVoices)
                {
                    if (closed) return null;
                    using var audio = File.OpenRead(stagedLibrary.SamplePath(voice));
                    await target.RestoreAsync(voice, audio, token);
                }
                if (!closed) localProjectVoices = target.Load();
            }
            return (replacements, stagedVoices.Count > 0);
        }
        finally
        {
            if (pendingImport is not null) await pendingImport;
            if (stagingFolder is not null)
            {
                try { stagingFolder.Delete(recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        void RefreshOptions()
        {
            count.Text = remaining.Count == 0 ? L("MissingVoicesResolved") : L("MissingVoicesRemaining", remaining.Count);
            options.Visibility = remaining.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            dialog.PrimaryButtonText = L(remaining.Count == 0 ? "OpenProject" : "SkipMissingVoices");
            missing.ItemsSource = remaining.Select(voice => new ComboBoxItem
            {
                Content = L("MissingVoiceOption", voice.Number, voice.SegmentCount, voice.Id.ToString("N")[..8]),
                Tag = voice
            }).ToArray();
            existing.ItemsSource = available.Concat(stagedVoices)
                .OrderBy(voice => voice.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(voice => new ComboBoxItem { Content = voice.Name, Tag = voice })
                .ToArray();
            missing.SelectedIndex = remaining.Count > 0 ? 0 : -1;
            UpdateControls();
        }

        void UpdateControls()
        {
            var selection = (missing.SelectedItem as ComboBoxItem)?.Tag as MissingVoice;
            preview.Text = selection?.Preview ?? "";
            effect.Text = existing.Items.Count == 0 ? L("NoExistingVoices") :
                selection is { ReadyCount: > 0 } ? L("ReplaceMissingVoiceEffect", selection.ReadyCount) : "";
            missing.IsEnabled = !busy;
            existing.IsEnabled = !busy && existing.Items.Count > 0;
            import.IsEnabled = !busy && selection is not null && library is not null;
            replace.IsEnabled = !busy && selection is not null && existing.SelectedItem is not null;
            dialog.IsPrimaryButtonEnabled = !busy;
        }

        async Task StageSelectedArchive()
        {
            if (busy || missing.SelectedItem is not ComboBoxItem { Tag: MissingVoice original }) return;
            busy = true;
            feedback.IsOpen = false;
            UpdateControls();
            try
            {
                var file = await OpenFile(".q3fv");
                if (file is null || closed) return;
                stagingFolder ??= Directory.CreateTempSubdirectory("forge-project-voices-");
                stagedLibrary ??= new VoiceLibrary(stagingFolder.FullName);
                var voice = await VoiceArchive.Import(file.Path, stagedLibrary, _ => Task.FromResult(true), token, original.Id);
                if (voice is null || closed) return;
                stagedVoices.Add(voice);
                remaining.Remove(original);
                feedback.Severity = InfoBarSeverity.Success;
                feedback.Message = L("MissingVoiceImportStaged", voice.Name);
                feedback.IsOpen = true;
                RefreshOptions();
            }
            catch (Exception error)
            {
                if (!closed)
                {
                    feedback.Severity = InfoBarSeverity.Error;
                    feedback.Message = error.Message;
                    feedback.IsOpen = true;
                }
            }
            finally
            {
                busy = false;
                if (!closed) UpdateControls();
            }
        }
    }
}
