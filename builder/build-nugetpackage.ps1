# DMicroservices NuGet paketini üretir.
#
# Etkileşimli kullanım:
#   build-nugetpackage.cmd
#
# Otomasyon:
#   build-nugetpackage.cmd -Bump None
#   build-nugetpackage.cmd -Bump Patch
#   build-nugetpackage.cmd -Bump Minor -Configuration Release
#
# Sürüm numarası DMicroservices\DMicroservices.csproj içindeki <Version> alanından okunur.
# Sürüm artırılırsa paket başarıyla üretildikten sonra csproj içindeki
# <Version>, <AssemblyVersion> ve <FileVersion> alanları güncellenir.
# Çıktılar artifacts\<sürüm> altında oluşturulur.
param(
    [ValidateSet('', 'Patch', 'Minor', 'Major', 'None')]
    [string]$Bump = '',

    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',

    [string]$Root = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if (-not $Root) {
    $Root = Join-Path $PSScriptRoot '..'
}
$Root = (Resolve-Path -LiteralPath $Root).Path

$projectName = 'DMicroservices'
$projectFile = Join-Path $Root "$projectName\$projectName.csproj"
if (-not (Test-Path -LiteralPath $projectFile)) {
    throw "Proje dosyası bulunamadı: $projectFile"
}

# ─── Sürümü csproj içinden oku ──────────────────────────────────
$projectBytes = [IO.File]::ReadAllBytes($projectFile)
$hasBom = $projectBytes.Length -ge 3 -and $projectBytes[0] -eq 0xEF -and $projectBytes[1] -eq 0xBB -and $projectBytes[2] -eq 0xBF
$projectText = [IO.File]::ReadAllText($projectFile)

$versionMatch = [regex]::Match($projectText, '<Version>\s*([^<]+?)\s*</Version>')
if (-not $versionMatch.Success) {
    throw "$projectName.csproj içinde <Version> alanı bulunamadı."
}
$currentVersion = $versionMatch.Groups[1].Value

if ($currentVersion -notmatch '^\d+\.\d+\.\d+$') {
    throw "$projectName.csproj sürümü geçersiz: '$currentVersion' (beklenen biçim: 1.2.3)"
}

$parts = $currentVersion.Split('.') | ForEach-Object { [int]$_ }
$versions = [ordered]@{
    Patch = "$($parts[0]).$($parts[1]).$($parts[2] + 1)"
    Minor = "$($parts[0]).$($parts[1] + 1).0"
    Major = "$($parts[0] + 1).0.0"
    None  = $currentVersion
}

function Read-Choice([string]$Title, [string[]]$Labels, [int]$Default) {
    Write-Host ''
    Write-Host $Title -ForegroundColor Cyan
    for ($i = 0; $i -lt $Labels.Count; $i++) {
        $defaultText = if (($i + 1) -eq $Default) { ' (varsayılan)' } else { '' }
        Write-Host ('  [{0}] {1}{2}' -f ($i + 1), $Labels[$i], $defaultText)
    }

    while ($true) {
        $answer = Read-Host 'Seçim (Enter = varsayılan)'
        if ([string]::IsNullOrWhiteSpace($answer)) { return $Default }
        $number = 0
        if ([int]::TryParse($answer, [ref]$number) -and $number -ge 1 -and $number -le $Labels.Count) {
            return $number
        }
        Write-Host 'Geçersiz seçim, tekrar deneyin.' -ForegroundColor Yellow
    }
}

function Invoke-Dotnet([string[]]$Arguments, [string]$Description) {
    & dotnet @Arguments | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "$Description başarısız (dotnet çıkış kodu: $LASTEXITCODE)"
    }
}

function Remove-SafeDirectory([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return }

    $artifactsRoot = [IO.Path]::GetFullPath((Join-Path $Root 'artifacts'))
    $resolved = [IO.Path]::GetFullPath($Path)
    $prefix = $artifactsRoot.TrimEnd('\') + '\'
    if (-not $resolved.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Güvenlik denetimi: yalnızca artifacts altı temizlenebilir: $resolved"
    }

    Remove-Item -LiteralPath $resolved -Recurse -Force
}

function Test-NuGetPackage([string]$Path, [string]$ExpectedId, [string]$ExpectedVersion) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $nuspecEntry = $zip.Entries | Where-Object { $_.FullName -like '*.nuspec' -and $_.FullName -notlike '*/*' } | Select-Object -First 1
        if (-not $nuspecEntry) { throw "Paket içinde .nuspec bulunamadı: $Path" }

        $reader = New-Object IO.StreamReader($nuspecEntry.Open())
        try { [xml]$nuspec = $reader.ReadToEnd() } finally { $reader.Dispose() }

        $id = $nuspec.package.metadata.id
        $version = $nuspec.package.metadata.version
        if ($id -ne $ExpectedId) { throw "Paket id doğrulanamadı: $id" }
        if ($version -ne $ExpectedVersion) { throw "Paket sürümü doğrulanamadı: $version" }

        $dll = $zip.Entries | Where-Object { $_.FullName -like "lib/*/$ExpectedId.dll" } | Select-Object -First 1
        if (-not $dll) { throw "Paket içinde lib/*/$ExpectedId.dll bulunamadı." }
    }
    finally {
        $zip.Dispose()
    }
}

