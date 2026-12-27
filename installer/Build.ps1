param([string]$RestoreConfigFile)
$ErrorActionPreference = 'Stop'
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    $project = 'src\YtDlpManager.csproj'
    $version = ([xml](Get-Content -Raw -LiteralPath $project)).Project.PropertyGroup.Version
    $wix = '.work\tools\wix.exe'
    if (!(Test-Path -LiteralPath $wix)) {
        dotnet tool install wix --version 4.0.6 --allow-roll-forward --tool-path .work\tools
        if ($LASTEXITCODE) { throw 'WiX installation failed' }
    }

    $ui = '.work\.wix\extensions\WixToolset.UI.wixext\4.0.6\wixext4\WixToolset.UI.wixext.dll'
    if (!(Test-Path -LiteralPath $ui)) {
        Push-Location .work
        try {
            .\tools\wix.exe extension add WixToolset.UI.wixext/4.0.6
            if ($LASTEXITCODE) { throw 'WiX UI installation failed' }
        } finally { Pop-Location }
    }
    $output = "artifacts\v$version"
    $portable = "$output\win-x64"
    $msi = "$output\yt-dlp-ui-manager-$version-x64.msi"
    $publish = @('publish', $project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
        '-p:PublishSingleFile=true', '-p:EnableCompressionInSingleFile=true', '-p:DebugType=None',
        '-p:UseSharedCompilation=false', '-m:1', '-o', $portable)
    if ($RestoreConfigFile) { $publish += "-p:RestoreConfigFile=$RestoreConfigFile" }
    dotnet @publish
    if ($LASTEXITCODE) { throw 'Publishing failed' }

    & $wix build installer\Package.wxs -arch x64 -ext $ui -culture ru-RU -d "AppVersion=$version" -d "Publish=$portable" -pdbtype none -o $msi
    if ($LASTEXITCODE) { throw 'MSI build failed' }
    Get-Item -LiteralPath $msi, "$portable\yt-dlp-ui-manager.exe" | Select-Object Name, Length
}
finally { Pop-Location }
