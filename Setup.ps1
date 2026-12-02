param([switch]$Cpu)

$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath $PSScriptRoot
try {
    foreach ($tool in 'uv', 'dotnet') {
        if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) {
            throw "$tool is required. See README.md."
        }
    }
    if (-not $env:QWEN_FFMPEG -and -not (Get-Command ffmpeg -ErrorAction SilentlyContinue)) {
        throw 'FFmpeg is required. See README.md.'
    }

    $env:UV_CACHE_DIR = Join-Path $PWD '.uv-cache'
    $env:UV_PYTHON_INSTALL_DIR = Join-Path $PWD '.python'
    $env:DOTNET_CLI_HOME = Join-Path $PWD '.nuget'
    $env:DOTNET_NOLOGO = '1'
    uv python install 3.12 --no-bin
    if ($LASTEXITCODE) { throw 'Python installation failed.' }
    if (-not (Test-Path -LiteralPath '.venv/Scripts/python.exe')) {
        uv venv --python 3.12
        if ($LASTEXITCODE) { throw 'Virtual environment creation failed.' }
    }
    $index = 'https://download.pytorch.org/whl/cu128'
    $variant = 'cu128'
    if ($Cpu -or -not (Get-Command nvidia-smi -ErrorAction SilentlyContinue)) {
        $index = 'https://download.pytorch.org/whl/cpu'
        $variant = 'cpu'
    }
    uv pip install --python .venv/Scripts/python.exe "torch==2.11.0+$variant" "torchaudio==2.11.0+$variant" --index-url $index
    if ($LASTEXITCODE) { throw 'PyTorch installation failed.' }
    uv pip install --python .venv/Scripts/python.exe -r backend/requirements.txt
    if ($LASTEXITCODE) { throw 'Qwen TTS backend installation failed.' }
    dotnet restore Studio/Studio.csproj --packages .nuget/packages
    if ($LASTEXITCODE) { throw 'NuGet restore failed.' }
    dotnet build Studio/Studio.csproj -c Release --no-restore
    if ($LASTEXITCODE) { throw 'WinUI build failed.' }
    Write-Host 'Setup complete. Open Start.cmd to launch Qwen3 TTS Forge.'
}
finally {
    Pop-Location
}
