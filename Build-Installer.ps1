$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath $PSScriptRoot
try {
    $compiler = (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source
    if (-not $compiler) {
        $compiler = Join-Path $env:ProgramFiles 'Inno Setup 7\ISCC.exe'
        if (-not (Test-Path -LiteralPath $compiler)) { throw 'Inno Setup 7 compiler (ISCC.exe) is required.' }
    }

    $env:DOTNET_CLI_HOME = Join-Path $PWD '.nuget'
    $env:DOTNET_NOLOGO = '1'
    $payload = Join-Path $PWD ('.runtime\publish-' + [guid]::NewGuid().ToString('N'))
    $build = "$payload-build"
    dotnet restore Studio/Studio.csproj --packages .nuget/packages
    if ($LASTEXITCODE) { throw 'NuGet restore failed.' }
    # The installer excludes PDBs. Older SDKs also reject SHA-256 Git commits when generating Source Link.
    dotnet publish Studio/Studio.csproj -c Release --no-restore --no-self-contained -o $payload "-p:OutputPath=$build" -p:AppHostDotNetSearch=AppRelative -p:AppHostRelativeDotNet=runtime/dotnet -p:EnableSourceLink=false
    if ($LASTEXITCODE) { throw 'WinUI publish failed.' }
    # Framework-dependent publish omits the app's unpackaged XAML resources.
    foreach ($resource in 'Qwen3TtsForge.pri', 'App.xbf', 'MainWindow.xbf') {
        Copy-Item -LiteralPath (Join-Path $build $resource) -Destination $payload
    }
    $runtimeZip = Join-Path $PWD '.runtime\dotnet-runtime-10.0.15-win-x64.zip'
    $runtimeHash = '06f0bedd59ae4ac722ada805a6d6bbf605bcdc790c71f59b7003878072902b5cde5dec8c40c0baa81192660d4748e9d79afdbdcb0c0ea9d6b821d0a044c4c6dd'
    if (-not (Test-Path -LiteralPath $runtimeZip) -or
        (Get-FileHash -LiteralPath $runtimeZip -Algorithm SHA512).Hash -ne $runtimeHash) {
        curl.exe --fail --location --silent --show-error --retry 3 --output "$runtimeZip.part" 'https://builds.dotnet.microsoft.com/dotnet/Runtime/10.0.15/dotnet-runtime-10.0.15-win-x64.zip'
        if ($LASTEXITCODE -or (Get-FileHash -LiteralPath "$runtimeZip.part" -Algorithm SHA512).Hash -ne $runtimeHash) {
            throw '.NET Runtime download or verification failed.'
        }
        Move-Item -LiteralPath "$runtimeZip.part" -Destination $runtimeZip -Force
    }
    Expand-Archive -LiteralPath $runtimeZip -DestinationPath (Join-Path $payload 'runtime\dotnet')
    & $compiler "-dPublishDir=$payload" installer/QwenTtsStudio.iss
    if ($LASTEXITCODE) { throw 'Inno Setup build failed.' }
}
finally {
    Pop-Location
}
