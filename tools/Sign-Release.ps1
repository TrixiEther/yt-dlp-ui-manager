#requires -Version 7.0
param([Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$version = ([xml](Get-Content -Raw -LiteralPath (Join-Path $root 'src/YtDlpManager.csproj'))).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Проверьте версию проекта.' }
$msi = "yt-dlp-ui-manager-$version-x64.msi"
$exe = 'yt-dlp-ui-manager.exe'
$folder = (Resolve-Path -LiteralPath $Directory).Path
$sums = [IO.File]::ReadAllBytes((Join-Path $folder 'SHA256SUMS.txt'))
$expected = foreach ($name in $msi, $exe) {
    $hash = (Get-FileHash -LiteralPath (Join-Path $folder $name) -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $name"
}
if ([Convert]::ToBase64String($sums) -cne [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes(($expected -join "`n") + "`n"))) {
    throw 'Содержимое пакетов, их имена или версия не совпадают со списком SHA-256.'
}
if ((Get-Item -LiteralPath (Join-Path $folder $exe)).VersionInfo.FileVersion -notin @($version, "$version.0")) {
    throw 'Версия EXE не соответствует проекту.'
}
$source = Get-Content -Raw -LiteralPath (Join-Path $root 'src/Publisher.cs')
$pin = [regex]::Match($source, 'const string PublicKey = "([^"]+)"').Groups[1].Value
$key = [Security.Cryptography.CngKey]::Open('yt-dlp-ui-manager.ReleaseSigning.v1',
    [Security.Cryptography.CngProvider]::MicrosoftSoftwareKeyStorageProvider)
try {
    $signer = [Security.Cryptography.ECDsaCng]::new($key)
    try {
        if ($key.ExportPolicy -ne 0 -or [Convert]::ToBase64String($signer.ExportSubjectPublicKeyInfo()) -cne $pin) {
            throw 'Ключ не соответствует открытому ключу приложения.'
        }
        $sha = [Security.Cryptography.HashAlgorithmName]::SHA256
        $signature = $signer.SignData($sums, $sha)
        if ($signature.Length -ne 64 -or !$signer.VerifyData($sums, $signature, $sha)) { throw 'Ошибка проверки подписи.' }
        $file = [IO.File]::Open((Join-Path $folder 'SHA256SUMS.txt.sig'), [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
        try { $file.Write($signature, 0, $signature.Length) } finally { $file.Dispose() }
        "Подпись SHA256SUMS.txt.sig для $version проверена. Публикация не выполнялась."
    } finally { $signer.Dispose() }
} finally { $key.Dispose() }
