# Builds the published Wyvern Center into .\dist (the only builds that can be installed for startup or updated).
#
#   .\publish.ps1            # dist\WyvernCenter\  : the folder build (WyvernCenter.exe + runtime + WyvernCenter.manifest)
#   .\publish.ps1 -Legacy    # also dist\legacy\WyvernCenter.exe : the old single-file exe, only for 0.5.x updaters
#
# Why a folder: the .NET runtime files keep Microsoft's own signatures (about 145 of the 146 MB), which Defender trusts
# and skips. Packed into one single-file exe they lose them, so Defender scanned the whole 147 MB as unknown code at
# every start. WyvernCenter.manifest lists every file with its SHA-256; the maintainer's release signature covers it.
# English-only satellite resources: WinForms' translated error strings aren't worth ~150 extra files.
param([switch]$Legacy)
$ErrorActionPreference = 'Stop'
$project = "$PSScriptRoot\src\WyvernCenter\WyvernCenter.csproj"
$out = "$PSScriptRoot\dist\WyvernCenter"
if (Test-Path $out) { Remove-Item -Recurse -Force $out }
dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:DebugType=none `
  -p:SatelliteResourceLanguages=en -o $out
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

# The file list: "<sha256>  <path>" per file, '/' separators, sorted by path (ordinal), LF line ends (see AppManifest.cs).
$root = (Resolve-Path $out).Path.TrimEnd('\') + '\'
$lines = Get-ChildItem $out -Recurse -File | Where-Object { $_.Name -ne 'WyvernCenter.manifest' } | ForEach-Object {
    $rel = $_.FullName.Substring($root.Length).Replace('\', '/')
    [pscustomobject]@{ Path = $rel; Line = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant() + '  ' + $rel }
}
$sorted = [string[]]($lines | ForEach-Object Path)
$byPath = @{}; foreach ($l in $lines) { $byPath[$l.Path] = $l.Line }
[Array]::Sort($sorted, [StringComparer]::Ordinal)
$text = (($sorted | ForEach-Object { $byPath[$_] }) -join "`n") + "`n"
[IO.File]::WriteAllText("$out\WyvernCenter.manifest", $text, (New-Object Text.UTF8Encoding($false)))
"Folder build: $out ($($sorted.Count) files)"

if ($Legacy) {
    # No native self-extraction: extracted DLLs would land in a user-writable temp folder and load elevated.
    # No compression: compressed assemblies are inflated into private memory (~60 MB more RAM).
    dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true `
      -p:IncludeNativeLibrariesForSelfExtract=false -p:DebugType=none -o "$PSScriptRoot\dist\legacy"
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish (legacy single file) failed.' }
}
