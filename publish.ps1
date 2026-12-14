# Builds a single self-contained Keelson.exe for 64-bit Windows.
# Run this on Windows from the repository root: .\publish.ps1
# Requires the .NET 8 SDK and a reachable nuget.org (or a feed that mirrors it).
#Requires -Version 5.1
$ErrorActionPreference = 'Stop'

$RepoRoot = $PSScriptRoot
$Project = Join-Path $RepoRoot 'src\Keelson.App\Keelson.App.csproj'
$Exe = Join-Path $RepoRoot 'src\Keelson.App\bin\Release\net8.0-windows\win-x64\publish\Keelson.exe'
$NuGetIndex = 'https://api.nuget.org/v3/index.json'

function Write-Failure {
    param([string]$Message)
    Write-Host ''
    Write-Host $Message -ForegroundColor Red
    exit 1
}

function Invoke-DotNet {
    param(
        [Parameter(Mandatory = $true)]
        [string[]]$Arguments
    )

    Write-Host ''
    Write-Host "dotnet $($Arguments -join ' ')"
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        Write-Failure @"
dotnet failed with exit code $LASTEXITCODE.
Keelson.exe was not published. If an older file is still at the path below, it is not from this run:
$Exe
"@
    }
}

function Test-DotNet8Sdk {
    $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $dotnet) {
        Write-Failure @"
The .NET SDK is not installed, or dotnet is not on PATH.

Install the .NET 8 SDK (the same major version this repo targets):
https://dotnet.microsoft.com/download/dotnet/8.0

Close this window, open a new PowerShell window, and run .\publish.ps1 again.
"@
    }

    Write-Host "Using dotnet at $($dotnet.Source)"
    $sdkRaw = & dotnet --list-sdks 2>&1
    $sdkCode = $LASTEXITCODE
    $sdkOutput = ($sdkRaw | Out-String)
    if ($sdkCode -ne 0) {
        Write-Failure "dotnet --list-sdks failed. Reinstall the .NET 8 SDK and try again.`n$sdkOutput"
    }

    $sdkLines = @($sdkOutput -split "`r?`n" | Where-Object { $_.Trim() })
    $net8 = @($sdkLines | Where-Object { $_ -match '^\s*8\.' })
    if ($net8.Count -eq 0) {
        Write-Failure @"
No .NET 8 SDK is installed. Keelson targets net8.0. A .NET 9 or newer SDK does not, by itself, contain the .NET 8 targeting pack this repo needs.

Installed SDKs:
$($sdkLines -join [Environment]::NewLine)

Install the .NET 8 SDK:
https://dotnet.microsoft.com/download/dotnet/8.0
"@
    }

    Push-Location $RepoRoot
    try {
        $resolvedRaw = & dotnet --version 2>&1
        $resolvedCode = $LASTEXITCODE
        $resolved = ($resolvedRaw | Out-String)
        if ($resolvedCode -ne 0) {
            Write-Failure @"
This folder's global.json did not select a usable SDK.

$resolved

Install the .NET 8 SDK. global.json asks for 8.0.100 or a later 8.0.x SDK.
"@
        }
    }
    finally {
        Pop-Location
    }

    Write-Host "Selected .NET SDK $($resolved.Trim())"
}

