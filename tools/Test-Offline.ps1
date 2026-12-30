#requires -Version 7.0
$ErrorActionPreference = 'Stop'
Push-Location (Split-Path -Parent $PSScriptRoot)
$originalPath = $env:PATH
try {
    $fixture = Join-Path $PWD '.work/offline-engine'
    dotnet build tools/OfflineEngine/yt-dlp.csproj -c Release -o $fixture --nologo
    if ($LASTEXITCODE) { throw 'Could not build offline fixture' }
    $env:PATH = "$fixture;$originalPath"
    dotnet run --project tests/PrototypeChecks.csproj -c Release --no-build -- --offline --large --themes --video-fixture
    if ($LASTEXITCODE) { throw 'Offline checks failed' }
} finally {
    $env:PATH = $originalPath
    Pop-Location
}
