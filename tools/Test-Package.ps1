#requires -Version 7.0
$ErrorActionPreference = 'Stop'
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    $version = ([xml](Get-Content -Raw src/YtDlpManager.csproj)).Project.PropertyGroup.Version
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected a three-part MSI version' }
    $output = Join-Path $PWD "artifacts/v$version"
    $stage = Join-Path $PWD ".work/inspect-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Path $stage | Out-Null
    $msi = Join-Path $output "yt-dlp-ui-manager-$version-x64.msi"
    & ./.work/tools/wix.exe msi decompile $msi -x (Join-Path $stage 'unpack') -o (Join-Path $stage 'inspected.wxs')
    if ($LASTEXITCODE) { throw 'Could not inspect installer' }
    python -B tools/check_package.py $output $stage $version
    if ($LASTEXITCODE) { throw 'Package check failed' }
    $release = Join-Path $stage 'release'
    if ($env:GITHUB_OUTPUT) { "release=$release" >> $env:GITHUB_OUTPUT }
    "Verified files at $release"
} finally {
    Pop-Location
}
