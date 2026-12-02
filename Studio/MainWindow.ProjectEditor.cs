using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

public sealed partial class MainWindow
{
    private int selectionStart;
    private int selectionLength;
    private bool paintingEditor;
    private bool paintedTimelineText;
    private bool editorHasCaret;
    private (int Start, int Length) editorMenuSelection;
    private (int Start, int End)? editorMergeBounds;
    private int? editorSplitPosition;
    private List<(int Start, int Length)> longSections = [];
    private int nextLongSection;
    private int editorZoom = 100;
    private double baseEditorFontSize;
    private Dictionary<Guid, Color> voiceSwatches = [];
    private readonly List<(Guid Id, Button Button)> studioVoiceRows = [];
    private Button? studioVoiceDragSource;
    private Button? suppressedStudioVoiceClick;
    private uint studioVoicePointerId;
    private Windows.Foundation.Point studioVoiceDragStart;
    private Windows.Foundation.Point studioVoiceGrabOffset;
    private bool studioVoiceDragMoved;
    private bool studioVoiceDragFromFavorites;
    private Border? studioVoiceDropTarget;
    private Brush? studioVoiceDropBorderBrush;

    private Color VoiceColor(Guid? voice) => voice is { } id
        ? voiceSwatches.GetValueOrDefault(id, VoicePalette.Unassigned) : VoicePalette.Unassigned;

    private Border CreateVoiceSwatch(Guid id) => new()
    {
        Width = 12, Height = 12, CornerRadius = new CornerRadius(4),
        VerticalAlignment = VerticalAlignment.Center, Background = new SolidColorBrush(VoiceColor(id))
    };

    private void RefreshStudioVoiceList()
    {
        var ids = projectVoices.Select(voice => voice.Id)
            .Concat(project?.Voices.Select(range => range.Voice).OfType<Guid>() ?? []).ToHashSet();
        if (!ids.SetEquals(voiceSwatches.Keys))
        {
            voiceSwatches = VoicePalette.Create(ids);
            foreach (var (id, swatch) in libraryVoiceSwatches)
                swatch.Background = new SolidColorBrush(VoiceColor(id));
        }
        FilterStudioVoices();
    }

    private void StudioVoiceSearchChanged(object sender, TextChangedEventArgs args) => FilterStudioVoices();

