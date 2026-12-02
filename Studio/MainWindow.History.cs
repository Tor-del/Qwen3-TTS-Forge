using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

public sealed partial class MainWindow
{
    private SpeechHistory? history;
    private DispatcherQueueTimer? historyTimer;
    private readonly List<HistoryCard> historyCards = [];
    private bool changingHistorySelection;
    private bool deletingRecordings;

    private void InitializeHistory()
    {
        if (appRoot is null)
            return;
        history = new SpeechHistory(Path.Combine(appRoot, "studio-data", "history"));
        foreach (var recording in history.Load().Reverse())
            AddHistoryCard(recording, refresh: false);
        RefreshHistoryPresentation();
        historyTimer = DispatcherQueue.CreateTimer();
        historyTimer.Interval = TimeSpan.FromMilliseconds(250);
        historyTimer.Tick += (_, _) =>
        {
            if (jobClock.IsRunning)
                JobElapsed.Text = L("Elapsed", ClockTime(jobClock.Elapsed));
            foreach (var card in historyCards)
                card.UpdatePlayback();
            UpdateVoicePlayback();
            UpdateProjectPlayback();
            UpdateMicrophoneTimer();
        };
        historyTimer.Start();
    }

    private HistoryCard AddHistoryCard(SpeechRecording recording, bool refresh = true)
    {
        var card = new HistoryCard(recording, history!.AudioPath(recording), DispatcherQueue, ShowError, RenameRecording,
            WindowRoot.Resources);
        card.Volume = PlayerVolume;
        card.Save.Click += async (_, _) => await SaveAudio(card.Path, card.Recording.Name ?? $"qwen-{recording.Created:yyyyMMdd-HHmmss}");
        card.Remove.Click += async (_, _) => await DeleteRecordings([card]);
        card.HistorySelection.Checked += (_, _) => UpdateHistorySelection();
        card.HistorySelection.Unchecked += (_, _) => UpdateHistorySelection();
        historyCards.Insert(0, card);
        HistoryList.Items.Insert(0, card.HistoryRow);
        if (refresh) RefreshHistoryPresentation();
        return card;
    }

    private void RefreshHistoryPresentation()
    {
        HistoryTitle.Text = L("HistoryCount", historyCards.Count);
        HistoryEmpty.Visibility = historyCards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateHistorySelection();
    }

    private void SelectAllHistory(object sender, RoutedEventArgs args) => SetHistorySelection(true);
    private void ClearHistorySelection(object sender, RoutedEventArgs args) => SetHistorySelection(false);

    private void SetHistorySelection(bool selected)
    {
        changingHistorySelection = true;
        foreach (var card in historyCards)
            card.HistorySelection.IsChecked = selected;
        changingHistorySelection = false;
        UpdateHistorySelection();
    }

    private void UpdateHistorySelection()
    {
        if (changingHistorySelection || HistoryToolbar is null)
            return;
        var selected = historyCards.Count(card => card.HistorySelection.IsChecked == true);
        HistoryToolbar.Visibility = historyCards.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        SelectAllHistoryButton.IsEnabled = !deletingRecordings && selected < historyCards.Count;
        ClearHistorySelectionButton.IsEnabled = !deletingRecordings && selected > 0;
        DeleteSelectedHistoryButton.IsEnabled = !deletingRecordings && selected > 0;
        DeleteSelectedHistoryButton.Content = selected == 0 ? L("DeleteSelectedRecordings") : L("DeleteSelectedCount", selected);
    }

    private async void DeleteSelectedHistory(object sender, RoutedEventArgs args) =>
        await DeleteRecordings(historyCards.Where(card => card.HistorySelection.IsChecked == true).ToArray());

    private async Task DeleteRecordings(IReadOnlyList<HistoryCard> cards)
    {
        if (choosingFile || closed || deletingRecordings || cards.Count == 0)
            return;
        deletingRecordings = true;
        UpdateHistorySelection();
        try
        {
            var skip = false;
            if (!preferences.SkipRecordingDeleteConfirmation)
            {
                var checkbox = new CheckBox { Content = L("SkipRecordingDeleteConfirmation") };
                AutomationProperties.SetAutomationId(checkbox, "SkipRecordingDeleteConfirmation");
                var message = cards.Count == 1 ? L("HistoryDeleteMessage", cards[0].Recording.Title)
                    : L("HistoryDeleteManyMessage", cards.Count);
                var content = new StackPanel { Spacing = 12, Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, checkbox } };
                var dialog = CreateDialog(cards.Count == 1 ? "HistoryDeleteTitle" : "HistoryDeleteManyTitle", content, "DeleteRecording", "Cancel");
                dialog.DefaultButton = ContentDialogButton.Close;
                AutomationProperties.SetAutomationId(dialog, "DeleteRecordingsDialog");
                if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed)
                    return;
                skip = checkbox.IsChecked == true;
            }

            var removed = 0;
            Exception? firstFailure = null;
            foreach (var card in cards)
            {
                try
                {
                    card.ReleasePlayback();
                    history!.Delete(card.Recording);
                    card.Dispose();
                    historyCards.Remove(card);
                    HistoryList.Items.Remove(card.HistoryRow);
                    removed++;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    firstFailure ??= error;
                }
            }
            if (removed > 0 && skip)
                SavePreferences(preferences with { SkipRecordingDeleteConfirmation = true });
            if (firstFailure is not null)
                ShowError(cards.Count == 1 ? firstFailure.Message : L("HistoryDeletePartial", cards.Count - removed, firstFailure.Message));
        }
        catch (Exception error) { if (!closed) ShowError(error.Message); }
        finally
        {
            deletingRecordings = false;
            if (!closed) RefreshHistoryPresentation();
        }
    }

    private bool RenameRecording(HistoryCard card, string name)
    {
        if (choosingFile || closed)
            return false;
        if (!SpeechHistory.ValidName(name))
        {
            ShowError(L("InvalidRecordingName"));
            return false;
        }
        try
        {
            card.ReleasePlayback();
            var updated = history!.Rename(card.Recording, name);
            card.UpdateRecording(updated, history.AudioPath(updated));
            return true;
        }
        catch (Exception error) { if (!closed) ShowError(error.Message); }
        return false;
    }

    internal static string ClockTime(TimeSpan span) => span.TotalHours >= 1
        ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
        : $"{span.Minutes:00}:{span.Seconds:00}";

    private void CloseHistory()
    {
        historyTimer?.Stop();
        foreach (var card in historyCards)
            card.Dispose();
    }
}
