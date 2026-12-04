using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Storage;
using VirtualKey = Windows.System.VirtualKey;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

public sealed partial class MainWindow
{
    private ForgeProject? project;
    private string? projectPath;
    private string? projectFolder;
    private bool applyingProject;
    private bool projectDirty;
    private bool pendingProjectPlan;
    private DispatcherQueueTimer? projectSaveTimer;
    private Mutex? projectLock;
    private IReadOnlyList<SavedVoice> projectVoices = [];
    private IReadOnlyList<SavedVoice> localProjectVoices = [];
    private List<SavedVoice> embeddedProjectVoices = [];
    private ProjectFiles? projectDatabase;
    private List<SpeechPart> projectParts = [];
    private int selectedPart = -1;
    private string ProjectPointer => Path.Combine(projectFolder!, "current.txt");

    private async Task InitializeProjects(string? activationPath)
    {
        projectFolder = Path.Combine(appRoot ?? Provisioner.FindRoot(), "studio-data", "projects");
        Directory.CreateDirectory(projectFolder);
        projectSaveTimer = DispatcherQueue.CreateTimer();
        projectSaveTimer.Interval = TimeSpan.FromMilliseconds(300);
        projectSaveTimer.IsRepeating = false;
        projectSaveTimer.Tick += (_, _) =>
        {
            SaveProjectChanges();
            if (pendingProjectPlan) ReplanProject();
        };
        var extension = Path.GetExtension(activationPath);
        Exception? loadError = null;
        var activationCanceled = false;
        if (string.Equals(extension, ".q3fp", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (await LoadProject(activationPath!)) Navigation.SelectedItem = StudioTab;
                else activationCanceled = true;
            }
            catch (Exception error) { loadError = error; }
        }
        if (!closed && !activationCanceled && project is null && File.Exists(ProjectPointer))
        {
            try
            {
                var previous = File.ReadAllText(ProjectPointer);
                if (Path.IsPathFullyQualified(previous) && File.Exists(previous)) await LoadProject(previous);
            }
            catch (Exception error) { loadError ??= error; }
        }
        if (closed) return;
        if (project is null) CreateUntitledProject();
        if (loadError is not null) ShowError(loadError.Message);
        if (string.Equals(extension, ".q3fv", StringComparison.OrdinalIgnoreCase))
            await ImportVoiceArchiveFile(activationPath!);
    }

    private static Mutex LockProject(string path)
    {
        var mutex = new Mutex(false, @"Local\Qwen3TtsForge-" + ForgeProject.Hash(path.ToUpperInvariant()));
        try
        {
            if (mutex.WaitOne(0)) return mutex;
        }
        catch (AbandonedMutexException) { return mutex; }
        mutex.Dispose();
        throw new IOException(L("ProjectInUse"));
    }

    private void ReleaseProjectLock()
    {
        if (projectLock is null) return;
        projectLock.ReleaseMutex();
        projectLock.Dispose();
        projectLock = null;
    }

