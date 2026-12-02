using System.Net;
using System.Net.Http;
using System.Text.Json;
using Microsoft.UI.Xaml;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

public sealed partial class MainWindow
{
    private const string RepositoryOwner = "Tor-del";
    private const string RepositoryName = "Qwen3-TTS-Forge";
    private const string RepositoryUrl = "https://github.com/" + RepositoryOwner + "/" + RepositoryName;
    private static readonly HttpClient UpdatesClient = new();

    private async void CheckForUpdates(object sender, RoutedEventArgs args)
    {
        if (closed || !CheckUpdatesButton.IsEnabled) return;
        var current = typeof(App).Assembly.GetName().Version!;
        CheckUpdatesButton.IsEnabled = false;
        AboutRelease.Visibility = Visibility.Collapsed;
        AboutUpdateStatus.Visibility = Visibility.Visible;
        AboutUpdateStatus.Text = L("CheckingUpdates");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.github.com/repos/{RepositoryOwner}/{RepositoryName}/releases/latest");
            request.Headers.UserAgent.ParseAdd($"{RepositoryName}/{current.ToString(3)}");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await UpdatesClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (closed) return;
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                AboutUpdateStatus.Text = L("NoPublishedUpdates");
                return;
            }
            response.EnsureSuccessStatusCode();
            await using var body = await response.Content.ReadAsStreamAsync(limit.Token);
            using var release = await JsonDocument.ParseAsync(body, cancellationToken: limit.Token);
            if (closed) return;
            var tag = release.RootElement.GetProperty("tag_name").GetString();
            if (tag is null || !Version.TryParse(tag.StartsWith('v') ? tag[1..] : tag, out var latest) || latest.Build < 0)
            {
                AboutUpdateStatus.Text = L("UpdatesUnavailable");
                return;
            }
            var version = new Version(latest.Major, latest.Minor, latest.Build, Math.Max(0, latest.Revision));
            if (version <= current)
            {
                AboutUpdateStatus.Text = L("AppIsUpToDate", current.ToString(3));
                return;
            }
            AboutUpdateStatus.Text = L("UpdateAvailable", tag);
            AboutRelease.NavigateUri = new Uri($"{RepositoryUrl}/releases/tag/{Uri.EscapeDataString(tag)}");
            AboutRelease.Visibility = Visibility.Visible;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException or
            InvalidOperationException or KeyNotFoundException or OperationCanceledException)
        {
            if (!closed) AboutUpdateStatus.Text = L("UpdatesUnavailable");
        }
        finally
        {
            if (!closed) CheckUpdatesButton.IsEnabled = true;
        }
    }
}