    private void FilterStudioVoices()
    {
        if (StudioVoicesList is null || StudioFavoriteVoices is null) return;
        var favorites = (preferences.FavoriteVoices ?? []).ToHashSet();
        var query = StudioVoiceSearch.Text.Trim();
        var matches = projectVoices.Where(voice =>
            System.Globalization.CultureInfo.CurrentCulture.CompareInfo.IndexOf(voice.Name, query,
                System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreNonSpace) >= 0).ToArray();
        studioVoiceRows.Clear();
        var pinned = matches.Where(voice => favorites.Contains(voice.Id)).Select(voice => CreateVoiceButton(voice, pinnedRow: true)).ToArray();
        var all = matches.Select(voice => CreateVoiceButton(voice, pinnedRow: false)).ToArray();
        StudioFavoriteVoices.ItemsSource = pinned;
        StudioFavoriteVoices.Visibility = pinned.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        StudioVoicesList.ItemsSource = all;
        StudioVoiceHint.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        StudioVoiceHint.Text = L(projectVoices.Count == 0 ? "StudioVoiceHint" : "StudioVoiceNoMatches");
        SyncVoiceSettings();

        Grid CreateVoiceButton(SavedVoice voice, bool pinnedRow)
        {
            var swatch = CreateVoiceSwatch(voice.Id);
            var name = new TextBlock { Text = voice.Name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var row = new Grid { ColumnSpacing = 10, Margin = new Thickness(0, 0, 32, 0),
                Children = { swatch, name } };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(name, 1);
            var item = new Button
            {
                Content = row, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, MinHeight = 38, Tag = voice.Id,
            };
            item.Click += (_, _) =>
            {
                if (!studioVoiceDragMoved && suppressedStudioVoiceClick != item) AssignProjectVoice(voice);
            };
            var favorite = favorites.Contains(voice.Id);
            var favoriteAction = new MenuFlyoutItem
            {
                Text = L(favorite ? "RemoveVoiceFavorite" : "AddVoiceFavorite"),
                Icon = new SymbolIcon(Symbol.Favorite)
            };
            favoriteAction.Click += (_, _) => SetVoiceFavorite(voice.Id, !favorite);
            item.AddHandler(UIElement.PointerPressedEvent,
                new PointerEventHandler((sender, args) => StartStudioVoiceDrag(sender, args, pinnedRow)), true);
            item.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(MoveStudioVoiceDrag), true);
            item.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(FinishStudioVoiceDrag), true);
            item.PointerCaptureLost += CancelStudioVoiceDrag;
            item.ContextFlyout = new MenuFlyout { Items = { favoriteAction } };
            var settings = voice.SynthesisSettings;
            AutomationProperties.SetName(item, voice.Name);
            var model = settings.RussianStress ? L("RussianStressModel") : settings.Compact ? "0.6B" : "1.7B";
            ToolTipService.SetToolTip(item, $"{voice.Name} · {L(settings.Language)} · {model} · {settings.Speed:0.##}×");
            var star = new Button
            {
                Content = new FontIcon { Glyph = favorite ? "\uE735" : "\uE734", FontSize = 15 },
                Style = (Style)WindowRoot.Resources["RecordingActionStyle"], Opacity = 0, IsHitTestVisible = false,
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 0, 4, 0)
            };
            AutomationProperties.SetName(star, favoriteAction.Text);
            AutomationProperties.SetAutomationId(star, pinnedRow ? $"PinnedFavorite-{voice.Id:N}" : $"Favorite-{voice.Id:N}");
            ToolTipService.SetToolTip(star, favoriteAction.Text);
            star.Click += (_, _) => SetVoiceFavorite(voice.Id, !favorite);
            studioVoiceRows.Add((voice.Id, item));
            var container = new Grid { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Children = { item, star } };
            container.PointerEntered += (_, _) => { star.Opacity = 1; star.IsHitTestVisible = true; };
            container.PointerExited += (_, _) => { star.Opacity = star.FocusState == FocusState.Unfocused ? 0 : 1; star.IsHitTestVisible = false; };
            star.GotFocus += (_, _) => star.Opacity = 1;
            star.LostFocus += (_, _) => { if (!star.IsHitTestVisible) star.Opacity = 0; };
            return container;
        }
    }

    private bool SetVoiceFavorite(Guid voice, bool favorite)
    {
        var favorites = (preferences.FavoriteVoices ?? []).ToHashSet();
        if (!(favorite ? favorites.Add(voice) : favorites.Remove(voice))) return false;
        if (!SavePreferences(preferences with { FavoriteVoices = favorites.ToArray() })) return false;
        FilterStudioVoices();
        return true;
    }

    private void StartStudioVoiceDrag(object sender, PointerRoutedEventArgs args, bool fromFavorites)
    {
        if (!ProjectEditable || studioVoiceDragSource is not null || sender is not Button item) return;
        var point = args.GetCurrentPoint(StudioVoicePanel);
        if (!point.Properties.IsLeftButtonPressed ||
            (item.PointerCaptures?.Any(pointer => pointer.PointerId == args.Pointer.PointerId) != true && !item.CapturePointer(args.Pointer))) return;
        studioVoiceDragSource = item;
        studioVoiceDragFromFavorites = fromFavorites;
        studioVoicePointerId = args.Pointer.PointerId;
        studioVoiceDragStart = point.Position;
        studioVoiceGrabOffset = args.GetCurrentPoint(item).Position;
    }

    private void MoveStudioVoiceDrag(object sender, PointerRoutedEventArgs args)
    {
        if (studioVoiceDragSource is not { Tag: Guid voice } source || (sender as Button) != source ||
            args.Pointer.PointerId != studioVoicePointerId) return;
        var position = args.GetCurrentPoint(StudioVoicePanel).Position;
        if (!studioVoiceDragMoved && Math.Abs(position.X - studioVoiceDragStart.X) + Math.Abs(position.Y - studioVoiceDragStart.Y) < 6) return;
        if (!studioVoiceDragMoved)
        {
            studioVoiceDragMoved = true;
            source.Opacity = 0.45;
            var label = new Grid { ColumnSpacing = 10 };
            label.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            label.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            label.Children.Add(new Border
            {
                Width = 12, Height = 12, CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(VoiceColor(voice))
            });
            var name = new TextBlock { Text = AutomationProperties.GetName(source), TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(name, 1);
            label.Children.Add(name);
            var card = new Border
            {
                Width = source.ActualWidth, Height = source.ActualHeight, Background = source.Background,
                Child = label, Padding = new Thickness(12, 0, 12, 0), CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(1), BorderBrush = (Brush)StudioVoiceDragLayer.Resources["DraggedVoiceOutline"]
            };
            StudioVoiceDragLayer.Children.Add(card);
        }
        var dragPoint = args.GetCurrentPoint(StudioVoiceDragLayer).Position;
        if (StudioVoiceDragLayer.Children.FirstOrDefault() is { } preview)
        {
            Canvas.SetLeft(preview, dragPoint.X - studioVoiceGrabOffset.X);
            Canvas.SetTop(preview, dragPoint.Y - studioVoiceGrabOffset.Y);
        }
        var target = StudioVoiceTarget(args);
        if (target != studioVoiceDropTarget)
        {
            ClearStudioVoiceDropTarget();
            if (target is not null)
            {
                studioVoiceDropTarget = target;
                studioVoiceDropBorderBrush = target.BorderBrush;
                target.BorderBrush = (Brush)StudioVoicePanel.Resources["StudioVoiceDropBrush"];
            }
        }
        args.Handled = true;
    }

    private Border? StudioVoiceTarget(PointerRoutedEventArgs args)
    {
        var target = studioVoiceDragFromFavorites ? StudioRegularDropZone : StudioFavoriteDropZone;
        var point = args.GetCurrentPoint(target).Position;
        return ProjectEditable && point.X >= 0 && point.Y >= 0 && point.X < target.ActualWidth && point.Y < target.ActualHeight
            ? target : null;
    }

    private void FinishStudioVoiceDrag(object sender, PointerRoutedEventArgs args)
    {
        if (studioVoiceDragSource is not { Tag: Guid voice } source || (sender as Button) != source ||
            args.Pointer.PointerId != studioVoicePointerId) return;
        var wasDrag = studioVoiceDragMoved;
        var target = wasDrag ? StudioVoiceTarget(args) : null;
        ClearStudioVoiceDrag();
        if (wasDrag)
        {
            args.Handled = true;
            suppressedStudioVoiceClick = source;
            DispatcherQueue.TryEnqueue(() => { if (suppressedStudioVoiceClick == source) suppressedStudioVoiceClick = null; });
        }
        if (target is not null) SetVoiceFavorite(voice, target == StudioFavoriteDropZone);
    }

    private void CancelStudioVoiceDrag(object sender, PointerRoutedEventArgs args)
    {
        var source = studioVoiceDragSource;
        if ((sender as Button) != source || args.Pointer.PointerId != studioVoicePointerId) return;
        DispatcherQueue.TryEnqueue(() => { if (studioVoiceDragSource == source) ClearStudioVoiceDrag(); });
    }

    private void ClearStudioVoiceDrag()
    {
        if (studioVoiceDragSource is { } source) source.Opacity = 1;
        studioVoiceDragSource = null;
        studioVoiceDragMoved = false;
        StudioVoiceDragLayer.Children.Clear();
        ClearStudioVoiceDropTarget();
    }

    private void ClearStudioVoiceDropTarget()
    {
        if (studioVoiceDropTarget is { } target) target.BorderBrush = studioVoiceDropBorderBrush;
        studioVoiceDropTarget = null;
        studioVoiceDropBorderBrush = null;
    }

    private void ProjectEditorFocused(object sender, RoutedEventArgs args)
    {
        editorHasCaret = true;
        if (!applyingProject && !paintingEditor) ReadProjectSelection();
    }

    private int CaretCharacter => project is { Text.Length: > 0 } current && selectionStart == current.Text.Length
        ? selectionStart - 1 : selectionStart;

    private (int Start, int Length)? VoiceTarget =>
        selectionLength > 0 ? (selectionStart, selectionLength) :
        editorHasCaret && project?.RangeAt(CaretCharacter) is { Voice: not null } range ? project.VoiceTargetAt(range, CaretCharacter) : null;

    private void SetEditorText(string text)
    {
        var wasReadOnly = SpeechText.IsReadOnly;
        SpeechText.IsReadOnly = false;
        try { SpeechText.Document.SetText(TextSetOptions.None, text.Replace('\n', '\r')); }
        finally { SpeechText.IsReadOnly = wasReadOnly; }
    }

    private string ReadEditorText()
    {
        SpeechText.Document.GetText(TextGetOptions.NoHidden, out var text);
        if (text.EndsWith('\r')) text = text[..^1];
        return text.Replace("\r\n", "\n").Replace('\r', '\n');
    }

    private void ReplaceEditorText(int position, int length, string input, bool unassigned = false, bool attachToPrevious = false)
    {
        if (project is null || (input.Length == 0 && length == 0)) return;
        var oldText = project.Text;
        var wasReadOnly = SpeechText.IsReadOnly;
        paintingEditor = true;
        SpeechText.IsReadOnly = false;
        try
        {
            var document = SpeechText.Document;
            document.GetRange(position, position + length).SetText(TextSetOptions.None,
                input.Replace("\r\n", "\r").Replace('\n', '\r'));
            var newText = ReadEditorText();
            var count = newText.Length - (oldText.Length - length);
            if (count >= 0 && newText.AsSpan(0, position).SequenceEqual(oldText.AsSpan(0, position)) &&
                newText.AsSpan(position + count).SequenceEqual(oldText.AsSpan(position + length)))
                project.ReplaceTextAt(position, length, newText.Substring(position, count), unassigned, attachToPrevious);
            else project.ChangeText(newText);
            var caret = Math.Clamp(position + Math.Max(0, count), 0, project.Text.Length);
            document.Selection.SetRange(caret, caret);
            document.Selection.ScrollIntoView(PointOptions.Start);
        }
        finally
        {
            SpeechText.IsReadOnly = wasReadOnly;
            paintingEditor = false;
        }
        editorHasCaret = true;
        SpeechText.Focus(FocusState.Programmatic);
        TextCount.Text = L("Characters", project.Text.Length);
        ReadProjectSelection();
        InvalidateProjectPlan();
    }

    private bool CanInsertStressMark => ProjectEditable && editorHasCaret && selectionLength == 0 &&
        project is { } current && ForgeProject.CanAddStressMark(current.Text, selectionStart);

    private void InsertStressMark(object sender, RoutedEventArgs args)
    {
        if (CanInsertStressMark)
            ReplaceEditorText(selectionStart, 0, ForgeProject.StressMark, attachToPrevious: true);
    }

    private void ChangeEditorZoom(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string delta }) return;
        ApplyEditorZoom(delta switch { "-1" => editorZoom - 10, "1" => editorZoom + 10, _ => 100 });
        SavePreferences(preferences with { EditorZoom = editorZoom });
    }

    private void ApplyEditorZoom(int zoom)
    {
        if (baseEditorFontSize == 0) baseEditorFontSize = SpeechText.FontSize;
        editorZoom = Math.Clamp(zoom, 70, 220);
        SpeechText.FontSize = baseEditorFontSize * editorZoom / 100;
        EditorZoomReset.Content = $"{editorZoom}%";
        EditorZoomOut.IsEnabled = editorZoom > 70;
        EditorZoomIn.IsEnabled = editorZoom < 220;
        PaintVoiceRanges();
    }

    private async void PasteProjectText(object sender, TextControlPasteEventArgs args)
    {
        args.Handled = true;
        ReadProjectSelection();
        await PasteEditorText(selectionStart, selectionLength);
    }

    private async Task PasteEditorText(int start, int length)
    {
        var owner = project;
        if (owner is null || !ProjectEditable) return;
        var before = owner.Text;
        try
        {
            var clip = Clipboard.GetContent();
            if (!clip.Contains(StandardDataFormats.Text)) return;
            var input = await clip.GetTextAsync();
            if (!closed && owner == project && ProjectEditable && owner.Text == before && input.Length > 0)
                ReplaceEditorText(start, length, input);
        }
        catch (Exception error) { if (!closed) ShowError(error.Message); }
    }

    private void OpenEditorContextMenu(object sender, object args)
    {
        ReadProjectSelection();
        var editable = ProjectEditable;
        var hasSelection = selectionLength > 0;
        editorMenuSelection = editorHasCaret || hasSelection
            ? (selectionStart, selectionLength) : (project?.Text.Length ?? 0, 0);
        EditorCutItem.IsEnabled = EditorDeleteItem.IsEnabled = editable && hasSelection;
        EditorCopyItem.IsEnabled = hasSelection;
        EditorSelectAllItem.IsEnabled = project is { Text.Length: > 0 };
        EditorMergeItem.IsEnabled = editorMergeBounds is not null;
        EditorSplitItem.IsEnabled = editorSplitPosition is not null;
        EditorRecalculateSelectionItem.Visibility = editable && !pendingProjectPlan && (hasSelection || editorHasCaret) &&
            LongSegmentsInSelection().Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateEditorBoundaryCommands(editable);
        try { EditorPasteItem.IsEnabled = editable && Clipboard.GetContent().Contains(StandardDataFormats.Text); }
        catch (System.Runtime.InteropServices.COMException) { EditorPasteItem.IsEnabled = editable; }

        EditorVoiceMenu.Items.Clear();
        EditorVoiceMenu.IsEnabled = editable && VoiceTarget is not null && projectVoices.Count > 0;
        if (!EditorVoiceMenu.IsEnabled || project is null || VoiceTarget is not { } target) return;
        var assigned = project.RangeAt(target.Start);
        foreach (var voice in projectVoices)
        {
            var item = new MenuFlyoutItem { Text = voice.Name };
            if (assigned is not null && assigned.End >= target.Start + target.Length && assigned.Voice == voice.Id)
                item.Icon = new SymbolIcon(Symbol.Accept);
            item.Click += (_, _) => AssignProjectVoice(voice, target);
            EditorVoiceMenu.Items.Add(item);
        }
    }

    private async void ExecuteEditorCommand(object sender, RoutedEventArgs args)
    {
        if (project is null || sender is not MenuFlyoutItem { Tag: string command }) return;
        var (start, length) = editorMenuSelection;
        if (command == "selectAll")
        {
            editorHasCaret = true;
            SpeechText.Document.Selection.SetRange(0, project.Text.Length);
            SpeechText.Focus(FocusState.Programmatic);
            ReadProjectSelection();
            return;
        }
        if (command == "paste")
        {
            await PasteEditorText(start, length);
            return;
        }
        if (length == 0 || (command != "copy" && !ProjectEditable)) return;
        try
        {
            if (command is "cut" or "copy")
            {
                var data = new DataPackage();
                data.SetText(project.Text.Substring(start, length).Replace("\n", "\r\n"));
                Clipboard.SetContent(data);
            }
            if (command is "cut" or "delete") ReplaceEditorText(start, length, "");
        }
        catch (Exception error) { if (!closed) ShowError(error.Message); }
    }

    private void ProjectTextChanged()
    {
        if (project is null || applyingProject || paintingEditor) return;
        var text = ReadEditorText();
        if (project.Text == text) return;
        project.ChangeText(text);
        TextCount.Text = L("Characters", text.Length);
        ReadProjectSelection();
        InvalidateProjectPlan();
    }

    private void ProjectSelectionChanged(object sender, RoutedEventArgs args)
    {
        if (project is null || applyingProject || paintingEditor) return;
        ReadProjectSelection();
    }

    private void ReadProjectSelection()
    {
        if (project is null) return;
        var selection = SpeechText.Document.Selection;
        var start = Math.Clamp(selection.StartPosition, 0, project.Text.Length);
        var end = Math.Clamp(selection.EndPosition, start, project.Text.Length);
        if (end > start)
        {
            if (start > 0 && char.IsLowSurrogate(project.Text[start]) && char.IsHighSurrogate(project.Text[start - 1])) start--;
            if (end < project.Text.Length && char.IsLowSurrogate(project.Text[end]) && char.IsHighSurrogate(project.Text[end - 1])) end++;
        }
        selectionStart = start;
        selectionLength = end - start;
        if (!pendingProjectPlan && !selectingTimelineText && timelineEditorSelection != (selectionStart, selectionLength))
        {
            timelineEditorSelection = null;
            if (selectionLength > 0)
            {
                var first = projectParts.FindIndex(part => part.Start < end && part.Start + part.Length > start);
                var last = first;
                while (last >= 0 && last + 1 < projectParts.Count && projectParts[last + 1].Start < end) last++;
                if (first < 0 || first == last) SetTimelineSelection(first);
                else SetTimelineSelection(first, Enumerable.Range(first, last - first + 1).ToArray());
            }
            else SetTimelineSelection(VoiceTarget is not null
                ? projectParts.FindIndex(part => part.Start <= CaretCharacter && CaretCharacter < part.Start + part.Length) : -1);
            UpdateTimelineTextPaint();
        }
        UpdateProjectActions();
        SyncVoiceSettings();
    }

    private void SyncVoiceSettings()
    {
        if (project is null || StudioVoicesList is null) return;
        Guid? voice = null;
        var scope = L("ProjectNoVoiceScope");
        if (VoiceTarget is { } target)
        {
            voice = project.RangeAt(target.Start)?.Voice;
            var end = target.Start + target.Length;
            var cursor = target.Start;
            var mixed = false;
            foreach (var range in project.Voices)
            {
                if (range.End <= target.Start) continue;
                if (range.Start >= end) break;
                if ((cursor < range.Start && voice is not null) || range.Voice != voice) mixed = true;
                cursor = range.End;
            }
            if (cursor < end && voice is not null) mixed = true;
            if (mixed) voice = null;
            scope = L(selectionLength == 0 ? "ProjectCaretScope" : mixed ? "ProjectMixedScope" : "ProjectSelectedScope", target.Length);
        }
        VoiceSettingsScope.Text = scope;
        var currentVoiceStyle = (Style)WindowRoot.Resources["CurrentStudioVoiceStyle"];
        foreach (var (id, row) in studioVoiceRows)
        {
            var style = id == voice ? currentVoiceStyle : null;
            if (row.Style != style) row.Style = style;
            AutomationProperties.SetItemStatus(row, id == voice ? L("StudioCurrentVoice") : "");
        }
    }

    private void AssignProjectVoice(SavedVoice voice, (int Start, int Length)? selection = null)
    {
        if (project is null || applyingProject || initializing || !ProjectEditable ||
            (selection ?? VoiceTarget) is not { } target)
        {
            DispatcherQueue.TryEnqueue(SyncVoiceSettings);
            return;
        }
        var settings = voice.SynthesisSettings;
        project.AssignVoice(target.Start, target.Length, new SpeechSettings(voice.Id, settings.Language, settings.Speed, settings.Compact, settings.RussianStress));
        InvalidateProjectPlan();
    }

    private void ProjectVoiceEmbeddingChanged(DependencyObject sender, DependencyProperty property)
    {
        if (project is null || applyingProject) return;
        project.IncludeVoices = IncludeProjectVoices.IsChecked == true;
        QueueProjectSave();
    }

    private void ProjectLongWarningsChanged(DependencyObject sender, DependencyProperty property)
    {
        if (project is null || applyingProject) return;
        project.ShowLongSectionWarnings = LongSectionWarningsOption.IsChecked;
        RefreshLongSections();
        QueueProjectSave();
    }

    private void RefreshLongSections()
    {
        longSections = !pendingProjectPlan && project is { ShowLongSectionWarnings: true }
            ? projectParts.Where(part => part.Length > ForgeProject.SegmentLengthLimit)
                .Select(part => (part.Start, part.Length)).ToList() : [];
        nextLongSection = 0;
        LongSectionWarning.Visibility = longSections.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (longSections.Count == 0) return;
        LongSectionWarningCount.Text = longSections.Count.ToString();
        var message = L("LongSectionsNotice", longSections.Count, ForgeProject.SegmentLengthLimit);
        ToolTipService.SetToolTip(LongSectionWarning, message);
        AutomationProperties.SetName(LongSectionWarning, message);
    }

    private void SelectLongSection(object sender, RoutedEventArgs args)
    {
        if (pendingProjectPlan || longSections.Count == 0) return;
        var section = longSections[nextLongSection];
        nextLongSection = (nextLongSection + 1) % longSections.Count;
        SelectProjectText(section.Start, section.Length);
        SpeechText.Focus(FocusState.Programmatic);
    }

    private void ClearSelectedVoice(object sender, RoutedEventArgs args)
    {
        if (project is null || VoiceTarget is not { } target || !ProjectEditable) return;
        project.Assign(target.Start, target.Length, range => new(range.Start, range.Length));
        SyncVoiceSettings();
        InvalidateProjectPlan();
    }

    private void InvalidateProjectPlan()
    {
        pendingProjectPlan = true;
        LongSectionWarning.Visibility = Visibility.Collapsed;
        QueueBoundaryLayout();
        QueueProjectSave();
        UpdateActions();
    }

    private bool ProjectEditable => project is not null && activeJob is null && !confirmingProjectCancel && !choosingFile && setupJob is null && !editingVoice && !MicrophoneBusy;

    private void UpdateProjectActions()
    {
        if (RegenerateSegmentButton is null || MergeSegmentsButton is null || ProjectOptionsButton is null) return;
        var editable = ProjectEditable;
        NewProjectButton.IsEnabled = OpenProjectButton.IsEnabled = SaveProjectButton.IsEnabled = ProjectOptionsButton.IsEnabled = editable;
        ProjectTitle.IsReadOnly = SpeechText.IsReadOnly = !editable;
        var target = VoiceTarget;
        var canSetVoice = editable && target is not null;
        StudioVoicesList.IsEnabled = editable;
        StudioFavoriteVoices.IsEnabled = editable;
        var hasVoice = target is {} scope && project!.Voices.Any(range =>
            range.Voice is not null && range.Start < scope.Start + scope.Length && range.End > scope.Start);
        ClearVoiceButton.Visibility = hasVoice ? Visibility.Visible : Visibility.Collapsed;
        ClearVoiceButton.IsEnabled = canSetVoice;
        SelectUnassignedButton.IsEnabled = editable && !pendingProjectPlan;
        InsertStressMarkButton.IsEnabled = CanInsertStressMark;
        RecalculateSegmentsButton.IsEnabled = editable && !pendingProjectPlan && !confirmingSegmentRecalculation &&
            (projectParts.Count > 1 || project!.Cuts.Count > 0 || project.FixedSections.Count > 0);
        PlayProjectButton.IsEnabled = !pendingProjectPlan && CanPlayAtCursor;
        RegenerateSegmentButton.IsEnabled = SelectedPart is { } part && CanRegeneratePart(part);
        ChaptersButton.Visibility = project is { Chapters.Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        ChaptersButton.IsEnabled = !choosingFile && !pendingProjectPlan;
        var timelineStatus = selectedTimelineParts.Count > 1 ? L("TimelineSelectionCount", selectedTimelineParts.Count) : "";
        if (AutomationProperties.GetItemStatus(ProjectSeek) != timelineStatus)
            AutomationProperties.SetItemStatus(ProjectSeek, timelineStatus);
        UpdateEditorSegmentCommands(editable);
        UpdateTimelineNavigation();
        UpdateTextSearchActions();
    }

    private SavedVoice? FindProjectVoice(Guid? id) => projectVoices.FirstOrDefault(voice => voice.Id == id);
    private string ProjectVoiceName(Guid? id) => FindProjectVoice(id)?.Name ?? L(id is null ? "NoProjectVoice" : "MissingProjectVoice");

    private void SelectProjectText(int start, int length)
    {
        if (pendingProjectPlan || project is null) return;
        editorHasCaret = true;
        var selection = SpeechText.Document.Selection;
        if (selection.StartPosition != start || selection.EndPosition != start + length)
        {
            selection.SetRange(start, start + length);
            selection.ScrollIntoView(PointOptions.Start);
        }
        ReadProjectSelection();
    }

    private void PaintVoiceRanges()
    {
        if (project is null) return;
        var document = SpeechText.Document;
        var normal = document.GetDefaultCharacterFormat();
        var fontSize = (float)(SpeechText.FontSize * 0.75);
        var darkText = Color.FromArgb(255, 25, 30, 43);
        var wasReadOnly = SpeechText.IsReadOnly;
        paintingEditor = true;
        SpeechText.IsReadOnly = false;
        document.BatchDisplayUpdates();
        try
        {
            var cursor = 0;
            foreach (var range in project.Voices)
            {
                Paint(cursor, range.Start, normal.BackgroundColor, normal.ForegroundColor);
                var voice = range.Voice;
                Paint(range.Start, range.End, voice is null ? normal.BackgroundColor : VoiceColor(voice),
                    voice is null ? normal.ForegroundColor : darkText);
                cursor = range.End;
            }
            Paint(cursor, project.Text.Length + 1, normal.BackgroundColor, normal.ForegroundColor);
            paintedTimelineText = HasSeparateTimelineText();
            if (paintedTimelineText)
            {
                var highlight = Color.FromArgb(255, 167, 202, 249);
                foreach (var index in selectedTimelineParts)
                {
                    if (index == selectedPart || index < 0 || index >= projectParts.Count) continue;
                    var part = projectParts[index];
                    Paint(part.Start, part.Start + part.Length, highlight, darkText);
                }
            }
        }
        finally
        {
            document.ApplyDisplayUpdates();
            SpeechText.IsReadOnly = wasReadOnly;
            paintingEditor = false;
            QueueBoundaryLayout();
        }

        void Paint(int start, int end, Color background, Color foreground)
        {
            if (start >= end) return;
            var range = document.GetRange(start, end);
            var format = range.CharacterFormat;
            if (format.BackgroundColor == background && format.ForegroundColor == foreground && Math.Abs(format.Size - fontSize) < 0.01) return;
            format.BackgroundColor = background;
            format.ForegroundColor = foreground;
            format.Size = fontSize;
            range.CharacterFormat = format;
        }
    }

    private bool HasSeparateTimelineText() => timelineEditorSelection is { } selection
        && selectedPart >= 0 && selectedPart < projectParts.Count && selectedTimelineParts.Count > 1
        && selection.Length == projectParts[selectedPart].Length;

    private void UpdateTimelineTextPaint()
    {
        if (paintedTimelineText || HasSeparateTimelineText()) PaintVoiceRanges();
    }

    private void ReplanProject()
    {
        if (project is null) return;
        pendingProjectPlan = false;
        var previous = SelectedPart;
        var oldParts = projectParts;
        projectParts = project.Parts();
        selectedTimelineParts.Clear();
        timelineEditorSelection = null;
        selectedPart = previous is null ? -1 : projectParts.FindIndex(part => part.Start == previous.Start &&
            part.Length == previous.Length);
        if (!projectParts.Select(part => part.Key).SequenceEqual(oldParts.Select(part => part.Key)))
            ReleaseProjectMedia();
        PaintVoiceRanges();
        ReadProjectSelection();
        RefreshLongSections();
        RefreshProjectAudio();
    }
}