function Set-ProjectVersion([string]$NewVersion) {
    $text = $projectText
    foreach ($tag in @('Version', 'AssemblyVersion', 'FileVersion')) {
        $text = [regex]::Replace($text, "<$tag>\s*[^<]*?\s*</$tag>", "<$tag>$NewVersion</$tag>")
    }
    [IO.File]::WriteAllText($projectFile, $text, [Text.UTF8Encoding]::new($hasBom))
}

# ═══════════════════════════════════════════════════════════════════
# ANA AKIŞ
# ═══════════════════════════════════════════════════════════════════

Write-Host ''
Write-Host "=== $projectName NuGet paket oluşturucu ===" -ForegroundColor Magenta
Write-Host "Proje       : $projectFile"
Write-Host "Mevcut sürüm: $currentVersion"

if (-not $Bump) {
    $choice = Read-Choice 'Paket sürümü artırılsın mı?' @(
        "Yama artır  -> $($versions.Patch)",
        "Küçük artır -> $($versions.Minor)",
        "Büyük artır -> $($versions.Major)",
        "Aynı kalsın -> $($versions.None)") 1
    $Bump = @('Patch', 'Minor', 'Major', 'None')[$choice - 1]
}

$version          = $versions[$Bump]
$artifactsRoot    = Join-Path $Root 'artifacts'
$outputDirectory  = Join-Path $artifactsRoot $version
$stagingDirectory = Join-Path $artifactsRoot '_nuget_staging'

Remove-SafeDirectory $stagingDirectory
New-Item -ItemType Directory -Force -Path $stagingDirectory | Out-Null
New-Item -ItemType Directory -Force -Path $outputDirectory | Out-Null

Write-Host ''
Write-Host "Sürüm: $version | Yapılandırma: $Configuration" -ForegroundColor Cyan
Write-Host '-> NuGet paketi üretiliyor (dotnet pack)...'
Invoke-Dotnet @(
    'pack', $projectFile,
    '-c', $Configuration,
    "-p:Version=$version",
    "-p:PackageVersion=$version",
    "-p:AssemblyVersion=$version",
    "-p:FileVersion=$version",
    '-p:GeneratePackageOnBuild=false',
    '-p:IncludeSymbols=true',
    '-p:SymbolPackageFormat=snupkg',
    '-p:NuGetAudit=false',
    '-o', $stagingDirectory,
    '-nologo',
    '-v', 'minimal'
) 'NuGet paketleme'

$outputs = [Collections.Generic.List[string]]::new()

$nupkgName = "$projectName.$version.nupkg"
$nupkgStaging = Join-Path $stagingDirectory $nupkgName
if (-not (Test-Path -LiteralPath $nupkgStaging)) { throw "NuGet paketi üretilemedi: $nupkgStaging" }

Write-Host '-> Paket doğrulanıyor...'
Test-NuGetPackage $nupkgStaging $projectName $version

$nupkgPath = Join-Path $outputDirectory $nupkgName
Copy-Item -LiteralPath $nupkgStaging -Destination $nupkgPath -Force
$outputs.Add($nupkgPath)

$snupkgName = "$projectName.$version.snupkg"
$snupkgStaging = Join-Path $stagingDirectory $snupkgName
if (Test-Path -LiteralPath $snupkgStaging) {
    $snupkgPath = Join-Path $outputDirectory $snupkgName
    Copy-Item -LiteralPath $snupkgStaging -Destination $snupkgPath -Force
    $outputs.Add($snupkgPath)
}

Remove-SafeDirectory $stagingDirectory

# ─── SHA256 hash ────────────────────────────────────────────────
$hashLines = @(
    foreach ($file in $outputs) {
        $hash = Get-FileHash -LiteralPath $file -Algorithm SHA256
        '{0}  {1}' -f $hash.Hash.ToLowerInvariant(), (Split-Path -Leaf $file)
    }
)
$hashPath = Join-Path $outputDirectory 'SHA256SUMS.txt'
[IO.File]::WriteAllLines($hashPath, [string[]]$hashLines, [Text.UTF8Encoding]::new($false))
$outputs.Add($hashPath)

# ─── Sürümü csproj içine yaz ────────────────────────────────────
if ($version -ne $currentVersion) {
    Set-ProjectVersion $version
    Write-Host "-> $projectName.csproj sürümü güncellendi: $currentVersion -> $version" -ForegroundColor Yellow
}

# ─── Sonuç ──────────────────────────────────────────────────────
Write-Host ''
Write-Host "Tamamlandı: $projectName $version" -ForegroundColor Green
Write-Host "Çıktı: $outputDirectory" -ForegroundColor Cyan
foreach ($item in $outputs) {
    $info = Get-Item -LiteralPath $item
    Write-Host ('  {0} ({1:N1} KB)' -f $item, ($info.Length / 1KB))
}
Write-Host ''
Write-Host 'Yayınlamak için (elle çalıştırın):' -ForegroundColor DarkGray
Write-Host "  dotnet nuget push `"$nupkgPath`" --source https://api.nuget.org/v3/index.json --api-key <KEY>" -ForegroundColor DarkGray
