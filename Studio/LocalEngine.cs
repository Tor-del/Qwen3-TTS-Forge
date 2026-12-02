using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

internal sealed class ApiListenerException(string? message, bool? running) : InvalidOperationException(message)
{
    public bool? Running { get; } = running;
}

internal sealed class LocalEngine : IDisposable
{
    private Process? process;
    private string? runtime;
    private string? startupError;
    private readonly string studioKey = NewKey();
    private readonly int port;
    public string Key { get; } = NewKey();
    public static string NewKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public HttpClient Client { get; private set; } = null!;

    public LocalEngine()
    {
        var setting = Environment.GetEnvironmentVariable("QWEN_PORT");
        port = int.TryParse(setting, out var value) && value is > 0 and <= 65535 ? value : 8765;
    }

    public string[] ApiAddresses(bool network)
    {
        var addresses = new List<string>();
        if (network)
        {
            try
            {
                foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces()
                    .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up && adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                    .Select(adapter => adapter.GetIPProperties()).OrderByDescending(adapter => adapter.GatewayAddresses.Count > 0))
                    foreach (var binding in adapter.UnicastAddresses)
                        if (binding.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(binding.Address))
                            addresses.Add($"http://{binding.Address}:{port}/v1");
            }
            catch (NetworkInformationException) { }
        }
        addresses.Add($"http://127.0.0.1:{port}/v1");
        return addresses.Distinct().ToArray();
    }

    public async Task StartAsync(string root, EnginePaths paths, CancellationToken cancellation)
    {
        Stop();
        startupError = null;
        runtime = Path.Combine(root, ".runtime", $"engine-{Guid.NewGuid():N}");
        Directory.CreateDirectory(runtime);
        var startInfo = new ProcessStartInfo(paths.Python!)
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        startInfo.ArgumentList.Add(Path.Combine(root, "backend", "server.py"));
        startInfo.Environment["PYTHONUTF8"] = "1";
        startInfo.Environment["QWEN_UI_LANGUAGE"] = Localization.Language;
        if (Provisioner.KnownWorkspace() is { } workspace)
            startInfo.Environment["QWEN_WORKSPACE_ROOT"] = workspace;
        startInfo.Environment["QWEN_API_KEY"] = Key;
        startInfo.Environment["QWEN_STUDIO_KEY"] = studioKey;
        startInfo.Environment["QWEN_INTERNAL_ENGINE"] = "1";
        startInfo.Environment["QWEN_PORT"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        startInfo.Environment["QWEN_FFMPEG"] = paths.Ffmpeg!;
        startInfo.Environment["QWEN_REQUIRE_LOCAL_MODELS"] = "1";
        startInfo.Environment["TEMP"] = runtime;
        startInfo.Environment["TMP"] = runtime;
        var child = new Process { StartInfo = startInfo };
        var boundPort = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        child.OutputDataReceived += (_, args) =>
        {
            if (args.Data is { } line && line.StartsWith("QWEN_ENGINE_PORT=", StringComparison.Ordinal)
                && int.TryParse(line.AsSpan(17), out var assigned) && assigned is > 0 and <= 65535)
                boundPort.TrySetResult(assigned);
        };
        child.ErrorDataReceived += (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(args.Data))
                startupError = args.Data;
        };
        process = child;
        child.Start();
        child.BeginOutputReadLine();
        child.BeginErrorReadLine();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var exited = child.WaitForExitAsync(deadline.Token);
            var signaled = await Task.WhenAny(boundPort.Task, exited).WaitAsync(deadline.Token);
            if (signaled == exited)
                throw new InvalidOperationException(L("EngineExited", startupError));
            var assignedPort = await boundPort.Task;
            Client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{assignedPort}/"),
                Timeout = Timeout.InfiniteTimeSpan
            };
            Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", studioKey);
            while (true)
            {
                if (child.HasExited)
                    throw new InvalidOperationException(L("EngineExited", startupError));
                try
                {
                    using var response = await Client.GetAsync("studio/health", deadline.Token);
                    if (response.IsSuccessStatusCode)
                        return;
                    if (response.StatusCode == HttpStatusCode.Unauthorized)
                        throw new InvalidOperationException(L("EngineAuthorizationFailed"));
                }
                catch (HttpRequestException)
                {
                }
                await Task.Delay(250, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            Stop();
            throw new TimeoutException(L("EngineTimeout"));
        }
        catch
        {
            Stop();
            throw;
        }
    }

    public async Task SetApiEnabledAsync(bool enabled, bool network, bool pcmStreaming, string? key, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await Client.PutAsJsonAsync("studio/api", new { enabled, network, pcm_streaming = pcmStreaming, key = key ?? Key }, limit.Token);
        if (response.IsSuccessStatusCode)
            return;
        using var detail = JsonDocument.Parse(await response.Content.ReadAsStringAsync(limit.Token));
        bool? running = response.Headers.TryGetValues("X-Qwen-Api-Running", out var status) ? status.FirstOrDefault() == "1" : null;
        throw new ApiListenerException(detail.RootElement.GetProperty("error").GetProperty("message").GetString(), running);
    }

    public void Dispose() => Stop();

    private void Stop()
    {
        Client?.Dispose();
        if (process is null)
            return;
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(3000);
            }
        }
        catch (InvalidOperationException)
        {
        }
        finally
        {
            process.Dispose();
            process = null;
            if (runtime is not null)
            {
                try { Directory.Delete(runtime, recursive: true); }
                catch (IOException) { }
            }
        }
    }
}
