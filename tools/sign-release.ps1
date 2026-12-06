# Signs a GitHub release of Wyvern Center so the in-app updater will offer it (see UpdateSignature.cs).
#
#   .\tools\sign-release.ps1 v0.6.0
#
# Run it on the maintainer's PC after the Release workflow has finished. For each of the release's two zips it checks the
# build attestation (built by this repository's workflow from this tag, at the commit this clone has for it), looks at
# the files itself (it never trusts the .sha256 files for what it signs), signs, and uploads the signature:
#   - WyvernCenter-x.y.z-folder.zip -> WyvernCenter.manifest.sig: "tag + SHA-256 of the file list", after checking every
#     file in the zip is listed with the right hash and nothing else is in it (what 0.6+ installs);
#   - WyvernCenter-x.y.z.zip (the old single exe) -> WyvernCenter.exe.sig: "tag + exe hash" (only 0.5.x copies use it).
#
# The private key lives only in %APPDATA%\Noptic\wyvern-release-key.dpapi, encrypted to this Windows account (DPAPI). It is
# never committed or uploaded. If it is lost, make a new key, add its public half to UpdateSignature.ReleaseKeys and ship
# that build by hand once (older copies keep trusting only the old key).
param([Parameter(Mandatory = $true)][ValidatePattern('^v\d+\.\d+\.\d+$')][string]$Tag)

$ErrorActionPreference = 'Stop'
# Exactly "v" and ASCII digits (the parameter check above is case-insensitive and accepts other scripts' digits).
if ($Tag -cnotmatch '^v[0-9]{1,4}\.[0-9]{1,4}\.[0-9]{1,4}$') { throw "Not a release tag: $Tag" }
Add-Type -AssemblyName System.Security
Add-Type -AssemblyName System.IO.Compression.FileSystem
$repo = 'redoninho/WyvernCenter'
$keyFile = Join-Path $env:APPDATA 'Noptic\wyvern-release-key.dpapi'
if (-not (Test-Path $keyFile)) { throw "Release key not found: $keyFile" }

function Get-Sha([byte[]]$bytes) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { ([BitConverter]::ToString($sha.ComputeHash($bytes)) -replace '-', '').ToLowerInvariant() } finally { $sha.Dispose() }
}

function Get-EntrySha($entry) {
    $sha = [Security.Cryptography.SHA256]::Create()
    $s = $entry.Open()
    try { ([BitConverter]::ToString($sha.ComputeHash($s)) -replace '-', '').ToLowerInvariant() } finally { $s.Dispose(); $sha.Dispose() }
}

function Assert-Version($exe, $version) {
    $info = (Get-Item $exe).VersionInfo
    if ("$($info.FileMajorPart).$($info.FileMinorPart).$($info.FileBuildPart)" -ne $version) { throw "The exe is version $($info.FileVersion), not $version." }
}

# Signs $text's bytes (r||s, 64 bytes, base64) with the release key.
function New-Signature([string]$text) {
    $digest = [Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::ASCII.GetBytes($text))
    $blob = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($keyFile),
        [Text.Encoding]::ASCII.GetBytes('WyvernCenter release key'), 'CurrentUser')
    $key = [Security.Cryptography.CngKey]::Import($blob, [Security.Cryptography.CngKeyBlobFormat]::Pkcs8PrivateBlob)
    [Array]::Clear($blob, 0, $blob.Length)
    $ecdsa = New-Object Security.Cryptography.ECDsaCng($key)
    try {
        $sig = $ecdsa.SignHash($digest)
        if ($sig.Length -ne 64 -or -not $ecdsa.VerifyHash($digest, $sig)) { throw 'Signing failed.' }
        [Convert]::ToBase64String($sig)
    } finally { $ecdsa.Dispose(); $key.Dispose() }
}