    private void RememberProject()
    {
        var stage = ProjectPointer + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(stage, projectPath!);
            File.Move(stage, ProjectPointer, overwrite: true);
        }
        finally { File.Delete(stage); }
    }

    private async Task<bool> LoadProject(string path)
    {
        path = Path.GetFullPath(path);
        if (string.Equals(path, projectPath, StringComparison.OrdinalIgnoreCase)) return true;
        var nextLock = LockProject(path);
        var adopted = false;
        string? legacyStage = null;
        try
        {
            var loaded = await Task.Run(() =>
            {
                if (ProjectFiles.IsLegacy(path))
                {
                    legacyStage = path + $".{Guid.NewGuid():N}.tmp";
                    ProjectFiles.Upgrade(path, legacyStage);
                }
                var database = new ProjectFiles(legacyStage ?? path);
                var next = database.Read(out var migrated);
                return (Database: database, Project: next, Migrated: migrated, Embedded: database.Voices(), Segments: database.Segments());
            });
            if (closed) return false;
            var resolution = await ResolveMissingProjectVoices(loaded.Project, loaded.Embedded, loaded.Segments);
            if (closed || resolution is not { } choices) return false;
            var (embedded, segments) = await Task.Run(() =>
            {
                if (choices.Replacements.Count > 0)
                {
                    var oldParts = loaded.Project.Parts();
                    loaded.Project.Voices = loaded.Project.Voices.Select(range =>
                        range.Voice is { } id && choices.Replacements.TryGetValue(id, out var replacement)
                            ? range with { Voice = replacement } : range).ToList();
                    var keyChanges = oldParts.Zip(loaded.Project.Parts())
                        .Where(pair => pair.First.Key != pair.Second.Key)
                        .Select(pair => (pair.Second.Key,
                            pair.First.Settings == pair.Second.Settings && loaded.Segments.ContainsKey(pair.First.Key)
                                ? pair.First.Key : null))
                        .ToArray();
                    loaded.Database.Save(loaded.Project, library, localProjectVoices, segmentKeyChanges: keyChanges);
                    return (loaded.Database.Voices(), loaded.Database.Segments());
                }
                if (choices.Imported && loaded.Project.IncludeVoices)
                {
                    loaded.Database.Save(loaded.Project, library, localProjectVoices);
                    return (loaded.Database.Voices(), loaded.Segments);
                }
                if (loaded.Migrated) loaded.Database.SaveMigratedManifest(loaded.Project);
                return (loaded.Embedded, loaded.Segments);
            });
            if (closed) return false;
            if (legacyStage is not null) File.Move(legacyStage, path, overwrite: true);
            adopted = true;
            ApplyProject(loaded.Project, path, nextLock, new ProjectFiles(path), embedded, segments);
            if (choices.Imported) RefreshVoices(SelectedVoice?.Id);
            return true;
        }
        finally
        {
            if (!adopted) { nextLock.ReleaseMutex(); nextLock.Dispose(); }
            if (legacyStage is not null) File.Delete(legacyStage);
        }
    }

    private void CreateUntitledProject()
    {
        var next = new ForgeProject { Title = L("UntitledProject"), Compact = preferences.CompactModel };
        var path = Path.Combine(projectFolder!, next.Id.ToString("N") + ".q3fp");
        var database = new ProjectFiles(path);
        database.Save(next, library, localProjectVoices);
        ApplyProject(next, path, LockProject(path), database, [], []);
    }

    private void ApplyProject(ForgeProject next, string path, Mutex nextLock, ProjectFiles database,
        List<SavedVoice> embedded, Dictionary<string, double> segments)
    {
        if (projectLock != nextLock)
        {
            ReleaseProjectLock();
            projectLock = nextLock;
        }
        ReleaseProjectMedia();
        project = next;
        projectPath = path;
        projectDatabase = database;
        ResetTimelineWaveforms();
        embeddedProjectVoices = embedded;
        recordedSegments = segments;
        projectDirty = false;
        selectionStart = selectionLength = 0;
        ChapterNavigation.IsPaneOpen = false;
        editorHasCaret = false;
        selectedPart = -1;
        selectedTimelineParts.Clear();
        timelineCursor = 0;
        SetTimelineZoom(1);
        applyingProject = true;
        try
        {
            ProjectTitle.Text = next.Title;
            SetEditorText(next.Text);
            SpeechText.Document.Selection.SetRange(0, 0);
            TextCount.Text = L("Characters", next.Text.Length);
            IncludeProjectVoices.IsChecked = next.IncludeVoices;
            LongSectionWarningsOption.IsChecked = next.ShowLongSectionWarnings;
            RefreshProjectVoiceChoices();
        }
        finally { applyingProject = false; }
        ReplanProject();
        RememberProject();
        JobStatus.Text = "";
        ProjectRecordingPanel.Visibility = (Navigation.SelectedItem as PivotItem) == StudioTab ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateProjectVoiceChoices(IReadOnlyList<SavedVoice> voices)
    {
        localProjectVoices = voices;
        RefreshProjectVoiceChoices();
        if (project is not null) ReplanProject();
    }

    private void RefreshProjectVoiceChoices()
    {
        projectVoices = localProjectVoices.Concat(embeddedProjectVoices).DistinctBy(voice => voice.Id).ToArray();
        RefreshStudioVoiceList();
        SyncVoiceSettings();
    }

    private void NewProject(object sender, RoutedEventArgs args)
    {
        CommitProjectTitle();
        if (projectFolder is null || !SaveProjectChanges()) return;
        try { CreateUntitledProject(); }
        catch (Exception error) { ShowError(error.Message); }
    }

    private async void OpenProject(object sender, RoutedEventArgs args)
    {
        CommitProjectTitle();
        if (choosingFile || !SaveProjectChanges()) return;
        choosingFile = true;
        UpdateActions();
        try
        {
            var file = await OpenFile(".q3fp");
            if (file is not null && !closed) await LoadProject(file.Path);
        }
        catch (Exception error) { if (!closed) ShowError(error.Message); }
        finally { choosingFile = false; if (!closed) UpdateActions(); }
    }

    private async void SaveProject(object sender, RoutedEventArgs args) => await SaveProjectFile(saveAs: false);

    private async void SaveProjectAs(object sender, RoutedEventArgs args) => await SaveProjectFile(saveAs: true);

    private async void OpenProjectFolder(object sender, RoutedEventArgs args)
    {
        if (projectPath is null || Path.GetDirectoryName(projectPath) is not { } directory) return;
        try
        {
            var folder = await StorageFolder.GetFolderFromPathAsync(directory);
            if (!closed && !await Windows.System.Launcher.LaunchFolderAsync(folder))
                ShowError(L("OpenProjectFolderFailed"));
        }
        catch (Exception error) { if (!closed) ShowError(error.Message); }
    }

    private async Task SaveProjectFile(bool saveAs)
    {
        CommitProjectTitle();
        if (choosingFile || project is null || projectPath is null || !SaveProjectChanges()) return;
        if (!saveAs && !string.Equals(Path.GetDirectoryName(projectPath), projectFolder, StringComparison.OrdinalIgnoreCase))
        {
            JobStatus.Text = L("SavedAs", Path.GetFileName(projectPath));
            return;
        }
        choosingFile = true;
        UpdateActions();
        Mutex? destinationLock = null;
        try
        {
            var file = await ChooseOutput(project.Title, ".q3fp", L("ProjectType"));
            if (file is null || closed) return;
            var destination = file.Path;
            var source = projectPath;
            if (!string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
            {
                destinationLock = LockProject(destination);
                await Task.Run(() => ProjectFiles.Copy(source, destination));
                if (closed) return;
                ReleaseProjectMedia();
                ReleaseProjectLock();
                projectLock = destinationLock;
                destinationLock = null;
                projectPath = destination;
                projectDatabase = new ProjectFiles(destination);
                RememberProject();
                RefreshProjectAudio();
            }
            JobStatus.Text = L("SavedAs", file.Name);
        }
        catch (Exception error) { if (!closed) ShowError(error.Message); }
        finally
        {
            if (destinationLock is not null)
            {
                destinationLock.ReleaseMutex();
                destinationLock.Dispose();
            }
            choosingFile = false;
            if (!closed) UpdateActions();
        }
    }

    private void ProjectTitleKey(object sender, KeyRoutedEventArgs args)
    {
        if (project is null || args.Key is not (VirtualKey.Enter or VirtualKey.Escape)) return;
        if (args.Key == VirtualKey.Escape) ProjectTitle.Text = project.Title;
        else CommitProjectTitle();
        SpeechText.Focus(FocusState.Programmatic);
        args.Handled = true;
    }

    private void ProjectTitleLostFocus(object sender, RoutedEventArgs args) => CommitProjectTitle();

    private void CommitProjectTitle()
    {
        if (project is null || applyingProject) return;
        var title = ProjectTitle.Text.Trim();
        ProjectTitle.Text = title.Length == 0 ? L("UntitledProject") : title;
        if (project.Title == ProjectTitle.Text) return;
        project.Title = ProjectTitle.Text;
        QueueProjectSave();
    }

    private void QueueProjectSave()
    {
        projectDirty = true;
        projectSaveTimer?.Stop();
        projectSaveTimer?.Start();
    }

    private bool SaveProjectChanges()
    {
        if (!projectDirty || project is null || projectDatabase is null) return true;
        try
        {
            if (projectDatabase.Save(project, library, localProjectVoices))
            {
                embeddedProjectVoices = projectDatabase.Voices();
                RefreshProjectVoiceChoices();
            }
            projectDirty = false;
            return true;
        }
        catch (Exception error) { if (!closed) ShowError(error.Message); return false; }
    }

}
