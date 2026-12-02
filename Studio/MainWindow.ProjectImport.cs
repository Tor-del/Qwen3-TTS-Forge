using System.Text;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

public sealed partial class MainWindow
{
    private async void ImportText(object sender, RoutedEventArgs args)
    {
        if (!ProjectEditable || project is not { } current || projectDatabase is not { } database ||
            projectPath is not { } path || projectLock is not { } heldLock) return;
        choosingFile = true;
        UpdateActions();
        try
        {
            var file = await OpenFile(".txt", ".md", ".fb2", ".zip", ".fbz", ".epub");
            if (file is null || closed) return;
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var sections = await ReadImport(file.Path, file.Name, cancel);
            if (sections is null || closed) return;
            var replacing = current.Text.Length > 0;
            var selected = await ConfirmTextImport(file.Name, sections, replacing);
            if (selected.Count == 0 || closed) return;
            CommitProjectTitle();
            if (!SaveProjectChanges()) return;
            var next = new ForgeProject
            {
                Id = current.Id, Title = current.Title, Compact = current.Compact, Language = current.Language,
                Speed = current.Speed, IncludeVoices = current.IncludeVoices,
                ShowLongSectionWarnings = current.ShowLongSectionWarnings
            };
            var book = file.FileType.ToLowerInvariant() is ".epub" or ".fb2" or ".zip" or ".fbz";
            var indexed = book || sections.Count > 1 || sections.Any(section => section.Title is not null);
            var text = new StringBuilder();
            foreach (var index in selected)
            {
                var section = sections[index];
                if (text.Length > 0 && book) text.Append("\n\n");
                if (indexed)
                {
                    if (text.Length > 0) next.Cuts.Add(text.Length);
                    next.Chapters.Add(new(text.Length, ChapterTitle(section, index)));
                }
                text.Append(section.Text);
            }
            next.Text = text.ToString();
            ReleaseProjectMedia();
            await Task.Run(() => database.Save(next, null, [], clearAudio: true));
            if (closed) return;
            ApplyProject(next, path, heldLock, database, [], []);
            JobStatus.Text = L("ProjectTextImported", file.Name);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!closed) ShowError(error.Message); }
        finally
        {
            choosingFile = false;
            if (!closed) UpdateActions();
        }
    }

    private async Task<List<ImportedSection>?> ReadImport(string path, string name, CancellationTokenSource cancel)
    {
        var token = cancel.Token;
        var read = Task.Run(() => BookImport.Read(path, token), token);
        if (await Task.WhenAny(read, Task.Delay(250, token)) == read) return await read;
        if (closed) return null;
        var dialog = new ContentDialog
        {
            XamlRoot = WindowRoot.XamlRoot, RequestedTheme = WindowRoot.RequestedTheme,
            Title = L("ReadingBookImport"), CloseButtonText = L("Cancel"),
            Content = new StackPanel
            {
                Spacing = 12, Children =
                {
                    new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap },
                    new ProgressBar { IsIndeterminate = true },
                }
            }
        };
        var dismissed = dialog.ShowAsync().AsTask();
        if (await Task.WhenAny(read, dismissed) == dismissed)
        {
            cancel.Cancel();
            try { await read; }
            catch (Exception) when (cancel.IsCancellationRequested) { }
            return null;
        }
        if (!closed) dialog.Hide();
        await dismissed;
        return await read;
    }

    private async Task<List<int>> ConfirmTextImport(string name, List<ImportedSection> sections, bool replacing)
    {
        var preview = new TextBlock
        {
            MaxLines = 4, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
            Text = ImportPreview(sections[0])
        };
        AutomationProperties.SetAutomationId(preview, "ProjectImportPreview");
        var layout = new StackPanel
        {
            Spacing = 12, Children =
            {
                new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold }
            }
        };
        if (replacing)
        {
            layout.Children.Add(new InfoBar
            {
                IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning,
                Message = L("ReplaceProjectTextWarning")
            });
        }
        var dialog = CreateDialog("ImportProjectText", layout, replacing ? "ReplaceProjectText" : "ImportProjectText", "Cancel");
        if (replacing) dialog.DefaultButton = ContentDialogButton.Close;
        AutomationProperties.SetAutomationId(dialog, "ProjectTextImportDialog");
        ListView? list = null;
        if (sections.Count > 1)
        {
            var all = new Button { Content = L("ImportSelectAll") };
            var none = new Button { Content = L("ImportClearSelection") };
            list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 210 };
            AutomationProperties.SetAutomationId(list, "ImportChapterList");
            AutomationProperties.SetName(list, L("ProjectChapters"));
            for (var index = 0; index < sections.Count; index++)
                list.Items.Add(new ListViewItem { Content = ChapterTitle(sections[index], index), Tag = index });
            list.SelectAll();
            all.Click += (_, _) => list.SelectAll();
            none.Click += (_, _) => list.SelectedItems.Clear();
            list.SelectionChanged += (_, change) =>
            {
                var item = change.AddedItems.OfType<ListViewItem>().FirstOrDefault()
                    ?? list.SelectedItems.OfType<ListViewItem>().FirstOrDefault();
                preview.Text = item?.Tag is int index ? ImportPreview(sections[index]) : "";
                dialog.IsPrimaryButtonEnabled = list.SelectedItems.Count > 0;
            };
            layout.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { all, none } });
            layout.Children.Add(list);
            dialog.IsPrimaryButtonEnabled = list.SelectedItems.Count > 0;
        }
        layout.Children.Add(preview);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return [];
        return list is null ? [0] : list.SelectedItems.OfType<ListViewItem>().Select(item => (int)item.Tag).Order().ToList();
    }

    private static string ChapterTitle(ImportedSection section, int index) =>
        section.Title ?? L("ImportedChapter", index + 1);

    private static string ImportPreview(ImportedSection section)
    {
        var text = section.Text.AsSpan().TrimStart();
        if (text.Length <= 480) return text.ToString();
        return text[..(char.IsHighSurrogate(text[479]) ? 479 : 480)].ToString() + "…";
    }

    private void ToggleChapters(object sender, RoutedEventArgs args)
    {
        if (ChapterNavigation.IsPaneOpen)
        {
            ChapterNavigation.IsPaneOpen = false;
            return;
        }
        if (project is not { Chapters.Count: > 0 } current) return;
        var style = (Style)WindowRoot.Resources["ChapterNavigationButtonStyle"];
        ProjectChapterList.ItemsSource = current.Chapters.Select(chapter =>
        {
            var row = new Button
            {
                Style = style, Tag = chapter, Content = new TextBlock { Text = chapter.Title, TextWrapping = TextWrapping.Wrap }
            };
            AutomationProperties.SetName(row, chapter.Title);
            row.Click += JumpToChapter;
            return row;
        }).ToArray();
        ChapterNavigation.IsPaneOpen = true;
    }

    private void CloseChapters(object sender, RoutedEventArgs args) => ChapterNavigation.IsPaneOpen = false;

    private void JumpToChapter(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: ProjectChapter chapter } || pendingProjectPlan) return;
        ChapterNavigation.IsPaneOpen = false;
        SelectProjectText(chapter.Start, 0);
        SpeechText.Document.Selection.ScrollIntoView(PointOptions.Start);
        SpeechText.Focus(FocusState.Programmatic);
    }
}
