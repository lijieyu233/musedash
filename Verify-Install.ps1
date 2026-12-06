param(
    [string]$GameRoot = 'F:\SteamLibrary\steamapps\common\Muse Dash'
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$checks = [Collections.Generic.List[object]]::new()
$localHashes = @{}
$localManifest = Join-Path $PSScriptRoot 'verification\local-mods.json'
if (Test-Path -LiteralPath $localManifest) {
    foreach ($mod in (Get-Content -LiteralPath $localManifest -Raw | ConvertFrom-Json).Mods) {
        $localHashes[$mod.RelativePath.Replace('/', '\')] = $mod.SHA256
    }
}
$runtimeRoot = Join-Path $GameRoot 'MelonLoader\Dependencies\dotnet'
$packages = @(
    @{ Zip = 'MelonLoader-0.7.3-x64.zip'; Destination = $GameRoot },
    @{ Zip = 'BetterSort-v0.6.36.zip'; Destination = (Join-Path $GameRoot 'Mods') },
    @{ Zip = 'dotnet-runtime-6.0.36-win-x64.zip'; Destination = $runtimeRoot },
    @{ Zip = 'windowsdesktop-runtime-6.0.36-win-x64.zip'; Destination = $runtimeRoot }
)

foreach ($package in $packages) {
    $archivePath = Join-Path $PSScriptRoot ('packages\' + $package.Zip)
    $archive = [IO.Compression.ZipFile]::OpenRead($archivePath)
    $checkedFiles = 0
    try {
        foreach ($entry in $archive.Entries) {
            if (-not $entry.Name) { continue }
            $target = Join-Path $package.Destination $entry.FullName
            if (-not (Test-Path -LiteralPath $target -PathType Leaf)) {
                throw "Missing installed file: $target"
            }
            $inputStream = $entry.Open()
            $sha = [Security.Cryptography.SHA256]::Create()
            try {
                $expected = [BitConverter]::ToString($sha.ComputeHash($inputStream)).Replace('-', '')
            }
            finally {
                $inputStream.Dispose()
                $sha.Dispose()
            }
            $relativePath = $target.Substring($GameRoot.Length + 1).Replace('/', '\')
            if ($localHashes.ContainsKey($relativePath)) { $expected = $localHashes[$relativePath] }
            $actual = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
            if ($expected -ne $actual) { throw "Installed file mismatch: $target" }
            $checkedFiles++
        }
    }
    finally { $archive.Dispose() }
    $checks.Add([pscustomobject]@{
        Package = $package.Zip
        CheckedFiles = $checkedFiles
        Result = 'PASS'
    })
}

foreach ($relativePath in $localHashes.Keys) {
    $actual = (Get-FileHash -LiteralPath (Join-Path $GameRoot $relativePath) -Algorithm SHA256).Hash
    if ($actual -ne $localHashes[$relativePath]) { throw "Local mod hash mismatch: $relativePath" }
}
$checks.Add([pscustomobject]@{ Package = 'Local mod builds'; CheckedFiles = $localHashes.Count; Result = 'PASS' })

$baselinePath = Join-Path $PSScriptRoot 'verification\before-install-files.json'
$baseline = Get-Content -LiteralPath $baselinePath -Raw | ConvertFrom-Json
foreach ($original in $baseline) {
    $current = Get-Item -LiteralPath (Join-Path $GameRoot $original.Path)
    $beforeTime = [datetime]$original.LastWriteTimeUtc
    if ($current.Length -ne $original.Length -or
        $current.LastWriteTimeUtc.Ticks -ne $beforeTime.ToUniversalTime().Ticks) {
        throw "Original game file size/time changed: $($original.Path)"
    }
}

$config = Get-Content -LiteralPath (Join-Path $GameRoot 'UserData\BetterSort.cfg') -Raw
$mode = [regex]::Match($config, 'SortMode\s*=\s*"([^"\r\n]+)"').Groups[1].Value
$direction = [regex]::Match($config, 'SortAscending\s*=\s*(true|false)').Groups[1].Value
if ($mode -notin @('Default','Achievement','Score','Mdb50','Moeb50','MdScore','MoeScore','PackDate','FirstLetter','Bpm') -or -not $direction) {
    throw 'Invalid sort configuration'
}

$result = [pscustomobject]@{
    Date = '2026-11-04'
    Packages = $checks
    OriginalFilesChecked = $baseline.Count
    OriginalFileSizeAndTime = 'PASS'
    SortConfig = "$mode / ascending=$direction"
    RuntimeVerification = 'See runtime-checks.json and practice-status.json; loading alone does not verify practice looping'
}
$result | ConvertTo-Json -Depth 6 |
    Set-Content -LiteralPath (Join-Path $PSScriptRoot 'verification\static-checks.json') -Encoding UTF8
$result | ConvertTo-Json -Depth 6
