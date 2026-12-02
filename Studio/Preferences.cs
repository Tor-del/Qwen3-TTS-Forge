using System.Text.Json;

namespace QwenTtsStudio;

internal sealed record Preferences(string? Language = null, string Theme = "Default",
    bool ApiEnabled = false, bool CompactModel = false, bool ApiNetwork = false, string? ProtectedApiKey = null,
    int PlaybackVolume = 100, bool SkipRecordingDeleteConfirmation = false, int EditorZoom = 100,
    Guid[]? FavoriteVoices = null, int SegmentBoundaryWidth = 3, bool ApiPcmStreaming = false)
{
    private static string PathToSettings => Path.Combine(Provisioner.FindRoot(), "studio-data", "preferences.json");

    public static Preferences Load()
    {
        try
        {
            var path = PathToSettings;
            return File.Exists(path)
                ? JsonSerializer.Deserialize<Preferences>(File.ReadAllText(path)) ?? new()
                : new();
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new();
        }
    }

    public void Save()
    {
        var path = PathToSettings;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
