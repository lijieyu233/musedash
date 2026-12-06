param(
    [string]$GameRoot = 'F:\SteamLibrary\steamapps\common\Muse Dash',
    [string]$DotnetPath = 'D:\document\code\my_project\game\mio\MioBossAnchor\work\tools\dotnet\dotnet.exe',
    [switch]$SkipTests
)
$ErrorActionPreference = 'Stop'
$workspace = Split-Path $PSScriptRoot -Parent
$env:TEMP = Join-Path $workspace 'work\temp'
$env:TMP = $env:TEMP
$env:NUGET_HTTP_CACHE_PATH = Join-Path $workspace 'work\nuget-http'
$env:NUGET_PACKAGES = Join-Path $workspace 'work\nuget-packages'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
& $DotnetPath build (Join-Path $PSScriptRoot 'SegmentPractice.csproj') -c Release --nologo -p:GameRoot="$GameRoot" --source 'https://api.nuget.org/v3/index.json'
if ($LASTEXITCODE -ne 0) { throw 'SegmentPractice build failed' }
if (!$SkipTests) {
    & $DotnetPath run --project (Join-Path $workspace 'SegmentPractice.Tests\SegmentPractice.Tests.csproj') -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw 'SegmentPractice model checks failed' }
}
else { Write-Host 'Tests skipped; build only.' }
$dist = Join-Path $PSScriptRoot 'dist'
New-Item -ItemType Directory -Path $dist -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'bin\Release\net6.0\SegmentPractice.dll') -Destination $dist -Force
Get-FileHash -LiteralPath (Join-Path $dist 'SegmentPractice.dll') -Algorithm SHA256
