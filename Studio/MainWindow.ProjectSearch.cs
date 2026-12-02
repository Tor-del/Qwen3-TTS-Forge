using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

public sealed partial class MainWindow
{
    private const StringComparison SearchComparison = StringComparison.OrdinalIgnoreCase;

    private void OpenTextSearchAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if ((Navigation.SelectedItem as PivotItem) != StudioTab) return;
        OpenTextSearch(sender, new RoutedEventArgs());
        args.Handled = true;
    }

    private void ToggleTextSearch(object sender, RoutedEventArgs args)
    {
        if (ProjectTextSearchPanel.Visibility == Visibility.Visible) CloseTextSearch(sender, args);
        else OpenTextSearch(sender, args);
    }

    private void OpenTextSearch(object sender, RoutedEventArgs args)
    {
        if (project is null) return;
        ProjectTextSearchPanel.Visibility = Visibility.Visible;
        if (selectionLength > 0 && selectionStart + selectionLength <= project.Text.Length)
        {
            var selection = project.Text.AsSpan(selectionStart, selectionLength);
            if (!selection.Contains('\n')) ProjectFindText.Text = selection.ToString();
        }
        ProjectFindText.Focus(FocusState.Programmatic);
        ProjectFindText.SelectAll();
        UpdateTextSearchActions();
    }

    private void CloseTextSearch(object sender, RoutedEventArgs args)
    {
        ProjectTextSearchPanel.Visibility = Visibility.Collapsed;
        SetSearchStatus(null);
        SpeechText.Focus(FocusState.Programmatic);
    }

    private void ProjectFindChanged(object sender, TextChangedEventArgs args)
    {
        SetSearchStatus(null);
        UpdateTextSearchActions();
    }

    private void ProjectFindKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Escape) CloseTextSearch(sender, args);
        else if (args.Key == VirtualKey.Enter)
        {
            if ((sender as TextBox) == ProjectReplacement) ReplaceProjectMatch(sender, args);
            else FindMatch(backward: false);
        }
        else return;
        args.Handled = true;
    }

    private void UpdateTextSearchActions()
    {
        if (ProjectReplaceAll is null || ProjectFindNext is null) return;
        var canFind = project is { Text.Length: > 0 } && ProjectFindText.Text.Length > 0;
        ProjectFindNext.IsEnabled = ProjectFindPrevious.IsEnabled = canFind;
        ProjectReplaceOne.IsEnabled = ProjectReplaceAll.IsEnabled = canFind && ProjectEditable;
    }

    private void FindProjectText(object sender, RoutedEventArgs args) =>
        FindMatch(backward: sender is Button { Tag: "previous" });

    private bool FindMatch(bool backward)
    {
        if (project is not { Text.Length: > 0 } current || ProjectFindText.Text is not { Length: > 0 } query) return false;
        if (pendingProjectPlan) ReplanProject();
        var text = current.Text;
        var start = Math.Clamp(backward ? selectionStart : selectionStart + selectionLength, 0, text.Length);
        var index = backward ? text[..start].LastIndexOf(query, SearchComparison) : text.IndexOf(query, start, SearchComparison);
        if (index < 0) index = backward ? text.LastIndexOf(query, SearchComparison) : text.IndexOf(query, SearchComparison);
        if (index >= 0) SelectProjectText(index, query.Length);
        SetSearchStatus(index < 0 ? L("NoTextMatches") : null);
        return index >= 0;
    }

    private void ReplaceProjectMatch(object sender, RoutedEventArgs args)
    {
        if (!ProjectEditable || project is not { } current || ProjectFindText.Text is not { Length: > 0 } query) return;
        if (selectionLength != query.Length || !current.Text.AsSpan(selectionStart, selectionLength).Equals(query, SearchComparison))
            if (!FindMatch(backward: false)) return;
        var offset = selectionStart;
        var replacement = ProjectReplacement.Text;
        current.ReplaceTextKeepingVoice(offset, query.Length, replacement);
        ApplySearchEdits(offset + replacement.Length);
        FindMatch(backward: false);
    }

    private void ReplaceAllProjectMatches(object sender, RoutedEventArgs args)
    {
        if (!ProjectEditable || project is not { } current || ProjectFindText.Text is not { Length: > 0 } query) return;
        var offsets = new List<int>();
        var text = current.Text;
        var replacement = ProjectReplacement.Text;
        var matched = false;
        for (var index = text.IndexOf(query, SearchComparison); index >= 0; index = text.IndexOf(query, index + query.Length, SearchComparison))
        {
            matched = true;
            if (!text.AsSpan(index, query.Length).SequenceEqual(replacement)) offsets.Add(index);
        }
        if (offsets.Count > 0)
        {
            current.ReplaceTextMatches(offsets, query.Length, replacement);
            ApplySearchEdits(offsets[0]);
        }
        SetSearchStatus(matched ? L("TextReplacements", offsets.Count) : L("NoTextMatches"));
    }

    private void ApplySearchEdits(int caret)
    {
        paintingEditor = true;
        try { SetEditorText(project!.Text); }
        finally { paintingEditor = false; }
        TextCount.Text = L("Characters", project.Text.Length);
        QueueProjectSave();
        ReplanProject();
        SelectProjectText(Math.Clamp(caret, 0, project.Text.Length), 0);
    }

    private void SetSearchStatus(string? text)
    {
        if (ProjectFindStatus is null) return;
        ProjectFindStatus.Text = text ?? "";
        ProjectFindStatus.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }
}
