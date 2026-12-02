using System.Diagnostics;
using System.Text;
using Microsoft.Win32;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

internal sealed record EnginePaths(string? Python, string? Ffmpeg)
{
    public bool Complete => Python is not null && Ffmpeg is not null;
}

internal sealed class Provisioner(string root)
{
    private string ManagedEngine => Path.Combine(root, "studio-data", "engine");
    private const string FfmpegPath = "ffmpeg-9.1-essentials_build/bin/ffmpeg.exe";
    private const string PythonProbe = """
        import sys
        from importlib.util import find_spec
        packages = ('qwen_tts', 'torch', 'torchaudio', 'transformers', 'numpy',
                    'soundfile', 'fastapi', 'uvicorn', 'requests', 'huggingface_hub')
        sys.exit(0 if sys.version_info >= (3, 10) and all(map(find_spec, packages)) else 1)
        """;

    public static string? KnownWorkspace()
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrEmpty(documents))
            return null;
        var workspace = Path.Combine(documents, "ChatGPT", "Qwen TTS Studio");
        return File.Exists(Path.Combine(workspace, "Studio", "Studio.csproj"))
            && File.Exists(Path.Combine(workspace, "backend", "server.py")) ? workspace : null;
    }

    public static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null;
            directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "backend", "server.py")))
                return directory.FullName;
        }
        throw new InvalidOperationException(L("BackendMissing"));
    }

    public async Task<EnginePaths> DetectAsync(CancellationToken token)
    {
        // Candidate checks must stay off the UI thread even before the first subprocess starts.
        return await Task.Run(async () =>
        {
            var workspace = KnownWorkspace();
            var ffmpegCandidates = Paths(Environment.GetEnvironmentVariable("QWEN_FFMPEG"),
                Path.Combine(ManagedEngine, FfmpegPath), Path.Combine(root, "runtime", FfmpegPath),
                workspace is null ? null : Path.Combine(workspace, "studio-data", "engine", FfmpegPath),
                workspace is null ? null : Path.Combine(workspace, "runtime", FfmpegPath))
                .Concat(OnPath("ffmpeg.exe"));

            var managedPython = File.Exists(Path.Combine(ManagedEngine, "python.ready"))
                ? Path.Combine(ManagedEngine, "venv", "Scripts", "python.exe") : null;
            var setting = Path.Combine(root, "studio-data", "python-path.txt");
            var chosen = File.Exists(setting) ? File.ReadAllText(setting).Trim() : null;
            var pythonCandidates = Paths(Environment.GetEnvironmentVariable("QWEN_PYTHON"), chosen, managedPython,
                Path.Combine(root, ".venv", "Scripts", "python.exe"),
                Path.Combine(root, "runtime", "venv", "Scripts", "python.exe"),
                workspace is null ? null : Path.Combine(workspace, ".venv", "Scripts", "python.exe"),
                UnderEnvironment("VIRTUAL_ENV", "Scripts/python.exe"),
                UnderEnvironment("CONDA_PREFIX", "python.exe"))
                .Concat(OnPath("python.exe")).Concat(OnPath("python3.exe")).Concat(RegisteredPython());
            var detected = await Task.WhenAll(
                FindWorkingAsync(pythonCandidates, ["-I", "-c", PythonProbe], token),
                FindWorkingAsync(ffmpegCandidates, ["-version"], token));
            return new EnginePaths(detected[0], detected[1]);
        }, token);
    }

    public Task InstallEngineAsync(EnginePaths paths, bool cpu, Action<string> output, CancellationToken token)
    {
        var executable = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var arguments = new List<string>
        {
            "-NoLogo", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
            Path.Combine(root, "backend", "Install-Runtime.ps1"), "-Root", root
        };
        if (cpu) arguments.Add("-Cpu");
        if (paths.Python is not null) arguments.Add("-SkipPython");
        if (paths.Ffmpeg is not null) arguments.Add("-SkipFfmpeg");
        return RunCheckedAsync(executable, arguments, output, token);
    }

    public Task InstallModelsAsync(string python, IReadOnlyList<string> keys, Action<string> output,
        CancellationToken token) =>
        RunCheckedAsync(python, [Path.Combine(root, "backend", "download_models.py"),
            Path.Combine(root, "studio-data", "models"), .. keys], output, token);

    private async Task RunCheckedAsync(string file, IEnumerable<string> arguments, Action<string> output,
        CancellationToken token)
    {
        string? error = null;
        var exit = await RunAsync(file, arguments, output, line => error = line, token).ConfigureAwait(false);
        if (exit == 3010)
            throw new InvalidOperationException(L("RestartVisualCpp"));
        if (exit != 0)
            throw new InvalidOperationException(error ?? L("SetupExit", exit));
    }

    private async Task<string?> FindWorkingAsync(IEnumerable<string> candidates, string[] arguments, CancellationToken token)
    {
        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            if (await ProbeAsync(candidate, arguments, token).ConfigureAwait(false))
                return candidate;
        return null;
    }

    private async Task<bool> ProbeAsync(string file, string[] arguments, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        try { return await RunAsync(file, arguments, null, null, limit.Token).ConfigureAwait(false) == 0; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private async Task<int> RunAsync(string file, IEnumerable<string> arguments,
        Action<string>? output, Action<string>? error, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo(file)
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        startInfo.Environment["PYTHONUTF8"] = "1";
        startInfo.Environment["QWEN_UI_LANGUAGE"] = Localization.Language;
        if (KnownWorkspace() is { } workspace)
            startInfo.Environment["QWEN_WORKSPACE_ROOT"] = workspace;
        using var child = new Process { StartInfo = startInfo };
        child.OutputDataReceived += (_, args) =>
        {
            if (args.Data is { Length: > 0 } line) output?.Invoke(line);
        };
        child.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is { Length: > 0 } line) error?.Invoke(line);
        };
        child.Start();
        using var cancellation = token.Register(() =>
        {
            try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });
        child.BeginOutputReadLine();
        child.BeginErrorReadLine();
        await child.WaitForExitAsync().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return child.ExitCode;
    }

    private static string? UnderEnvironment(string name, string file) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } directory ? Path.Combine(directory, file) : null;

    private static IEnumerable<string> Paths(params string?[] paths) =>
        paths.OfType<string>().Where(path => Path.IsPathFullyQualified(path) && File.Exists(path));

    private static IEnumerable<string> OnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(path => path.Trim('"'))
            .Where(path => Path.IsPathFullyQualified(path)
                && !path.EndsWith("WindowsApps", StringComparison.OrdinalIgnoreCase))
            .Select(path => Path.Combine(path, name)).Where(File.Exists);

    private static IEnumerable<string> RegisteredPython()
    {
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var registry = hive.OpenSubKey(@"Software\Python");
            foreach (var company in registry?.GetSubKeyNames() ?? [])
            {
                using var family = registry?.OpenSubKey(company);
                foreach (var tag in family?.GetSubKeyNames() ?? [])
                {
                    using var install = family?.OpenSubKey($@"{tag}\InstallPath");
                    var executable = install?.GetValue("ExecutablePath") as string;
                    var folder = install?.GetValue(null) as string;
                    foreach (var path in Paths(executable, folder is null ? null : Path.Combine(folder, "python.exe")))
                        yield return path;
                }
            }
        }
    }
}
