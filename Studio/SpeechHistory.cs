using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace QwenTtsStudio;

internal sealed record SpeechRecording(Guid Id, string Caption, string Format, DateTimeOffset Created, TimeSpan GenerationTime,
    string? Name = null)
{
    internal string Title => Name ?? SpeechHistory.PreviewTitle(Caption);
}

internal sealed class SpeechHistory(string root)
{
    private static readonly string[] Formats = ["wav", "mp3", "flac"];
    public const int MaxNameLength = 96;

    public string AudioPath(SpeechRecording recording) => Path.Combine(Folder(recording.Id), (recording.Name ?? "speech") + "." + recording.Format);

    public static string PreviewTitle(string text)
    {
        const int limit = 48;
        var preview = new List<Rune>(limit + 1);
        foreach (var rune in text.EnumerateRunes())
        {
            var space = Rune.IsWhiteSpace(rune);
            if (space && (preview.Count == 0 || preview[^1].Value == ' '))
                continue;
            preview.Add(space ? new Rune(' ') : rune);
            if (preview.Count > limit)
                break;
        }
        var length = preview.Count;
        var truncated = length > limit;
        if (truncated)
        {
            var boundary = preview.FindLastIndex(limit - 1, rune => rune.Value == ' ');
            length = boundary >= limit / 2 ? boundary : limit - 1;
        }
        return string.Concat(preview.Take(length).Select(rune => rune.ToString())).TrimEnd() + (truncated ? "…" : "");
    }

    public static bool ValidName(string name)
    {
        if (name.Length is 0 or > MaxNameLength || name.EndsWith('.') || name.EndsWith(' ')
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return false;
        var firstPart = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return firstPart is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$")
            && !(firstPart.Length == 4 && (firstPart.StartsWith("COM", StringComparison.Ordinal)
                || firstPart.StartsWith("LPT", StringComparison.Ordinal)) && "123456789¹²³".Contains(firstPart[3]));
    }

    public IReadOnlyList<SpeechRecording> Load()
    {
        if (!Directory.Exists(root))
            return [];
        var result = new List<SpeechRecording>();
        foreach (var entry in Directory.EnumerateDirectories(root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(entry), "N", out var id)
                || File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint))
                continue;
            try
            {
                var recording = JsonSerializer.Deserialize<SpeechRecording>(File.ReadAllText(Path.Combine(entry, "recording.json")));
                if (recording is null || recording.Id != id || !Formats.Contains(recording.Format)
                    || string.IsNullOrWhiteSpace(recording.Caption) || (recording.Name is not null && !ValidName(recording.Name)))
                    continue;
                if (RegularFile(AudioPath(recording)))
                {
                    result.Add(recording);
                    continue;
                }
                // A rename interrupted between moving the audio and committing its metadata can still be recovered.
                var candidates = Directory.EnumerateFiles(entry, "*." + recording.Format)
                    .Where(RegularFile).Select(Path.GetFileNameWithoutExtension).OfType<string>().Where(ValidName).Take(2).ToArray();
                if (candidates.Length == 1)
                    result.Add(recording with { Name = candidates[0] });
            }
            catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { }
        }
        return result.OrderByDescending(recording => recording.Created).ToArray();
    }

    public async Task<SpeechRecording> AddAsync(Guid id, string input, string format, Stream audio, Stopwatch clock, CancellationToken token)
    {
        if (!Formats.Contains(format))
            throw new ArgumentOutOfRangeException(nameof(format));
        var draft = Path.Combine(root, ".writing-" + id.ToString("N"));
        Directory.CreateDirectory(draft);
        try
        {
            await using (var file = File.Create(Path.Combine(draft, "speech." + format)))
            {
                await audio.CopyToAsync(file, token).ConfigureAwait(false);
                if (file.Position == 0)
                    throw new IOException(Localization.L("EmptySpeechFile"));
            }
            var caption = PreviewTitle(input);
            var recording = new SpeechRecording(id, caption, format, DateTimeOffset.Now, clock.Elapsed);
            await File.WriteAllTextAsync(Path.Combine(draft, "recording.json"), JsonSerializer.Serialize(recording), token)
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Directory.Move(draft, Folder(id));
            return recording;
        }
        finally
        {
            if (Directory.Exists(draft))
                Directory.Delete(draft, recursive: true);
        }
    }

    public void Delete(SpeechRecording recording)
    {
        var source = Folder(recording.Id);
        if (File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException(Localization.L("HistoryDeleteFailed"));
        Directory.Delete(source, recursive: true);
    }

    public SpeechRecording Rename(SpeechRecording recording, string name)
    {
        if (!ValidName(name))
            throw new ArgumentException(Localization.L("InvalidRecordingName"), nameof(name));
        var folder = Folder(recording.Id);
        var original = AudioPath(recording);
        if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint) || !RegularFile(original))
            throw new IOException(Localization.L("RenameRecordingFailed"));
        var updated = recording with { Name = name };
        var target = AudioPath(updated);
        var metadata = Path.Combine(folder, "recording.json");
        var pending = Path.Combine(folder, $".rename-{Guid.NewGuid():N}.json");
        var moved = false;
        try
        {
            File.WriteAllText(pending, JsonSerializer.Serialize(updated));
            if (!string.Equals(original, target, StringComparison.Ordinal))
            {
                MoveAudio(original, target);
                moved = true;
            }
            File.Move(pending, metadata, overwrite: true);
            return updated;
        }
        catch
        {
            if (moved)
            {
                try { MoveAudio(target, original); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
        finally
        {
            if (File.Exists(pending)) File.Delete(pending);
        }
    }

    private static void MoveAudio(string source, string destination) =>
        File.Move(source, destination, overwrite: string.Equals(source, destination, StringComparison.OrdinalIgnoreCase));

    private static bool RegularFile(string path) => File.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    private string Folder(Guid id) => Path.Combine(root, id.ToString("N"));
}
