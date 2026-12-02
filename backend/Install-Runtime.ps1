param(
    [Parameter(Mandatory)][string]$Root,
    [switch]$Cpu,
    [switch]$SkipPython,
    [switch]$SkipFfmpeg
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$env:PSModulePath = Join-Path $PSHOME 'Modules'
Import-Module Microsoft.PowerShell.Utility,Microsoft.PowerShell.Archive
$Root = [IO.Path]::GetFullPath($Root)
$runtime = Join-Path $Root 'studio-data\engine'
$downloads = Join-Path $runtime 'downloads'
$owner = Join-Path $runtime '.qwen-managed'
if ((Test-Path -LiteralPath $runtime) -and -not (Test-Path -LiteralPath $owner) -and
    (Get-ChildItem -LiteralPath $runtime -Force | Select-Object -First 1)) {
    throw "Directory is not managed by Qwen3 TTS Forge: $runtime"
}
New-Item -ItemType Directory -Force -Path $runtime | Out-Null
New-Item -ItemType File -Force -Path $owner | Out-Null
New-Item -ItemType Directory -Force -Path $downloads | Out-Null

function Get-Archive($Name, $Url, $Hash) {
    $target = Join-Path $downloads $Name
    if (-not (Test-Path -LiteralPath $target) -or (Get-FileHash -LiteralPath $target).Hash -ne $Hash) {
        $partial = "$target.part"
        $total = 0L
        try { $total = [long](Invoke-WebRequest -UseBasicParsing -Method Head -Uri $Url -TimeoutSec 15).Headers['Content-Length'] } catch {}
        $curl = Join-Path $env:SystemRoot 'System32\curl.exe'
        $downloaded = (Get-Item -LiteralPath $partial -ErrorAction SilentlyContinue).Length
        if ($total -eq 0 -or $downloaded -ne $total) {
            $curlArguments = "--fail --location --silent --show-error --retry 3 --continue-at - --output `"$partial`" `"$Url`""
            $transfer = Start-Process -FilePath $curl -ArgumentList $curlArguments -NoNewWindow -PassThru
            $timer = [Diagnostics.Stopwatch]::StartNew()
            do {
                $done = [long](Get-Item -LiteralPath $partial -ErrorAction SilentlyContinue).Length
                $rate = [Math]::Max(0, ($done - $downloaded) / [Math]::Max(0.1, $timer.Elapsed.TotalSeconds))
                $progress = @{file=$Name; done=$done; total=$total; rate=$rate} | ConvertTo-Json -Compress
                [Console]::WriteLine("QWEN_BYTES: $progress")
            } until ($transfer.WaitForExit(450))
            if ($transfer.ExitCode -eq 33) {
                Remove-Item -LiteralPath $partial -Force -ErrorAction SilentlyContinue
                throw "Server could not resume $Name. Retry to restart this file."
            }
            if ($transfer.ExitCode) { throw "Download failed: $Name (curl exit $($transfer.ExitCode))." }
        }
        [Console]::WriteLine("QWEN_STAGE: SHA-256 · $Name")
        if ((Get-FileHash -LiteralPath $partial).Hash -ne $Hash) {
            Remove-Item -LiteralPath $partial -Force
            throw "Checksum verification failed: $Name."
        }
        Move-Item -LiteralPath $partial -Destination $target -Force
    }
    return $target
}

function Install-VisualCpp {
    $vc = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64' -ErrorAction SilentlyContinue
    if ($vc.Installed -eq 1 -and [version]($vc.Version.TrimStart('v')) -ge [version]'14.40') { return }
    Write-Output 'QWEN_STAGE: Microsoft Visual C++ Runtime'
    $redist = Join-Path $downloads 'vc_redist.x64.exe'
    Invoke-WebRequest -UseBasicParsing -Uri 'https://aka.ms/vc14/vc_redist.x64.exe' -OutFile $redist
    $signature = Get-AuthenticodeSignature -LiteralPath $redist
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '^CN=Microsoft Corporation,') {
        throw 'Microsoft Visual C++ redistributable signature verification failed.'
    }
    $result = Start-Process -FilePath $redist -Verb RunAs -ArgumentList '/install','/quiet','/norestart' -Wait -PassThru
    if ($result.ExitCode -in 1641,3010) { exit 3010 }
    if ($result.ExitCode) { throw "Microsoft Visual C++ installation failed (exit $($result.ExitCode))." }
}

