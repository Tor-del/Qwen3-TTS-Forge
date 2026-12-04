using System.Text.Json;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

internal sealed record VoiceSynthesis(string Language = "Auto", bool Compact = false, double Speed = 1)
{
    internal static readonly VoiceSynthesis Default = new();
    internal bool IsValid => ForgeProject.Languages.Contains(Language) && double.IsFinite(Speed) && Speed is >= 0.5 and <= 2;
}

internal sealed record SavedVoice(Guid Id, string Name, string Transcript, string Extension, string? Description,
    bool ApiAvailable = true, VoiceSynthesis? Synthesis = null)
{
    internal string ApiId => $"studio-{Id:N}";
    internal VoiceSynthesis SynthesisSettings => Synthesis ?? VoiceSynthesis.Default;
}

internal sealed class VoiceLibrary(string root)
{
    public static readonly string[] AudioExtensions =
        [".wav", ".mp3", ".flac", ".m4a", ".ogg", ".opus", ".aac", ".webm", ".aiff"];
    public const long MaxSampleBytes = 20 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly HashSet<Guid> StarterNarratorIds =
    [
        new("f8593140-744e-5fda-b0e5-179ff2a521e7"), // Mikhail
        new("c39b6d5d-885c-5b01-82e0-3799ca433308")  // Irina
    ];
    private static readonly HashSet<Guid> OriginalStarterIds =
    [
        new("38b518da-9072-5c76-be6e-e396638aa2b0"),
        new("97ee07ab-0082-57c9-a043-9caacdbf0372"),
        new("98ddb32f-b114-50ca-8ae2-b0c10bbbd41e"),
        new("b67b8691-4f2a-5b7a-9200-46c4ae2be4ea"),
        new("f8593140-744e-5fda-b0e5-179ff2a521e7")
    ];

    public string SamplePath(SavedVoice voice) => Path.Combine(VoiceFolder(voice.Id), "sample" + voice.Extension);