$work = Join-Path ([IO.Path]::GetTempPath()) ("wyvern-sign-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $work | Out-Null
try {
    $version = $Tag.TrimStart('v')
    $folderName = "WyvernCenter-$version-folder.zip"
    $legacyName = "WyvernCenter-$version.zip"
    foreach ($n in @($folderName, $legacyName)) {
        gh release download $Tag -R $repo -p $n -D $work
        if ($LASTEXITCODE -ne 0) { throw "Couldn't download $n from release $Tag." }
    }

    # Sign only what release.yml built from this tag at the commit THIS clone has for it (the code you reviewed), never
    # just "anything attested by the repo": a tag moved or pushed by someone else fails here.
    $commit = (git -C $PSScriptRoot rev-parse "$Tag^{commit}" 2>$null)
    if ($LASTEXITCODE -ne 0 -or -not $commit) { throw "Tag $Tag isn't in this clone; fetch and review it first." }
    $remote = (git -C $PSScriptRoot ls-remote origin "refs/tags/$Tag^{}" "refs/tags/$Tag") | ForEach-Object { ($_ -split "`t")[0] }
    if ($remote -notcontains $commit) { throw "GitHub's $Tag doesn't point at your local $Tag ($commit); not signing." }
    foreach ($n in @($folderName, $legacyName)) {
        gh attestation verify (Join-Path $work $n) -R $repo --signer-workflow "github.com/$repo/.github/workflows/release.yml" `
            --source-ref "refs/tags/$Tag" --source-digest $commit | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "$n wasn't built by release.yml from $Tag at $commit; not signing it." }
    }

    # ---- The folder build: every file listed, every hash right, nothing extra; then sign the list -------------------
    $archive = [IO.Compression.ZipFile]::OpenRead((Join-Path $work $folderName))
    try {
        $manifestEntry = $archive.GetEntry('WyvernCenter.manifest')
        if (-not $manifestEntry) { throw 'The folder zip has no WyvernCenter.manifest.' }
        $ms = New-Object IO.MemoryStream
        $s = $manifestEntry.Open(); try { $s.CopyTo($ms) } finally { $s.Dispose() }
        $manifestBytes = $ms.ToArray()
        $listed = @{}
        foreach ($line in ([Text.Encoding]::UTF8.GetString($manifestBytes) -split "`n")) {
            if ($line -eq '') { continue }
            if ($line -cnotmatch '^([0-9a-f]{64})  (\S(?:.*\S)?)$') { throw "Odd line in the file list: $line" }
            if ($Matches[2] -match '(^|/)\.\.?(/|$)|^/|:|\\') { throw "Unsafe path in the file list: $($Matches[2])" }
            if ($listed.ContainsKey($Matches[2])) { throw "Listed twice: $($Matches[2])" }
            $listed[$Matches[2]] = $Matches[1]
        }
        if (-not $listed.ContainsKey('WyvernCenter.exe')) { throw 'The file list has no WyvernCenter.exe.' }
        $all = @($archive.Entries | Where-Object { -not ($_.FullName.EndsWith('/') -and $_.Length -eq 0) })
        $seen = @{}   # case-insensitive, like Windows: each name once (a duplicate could stand in for a missing file)
        foreach ($e in $all) { if ($seen.ContainsKey($e.FullName)) { throw "The zip holds $($e.FullName) twice." }; $seen[$e.FullName] = $true }
        $files = @($all | Where-Object { $_.FullName -ne 'WyvernCenter.manifest' })
        if ($files.Count -ne $listed.Count) { throw "The zip holds $($files.Count) files but the list names $($listed.Count)." }
        foreach ($e in $files) {
            if (-not $listed.ContainsKey($e.FullName)) { throw "Not in the file list: $($e.FullName)" }
            if ((Get-EntrySha $e) -cne $listed[$e.FullName]) { throw "$($e.FullName) doesn't match the file list." }
            # The exact spelling too (the hashtable finds names whatever their case; the app compares them exactly).
            if (@($listed.Keys | Where-Object { $_ -ceq $e.FullName }).Count -ne 1) { throw "$($e.FullName) is spelled differently in the file list." }
        }
        foreach ($p in $listed.Keys) { if (-not $seen.ContainsKey($p)) { throw "The zip is missing $p." } }
        $exe = Join-Path $work 'folder-WyvernCenter.exe'
        [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry('WyvernCenter.exe'), $exe)
        Assert-Version $exe $version
    } finally { $archive.Dispose() }
    $manifestHash = Get-Sha $manifestBytes
    # Same bytes as AppManifest.SignedMessage.
    $folderSig = New-Signature "WyvernCenter folder release`n$Tag`n$manifestHash`n"

    # ---- The old single exe (0.5.x updaters) ------------------------------------------------------------------------
    $archive = [IO.Compression.ZipFile]::OpenRead((Join-Path $work $legacyName))
    try {
        if ($archive.Entries.Count -ne 1 -or $archive.Entries[0].FullName -cne 'WyvernCenter.exe') { throw 'The single-exe zip should hold only WyvernCenter.exe.' }
        $legacyExe = Join-Path $work 'WyvernCenter.exe'
        [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.Entries[0], $legacyExe)
    } finally { $archive.Dispose() }
    Assert-Version $legacyExe $version
    $exeHash = (Get-FileHash $legacyExe -Algorithm SHA256).Hash.ToLowerInvariant()
    # Same bytes as UpdateSignature.Message.
    $legacySig = New-Signature "WyvernCenter release`n$Tag`n$exeHash`n"

    $folderSigFile = Join-Path $work 'WyvernCenter.manifest.sig'
    $legacySigFile = Join-Path $work 'WyvernCenter.exe.sig'
    [IO.File]::WriteAllText($folderSigFile, $folderSig, [Text.Encoding]::ASCII)
    [IO.File]::WriteAllText($legacySigFile, $legacySig, [Text.Encoding]::ASCII)
    gh release upload $Tag $folderSigFile $legacySigFile -R $repo --clobber
    if ($LASTEXITCODE -ne 0) { throw 'Upload failed.' }
    "Signed ${Tag}: file list sha256 $manifestHash ($($listed.Count) files), single exe sha256 $exeHash. The updater will offer it from the next check."
} finally {
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
