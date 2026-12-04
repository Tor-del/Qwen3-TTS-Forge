using System.IO.Compression;
using System.Text.Json;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

internal static class VoiceArchive
{
    private sealed record Manifest(int Version, string Name, string Extension, string? Transcript,
        string? Description, bool ApiAvailable, Guid SourceId, VoiceSynthesis? Synthesis = null);

    public static async Task Export(string destination, SavedVoice voice, string sample, CancellationToken token)
    {
        var stage = destination + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = File.Create(stage))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                await using (var metadata = zip.CreateEntry("voice.json").Open())
                    await JsonSerializer.SerializeAsync(metadata,
                        new Manifest(2, voice.Name, voice.Extension, voice.Transcript, voice.Description, voice.ApiAvailable, voice.Id, voice.Synthesis), cancellationToken: token);
                await using var audio = File.OpenRead(sample);
                if (audio.Length is 0 or > VoiceLibrary.MaxSampleBytes) throw new InvalidDataException(L("InvalidVoiceArchive"));
                await using var entry = zip.CreateEntry("audio", CompressionLevel.Fastest).Open();
                await audio.CopyToAsync(entry, token);
            }
            File.Move(stage, destination, overwrite: true);
        }
        finally { File.Delete(stage); }
    }

    public static async Task<SavedVoice?> Import(string path, VoiceLibrary library, Func<string, Task<bool>> confirm,
        CancellationToken token, Guid? expectedSourceId = null)
    {
        using var source = File.OpenRead(path);
        if (source.Length > VoiceLibrary.MaxSampleBytes + 131072) throw new InvalidDataException(L("InvalidVoiceArchive"));
        using var zip = new ZipArchive(source);
        var json = zip.GetEntry("voice.json");
        var audio = zip.GetEntry("audio");
        if (zip.Entries.Count != 2 || json is null || json.Length is 0 or > 65536 || audio is null
            || audio.Length is 0 or > VoiceLibrary.MaxSampleBytes)
            throw new InvalidDataException(L("InvalidVoiceArchive"));
        Manifest? manifest;
        await using (var entry = json.Open())
            manifest = await JsonSerializer.DeserializeAsync<Manifest>(entry, cancellationToken: token);
        if (manifest is not { Version: 1 or 2, Name.Length: > 0 and <= 80 } || string.IsNullOrWhiteSpace(manifest.Name)
            || !VoiceLibrary.AudioExtensions.Contains(manifest.Extension, StringComparer.OrdinalIgnoreCase)
            || manifest.Transcript?.Length > 12000 || manifest.Description?.Length > 4000 || manifest.Synthesis is { IsValid: false })
            throw new InvalidDataException(L("InvalidVoiceArchive"));
        if (expectedSourceId is { } id && manifest.SourceId != id)
            throw new InvalidDataException(L("MissingVoiceWrongArchive"));
        if (!await confirm(manifest.Name)) return null;
        await using var recording = audio.Open();
        return await library.CreateAsync(manifest.Name.Trim(), manifest.Transcript ?? "", manifest.Extension,
            manifest.Description, recording, token, manifest.ApiAvailable, manifest.SourceId, manifest.Synthesis);
    }
}