try {
    $ffmpeg = Join-Path $runtime 'ffmpeg-9.1-essentials_build\bin\ffmpeg.exe'
    if (-not $SkipFfmpeg) {
        if (-not (Test-Path -LiteralPath $ffmpeg)) {
            Write-Output 'QWEN_STAGE: FFmpeg'
            $zip = Get-Archive 'ffmpeg-9.1.zip' 'https://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-essentials_build.zip' 'b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd'
            Write-Output 'QWEN_STAGE: FFmpeg'
            Expand-Archive -LiteralPath $zip -DestinationPath $runtime -Force
        }
        & $ffmpeg -version
        if ($LASTEXITCODE) { throw 'FFmpeg could not be started.' }
        Remove-Item -LiteralPath (Join-Path $downloads 'ffmpeg-9.1.zip') -Force -ErrorAction SilentlyContinue
    }
    if ($SkipPython) { exit 0 }
    Install-VisualCpp

    $uvDir = Join-Path $runtime 'uv-0.13.5'
    $uv = Join-Path $uvDir 'uv.exe'
    if (-not (Test-Path -LiteralPath $uv)) {
        Write-Output 'QWEN_STAGE: uv'
        $zip = Get-Archive 'uv-0.13.5.zip' 'https://github.com/astral-sh/uv/releases/download/0.13.5/uv-x86_64-pc-windows-msvc.zip' 'a38b8d1902b7cfbc76b423ba1bb456f623f42064cdc72628b6075b89afd1019a'
        Expand-Archive -LiteralPath $zip -DestinationPath $uvDir -Force
    }
    $env:UV_NO_PROGRESS = '1'
    $env:UV_CACHE_DIR = Join-Path $runtime 'uv-cache'

    $distribution = Join-Path $runtime 'python-bin'
    $basePython = Join-Path $distribution 'python\python.exe'
    if (-not (Test-Path -LiteralPath $basePython)) {
        Write-Output 'QWEN_STAGE: Python 3.12'
        $archive = Get-Archive 'python-3.12.16.tar.gz' 'https://github.com/astral-sh/python-build-standalone/releases/download/20261124/cpython-3.12.16%2B20261124-x86_64-pc-windows-msvc-install_only.tar.gz' '8152ff5b6c6c044ddbbaa3531dda59cb9ce5bd6cb670d4c9ac2e3ab91afa8778'
        New-Item -ItemType Directory -Force -Path $distribution | Out-Null
        $tar = Join-Path $env:SystemRoot 'System32\tar.exe'
        & $tar -xf $archive -C $distribution
        if ($LASTEXITCODE) { throw 'Python archive extraction failed.' }
    }
    & $basePython --version
    if ($LASTEXITCODE) { throw 'Python could not be started.' }
    $venv = Join-Path $runtime 'venv'
    $python = Join-Path $venv 'Scripts\python.exe'
    if (-not (Test-Path -LiteralPath $python)) {
        & $uv venv --python $basePython $venv
        if ($LASTEXITCODE) { throw 'Python virtual environment creation failed.' }
    }

    $variant = 'cpu'
    if (-not $Cpu -and (
            (Test-Path -LiteralPath (Join-Path $env:SystemRoot 'System32\nvcuda.dll')) -or
            (Get-CimInstance Win32_VideoController -ErrorAction SilentlyContinue | Where-Object PNPDeviceID -Like '*VEN_10DE*')
    )) { $variant = 'cu128' }

    $hashes = @{
        cu128=@('7c78215c3af4f62e63f2b2e360f1722fc719b0853c7ac22666483d9810613a4c','e0203d44b6dcf4c59f2ce38f997616e663b2a23a9e0b20ebb90ea0c787b5e86a')
        cpu=@('1abeaa46fa7532ed35ed79146f4de5d7a9d4b30462c98052ea4ddfe781ea3eca','95d517bd1a0a28dacd1c37550ced95cab64f3a7a4ef9b8219b41049388a71163')
    }
    $marker = Join-Path $venv "torch-$variant.ready"
    if (-not (Test-Path -LiteralPath $marker)) {
        Write-Output "QWEN_STAGE: PyTorch ($variant)"
        $wheels = @()
        $packages = @('torch','torchaudio')
        for ($i=0; $i -lt $packages.Count; $i++) {
            $name = "$($packages[$i])-2.11.0+$variant-cp312-cp312-win_amd64.whl"
            $wheels += Get-Archive $name "https://download-r2.pytorch.org/whl/$variant/$($name.Replace('+','%2B'))" $hashes[$variant][$i]
        }
        Write-Output 'QWEN_STAGE: PyTorch'
        & $uv pip install --python $python @wheels
        if ($LASTEXITCODE) { throw 'PyTorch installation failed.' }
        Remove-Item -Path (Join-Path $venv 'torch-*.ready') -Force -ErrorAction SilentlyContinue
        New-Item -ItemType File -Force -Path $marker | Out-Null
        Remove-Item -LiteralPath $wheels -Force
    }
    Write-Output 'QWEN_STAGE: Qwen3-TTS and API dependencies'
    & $uv pip install --python $python -r (Join-Path $PSScriptRoot 'requirements.txt')
    if ($LASTEXITCODE) { throw 'Qwen3-TTS dependencies could not be installed.' }
    & $uv pip check --python $python
    if ($LASTEXITCODE) { throw 'Python dependencies are inconsistent.' }
    & $python -c 'from qwen_tts import Qwen3TTSModel; import fastapi, uvicorn'
    if ($LASTEXITCODE) { throw 'The Python backend could not be imported.' }
    if ($variant -eq 'cu128') {
        & $python -c 'import torch; assert torch.cuda.is_available(); torch.ones(1).cuda().cpu(); print(torch.cuda.get_device_name(0))'
        if ($LASTEXITCODE) { throw 'CUDA test failed. Update the NVIDIA driver or select CPU mode.' }
    }

    Remove-Item -Path (Join-Path $downloads '*.zip') -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath (Join-Path $downloads 'python-3.12.16.tar.gz') -Force -ErrorAction SilentlyContinue
    New-Item -ItemType File -Force -Path (Join-Path $runtime 'python.ready') | Out-Null
    exit 0
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
