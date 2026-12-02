using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using VirtualKey = Windows.System.VirtualKey;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

internal sealed class HistoryCard : IDisposable
{
    private readonly DispatcherQueue dispatcher;
    private readonly Action<string> showError;
    private readonly Button play;
    private readonly Button stop;
    private readonly TextBox caption;
    private readonly Func<HistoryCard, string, bool> rename;
    private readonly FontIcon playIcon = new() { Glyph = "\uE768", FontSize = 15 };
    private readonly Slider seek = new() { IsEnabled = false, StepFrequency = 0.1, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock position = new() { Text = "00:00 / –", VerticalAlignment = VerticalAlignment.Center };
    private MediaPlayer? player;
    private MediaSource? source;
    private bool updating;
    private bool opening;
    private bool disposed;
    private bool scrubbing;
    private int playbackRevision;
    private double volume = 1;

    public SpeechRecording Recording { get; private set; }
    public string Path { get; private set; }
    public Border View { get; }
    public Border HistoryHost { get; }
    public Grid HistoryRow { get; }
    public CheckBox HistorySelection { get; }
    public Button Save { get; }
    public Button Remove { get; }
    public double Volume
    {
        set
        {
            volume = value;
            if (player is not null) player.Volume = value;
        }
    }

    public HistoryCard(SpeechRecording recording, string path, DispatcherQueue dispatcher, Action<string> showError,
        Func<HistoryCard, string, bool> rename, ResourceDictionary styles)
    {
        Recording = recording;
        Path = path;
        this.dispatcher = dispatcher;
        this.showError = showError;
        this.rename = rename;

        var actionStyle = (Style)styles["RecordingActionStyle"];
        play = ActionButton("HistoryPlay", "PlayRecording", playIcon, actionStyle);
        stop = ActionButton("HistoryStop", "StopRecording", new FontIcon { Glyph = "\uE71A", FontSize = 15 }, actionStyle);
        stop.IsEnabled = false;
        Save = ActionButton("HistorySave", "SaveAudio", new FontIcon { Glyph = "\uE74E", FontSize = 15 }, actionStyle);
        Remove = ActionButton("HistoryDelete", "DeleteRecording", new FontIcon { Glyph = "\uE74D", FontSize = 15 }, actionStyle);

        caption = new TextBox { Text = recording.Title, Style = (Style)styles["RecordingTitleStyle"], MaxLength = SpeechHistory.MaxNameLength };
        AutomationProperties.SetName(caption, L("RecordingTitle"));
        AutomationProperties.SetAutomationId(caption, "RecordingTitleInput");
        ToolTipService.SetToolTip(caption, L("RecordingTitleHint"));
        caption.KeyDown += (_, args) =>
        {
            if (args.Key == VirtualKey.Enter)
                CommitTitle(restoreOnFailure: false);
            else if (args.Key == VirtualKey.Escape)
                caption.Text = Recording.Title;
            else
                return;
            args.Handled = true;
        };
        caption.LostFocus += (_, _) => CommitTitle(restoreOnFailure: true);
        var metadataStyle = (Style)styles["RecordingMetadataStyle"];
        var metadata = new TextBlock { Text = $"{recording.Created:g}  ·  {recording.Format.ToUpperInvariant()}  ·  "
            + L("Elapsed", MainWindow.ClockTime(recording.GenerationTime)), TextTrimming = TextTrimming.CharacterEllipsis, Style = metadataStyle };
        position.Style = metadataStyle;
        var identity = new Grid { ColumnSpacing = 11 };
        identity.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        identity.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        identity.Children.Add(new Border
        {
            Width = 39, Height = 39, Style = (Style)styles["RecordingTileStyle"],
            Child = new FontIcon { Glyph = "\uE8D6", FontSize = 17, Style = (Style)styles["RecordingTileIconStyle"] }
        });
        var description = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        description.Children.Add(caption);
        description.Children.Add(metadata);
        Grid.SetColumn(description, 1);
        identity.Children.Add(description);

        var transport = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        transport.Children.Add(play);
        transport.Children.Add(stop);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        actions.Children.Add(Save);
        actions.Children.Add(Remove);
        AutomationProperties.SetName(seek, L("SeekRecording"));
        AutomationProperties.SetAutomationId(seek, "HistorySeek");
        AutomationProperties.SetAutomationId(position, "HistoryPosition");

        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(seek, 1);
        Grid.SetColumn(position, 2);
        Grid.SetColumn(actions, 3);
        row.Children.Add(transport);
        row.Children.Add(seek);
        row.Children.Add(position);
        row.Children.Add(actions);
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(identity);
        content.Children.Add(row);
        View = new Border { Style = (Style)styles["HistoryCardStyle"], Child = content };
        AutomationProperties.SetName(View, recording.Title);
        HistoryHost = new Border { Child = View };
        HistorySelection = new CheckBox { VerticalAlignment = VerticalAlignment.Center, MinWidth = 0 };
        AutomationProperties.SetAutomationId(HistorySelection, "HistorySelectRecording");
        AutomationProperties.SetName(HistorySelection, L("SelectRecording", recording.Title));
        HistoryRow = new Grid { ColumnSpacing = 6 };
        HistoryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        HistoryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(HistoryHost, 1);
        HistoryRow.Children.Add(HistorySelection);
        HistoryRow.Children.Add(HistoryHost);
        AutomationProperties.SetAutomationId(HistoryRow, $"Recording-{recording.Id:N}");

        play.Click += async (_, _) =>
        {
            if (player?.PlaybackSession.PlaybackState is MediaPlaybackState.Playing or MediaPlaybackState.Buffering)
                player.Pause();
            else
                await PlayAsync();
            UpdatePlayback();
        };
        stop.Click += (_, _) =>
        {
            if (player is null) return;
            player.Pause();
            if (player.PlaybackSession.CanSeek)
                player.PlaybackSession.Position = TimeSpan.Zero;
            UpdatePlayback();
        };
        seek.ValueChanged += (_, args) =>
        {
            if (!updating && player is not null && player.PlaybackSession.CanSeek)
                player.PlaybackSession.Position = TimeSpan.FromSeconds(args.NewValue);
        };
        seek.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => scrubbing = true), true);
        seek.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => scrubbing = false), true);
        seek.PointerCaptureLost += (_, _) => scrubbing = false;
    }

    private static Button ActionButton(string id, string label, FontIcon icon, Style style)
    {
        var button = new Button { Style = style, Content = icon };
        AutomationProperties.SetAutomationId(button, id);
        SetActionLabel(button, label);
        return button;
    }

    public void UpdateRecording(SpeechRecording recording, string path)
    {
        Recording = recording;
        Path = path;
        caption.Text = recording.Title;
        AutomationProperties.SetName(View, recording.Title);
        AutomationProperties.SetName(HistorySelection, L("SelectRecording", recording.Title));
    }

    private void CommitTitle(bool restoreOnFailure)
    {
        if (disposed || caption.Text == Recording.Title) return;
        var proposed = caption.Text.Trim();
        if (proposed == Recording.Title || (!rename(this, proposed) && restoreOnFailure))
            caption.Text = Recording.Title;
    }

    private static void SetActionLabel(Button button, string label)
    {
        ToolTipService.SetToolTip(button, L(label));
        AutomationProperties.SetName(button, L(label));
    }

    private void UpdatePlayIcon(bool playing)
    {
        var glyph = playing ? "\uE769" : "\uE768";
        if (playIcon.Glyph == glyph) return;
        playIcon.Glyph = glyph;
        SetActionLabel(play, playing ? "PauseRecording" : "PlayRecording");
    }

    public async Task PlayAsync()
    {
        if (opening || disposed)
            return;
        opening = true;
        var revision = playbackRevision;
        try
        {
            if (player is null)
            {
                var file = await StorageFile.GetFileFromPathAsync(Path);
                if (disposed || revision != playbackRevision) return;
                player = new MediaPlayer { AutoPlay = false, Volume = volume };
                player.CommandManager.IsEnabled = false;
                player.MediaFailed += (_, _) => dispatcher.TryEnqueue(() =>
                {
                    if (disposed || revision != playbackRevision) return;
                    ReleasePlayback();
                    showError(L("HistoryPlaybackFailed"));
                });
                source = MediaSource.CreateFromStorageFile(file);
                player.Source = source;
            }
            player.Play();
        }
        catch (Exception error)
        {
            if (!disposed && revision == playbackRevision)
            {
                ReleasePlayback();
                showError(error.Message);
            }
        }
        finally { opening = false; }
    }

    public void UpdatePlayback()
    {
        if (player is null)
            return;
        var session = player.PlaybackSession;
        var playing = session.PlaybackState is MediaPlaybackState.Playing or MediaPlaybackState.Buffering;
        UpdatePlayIcon(playing);
        stop.IsEnabled = playing || session.Position > TimeSpan.Zero;
        updating = true;
        seek.IsEnabled = session.CanSeek && session.NaturalDuration > TimeSpan.Zero;
        seek.Maximum = Math.Max(0.1, session.NaturalDuration.TotalSeconds);
        if (!scrubbing)
            seek.Value = Math.Clamp(session.Position.TotalSeconds, 0, seek.Maximum);
        updating = false;
        position.Text = $"{MainWindow.ClockTime(session.Position)} / {MainWindow.ClockTime(session.NaturalDuration)}";
    }

    public void ReleasePlayback()
    {
        playbackRevision++;
        if (player is not null)
        {
            player.Source = null;
            player.Dispose();
            player = null;
        }
        source?.Dispose();
        source = null;
        scrubbing = false;
        UpdatePlayIcon(false);
        stop.IsEnabled = seek.IsEnabled = false;
        seek.Value = 0;
        position.Text = "00:00 / –";
    }

    public void Dispose()
    {
        disposed = true;
        ReleasePlayback();
    }
}
