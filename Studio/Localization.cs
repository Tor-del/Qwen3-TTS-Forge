using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;

namespace QwenTtsStudio;

internal static class Localization
{
    private static Dictionary<string, string> strings = [];
    public static string Language { get; private set; } = "en-US";
    public static string DefaultLanguage { get; private set; } = "en-US";

    public static void Initialize(ResourceDictionary resources, string? language)
    {
        var ini = Path.Combine(AppContext.BaseDirectory, "studio.ini");
        var selected = File.Exists(ini)
            ? File.ReadLines(ini).FirstOrDefault(line => line.StartsWith("Language=", StringComparison.OrdinalIgnoreCase))?[9..].Trim()
            : null;
        DefaultLanguage = selected is "ru-RU" or "en-US" ? selected
            : CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru" ? "ru-RU" : "en-US";
        Language = language is "ru-RU" or "en-US" ? language : DefaultLanguage;
        var culture = CultureInfo.GetCultureInfo(Language);
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.CurrentUICulture = culture;
        var path = Path.Combine(AppContext.BaseDirectory, "Strings", Language + ".json");
        strings = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? [];
        foreach (var (key, value) in strings)
            resources[key] = value;
    }

    public static string L(string key) => strings[key];

    public static string L(string key, params object?[] values) =>
        string.Format(CultureInfo.CurrentCulture, L(key), values);
}