    public IReadOnlyList<SavedVoice> Load()
    {
        if (!Directory.Exists(root))
            return [];
        var result = new List<SavedVoice>();
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out var id)
                || File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                continue;
            var metadata = Path.Combine(directory, "voice.json");
            if (!File.Exists(metadata))
                continue;
            try
            {
                var voice = JsonSerializer.Deserialize<SavedVoice>(File.ReadAllText(metadata));
                if (voice is not null && voice.Id == id && !string.IsNullOrWhiteSpace(voice.Name)
                    && AudioExtensions.Contains(voice.Extension, StringComparer.OrdinalIgnoreCase)
                    && voice.SynthesisSettings.IsValid
                    && File.Exists(SamplePath(voice)))
                    result.Add(voice);
            }
            catch (JsonException) { }
            catch (IOException) { }
        }
        return result.OrderBy(voice => voice.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public async Task<SavedVoice> CreateAsync(string name, string transcript, string extension, string? description,
        Stream audio, CancellationToken cancellation, bool apiAvailable = true, Guid sourceId = default, VoiceSynthesis? synthesis = null)
    {
        var id = sourceId == Guid.Empty || Directory.Exists(VoiceFolder(sourceId)) ? Guid.NewGuid() : sourceId;
        var voice = new SavedVoice(id, name, transcript, extension.ToLowerInvariant(), description, apiAvailable, synthesis);
        await SaveNewVoiceAsync(voice, audio, cancellation).ConfigureAwait(false);
        return voice;
    }

    public async Task RestoreAsync(SavedVoice voice, Stream audio, CancellationToken cancellation)
    {
        try { await SaveNewVoiceAsync(voice, audio, cancellation).ConfigureAwait(false); }
        catch (IOException) when (Load().Any(existing => existing.Id == voice.Id)) { }
    }

    public async Task<bool> SeedStarterVoicesAsync(string assets, CancellationToken cancellation)
    {
        if (!Directory.Exists(assets)) return false;
        Directory.CreateDirectory(root);
        await using var marker = await OpenStarterMarker(cancellation).ConfigureAwait(false);
        var version = marker.ReadByte();
        if (version >= 2) return false;
        var installed = version == 1 ? Load().ToDictionary(voice => voice.Id) : null;
        var source = new VoiceLibrary(assets);
        foreach (var voice in source.Load())
        {
            cancellation.ThrowIfCancellationRequested();
            if (installed is not null && OriginalStarterIds.Contains(voice.Id))
            {
                var previousDefault = voice.SynthesisSettings with { Compact = true };
                if (installed.TryGetValue(voice.Id, out var existing) && existing.SynthesisSettings == previousDefault)
                    await UpdateAsync(existing with { Synthesis = voice.SynthesisSettings }, cancellation).ConfigureAwait(false);
                continue;
            }
            if (!StarterNarratorIds.Contains(voice.Id) || Directory.Exists(VoiceFolder(voice.Id))) continue;
            using var audio = File.OpenRead(source.SamplePath(voice));
            try { await SaveNewVoiceAsync(voice, audio, cancellation).ConfigureAwait(false); }
            catch (IOException) when (Directory.Exists(VoiceFolder(voice.Id))) { }
        }
        marker.Position = 0;
        await marker.WriteAsync(new byte[] { 2 }, cancellation).ConfigureAwait(false);
        await marker.FlushAsync(cancellation).ConfigureAwait(false);
        return true;
    }

    private async Task<FileStream> OpenStarterMarker(CancellationToken cancellation)
    {
        var path = Path.Combine(root, ".starter-voices-v1");
        for (var attempt = 0; ; attempt++)
        {
            cancellation.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException error) when ((error.HResult & 0xFFFF) is 32 or 33 && attempt < 30)
            {
                await Task.Delay(100, cancellation).ConfigureAwait(false);
            }
        }
    }

    private async Task SaveNewVoiceAsync(SavedVoice voice, Stream audio, CancellationToken cancellation)
    {
        var draft = Path.Combine(root, $".saving-{voice.Id:N}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(draft);
        try
        {
            await using (var file = File.Create(Path.Combine(draft, "sample" + voice.Extension)))
            {
                var buffer = new byte[81920];
                int count;
                while ((count = await audio.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
                {
                    if (file.Position + count > MaxSampleBytes)
                        throw new InvalidOperationException(L("ReferenceTooBig"));
                    await file.WriteAsync(buffer.AsMemory(0, count), cancellation).ConfigureAwait(false);
                }
                if (file.Position == 0)
                    throw new InvalidOperationException(L("VoicePlaybackFailed"));
            }
            await WriteMetadataAsync(draft, voice, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            Directory.Move(draft, VoiceFolder(voice.Id));
        }
        finally
        {
            if (Directory.Exists(draft))
                Directory.Delete(draft, recursive: true);
        }
    }

    public Task UpdateAsync(SavedVoice voice, CancellationToken cancellation) =>
        WriteMetadataAsync(VoiceFolder(voice.Id), voice, cancellation);

    public void Delete(SavedVoice voice)
    {
        var folder = VoiceFolder(voice.Id);
        if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException(L("VoiceCreateFailed"));
        var deleted = Path.Combine(root, ".deleted-" + Guid.NewGuid().ToString("N"));
        Directory.Move(folder, deleted);
        Directory.Delete(deleted, recursive: true);
    }

    private string VoiceFolder(Guid id) => Path.Combine(root, id.ToString("N"));

    private static async Task WriteMetadataAsync(string folder, SavedVoice voice, CancellationToken cancellation)
    {
        var staged = Path.Combine(folder, ".voice-" + Guid.NewGuid().ToString("N"));
        try
        {
            await File.WriteAllTextAsync(staged, JsonSerializer.Serialize(voice, JsonOptions), cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            File.Move(staged, Path.Combine(folder, "voice.json"), overwrite: true);
        }
        finally
        {
            File.Delete(staged);
        }
    }
}