function Test-NuGetOrg {
    $sourceRaw = & dotnet nuget list source 2>&1
    $sourceCode = $LASTEXITCODE
    $sourceOutput = ($sourceRaw | Out-String)
    if ($sourceCode -ne 0) {
        Write-Failure "Could not list NuGet sources.`n$sourceOutput"
    }

    Write-Host ''
    Write-Host 'NuGet sources:'
    Write-Host $sourceOutput.Trim()

    $nugetEnabled = $false
    $nugetDisabled = $false
    $otherHttps = $false
    foreach ($block in ($sourceOutput -split '(?m)(?=^\s*\d+\.)')) {
        $isOfficial = $block -match 'api\.nuget\.org' -or $block -match '(?m)^\s*\d+\.\s+nuget\.org\s+\['
        if ($isOfficial) {
            if ($block -match '\[Enabled\]') { $nugetEnabled = $true }
            elseif ($block -match '\[Disabled\]') { $nugetDisabled = $true }
            continue
        }

        if ($block -match '\[Enabled\]' -and $block -match 'https?://') {
            $otherHttps = $true
        }
    }

    if (-not $nugetEnabled -and -not $otherHttps) {
        $disabledHint = ''
        if ($nugetDisabled) {
            $disabledHint = @"

nuget.org is listed but disabled. Enable it:

    dotnet nuget enable source nuget.org

"@
        }
        Write-Failure @"
No enabled NuGet source can supply packages. Publish downloads System.Management and the self-contained .NET runtime packs. The Visual Studio offline package folder does not contain those runtime packs.
$disabledHint
Add the public source, then run .\publish.ps1 again:

    dotnet nuget add source https://api.nuget.org/v3/index.json --name nuget.org

On a work network that blocks nuget.org, ask for an internal feed that mirrors nuget.org and add that instead:

    dotnet nuget add source https://your-feed.example/v3/index.json --name work
"@
    }

    if (-not $nugetEnabled) {
        Write-Host 'nuget.org is not an enabled source. Continuing because another HTTPS NuGet feed is enabled. If restore reports NU1100, that feed does not have the .NET 8 runtime packs.'
        return
    }

    # PowerShell 5.1 defaults to older TLS on some machines. NuGet requires TLS 1.2.
    try {
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    }
    catch {
        # The enum is missing only on very old .NET Framework installs. The request below will report the real failure.
    }

    Write-Host "Checking $NuGetIndex"
    try {
        $response = Invoke-WebRequest -Uri $NuGetIndex -UseBasicParsing -TimeoutSec 20
        if ([int]$response.StatusCode -ne 200) {
            throw "HTTP $($response.StatusCode)"
        }
    }
    catch {
        Write-Failure @"
nuget.org is configured, but this PC could not reach $NuGetIndex
$($_.Exception.Message)

A self-contained publish has to download packages. SDK 8.0.428 asks NuGet for runtime packs version 8.0.34 (Microsoft.NETCore.App.Runtime.win-x64, Microsoft.WindowsDesktop.App.Runtime.win-x64, Microsoft.AspNetCore.App.Runtime.win-x64) and Microsoft.NET.ILLink.Tasks 8.0.34. Keelson does not pin those versions; the SDK does. System.Management 8.0.0 is a normal package reference. NU1100 on all of them means the download failed, not that the version numbers are wrong.

What to try:
  1. Open https://api.nuget.org/v3/index.json in a browser on this same PC.
  2. If the browser also fails, the network or a firewall is blocking NuGet. Ask the network owner to allow api.nuget.org. Package files are then downloaded from the addresses listed in that index.
  3. If a proxy is required, set it for this window and for NuGet, then run .\publish.ps1 again:

       `$env:HTTPS_PROXY = 'http://proxy.example:8080'

     Or put http_proxy in %AppData%\NuGet\NuGet.Config.
  4. If the company provides a NuGet mirror, add it with 'dotnet nuget add source'. If nuget.org is enabled but unreachable, disable it so restore uses the mirror only:

       dotnet nuget disable source nuget.org

     Do not set RuntimeFrameworkVersion in the project to force 8.0.34; that still has to be downloaded.
"@
    }

    Write-Host 'nuget.org answered.'
}

if (-not (Test-Path -LiteralPath $Project)) {
    Write-Failure "Could not find $Project. Run .\publish.ps1 from a copy of the Keelson repository."
}

Test-DotNet8Sdk
Test-NuGetOrg

Invoke-DotNet @(
    'publish', $Project,
    '-c', 'Release',
    '-r', 'win-x64',
    '--self-contained', 'true',
    '-p:PublishSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:EnableCompressionInSingleFile=true',
    '-p:DebugType=embedded',
    '-p:EnableWindowsTargeting=true'
)

if (-not (Test-Path -LiteralPath $Exe)) {
    Write-Failure @"
dotnet publish finished without a failing exit code, but the executable is not at:
$Exe
"@
}

$launcher = Join-Path (Split-Path $Exe) 'Keelson.cmd'
Write-Host ''
Write-Host "Published $Exe"
if (Test-Path -LiteralPath $launcher) {
    Write-Host "Launcher $launcher"
    Write-Host "Run Keelson.cmd instead of Keelson.exe when the folder is on a USB or exFAT drive."
}
exit 0
