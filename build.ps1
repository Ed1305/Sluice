<#
    Builds Sluice and stages an installer payload.

    Usage (Windows PowerShell 5 or PowerShell 7)
      powershell -ExecutionPolicy Bypass -File .\build.ps1        # test + publish to dist\app
      powershell -ExecutionPolicy Bypass -File .\build.ps1 -Run   # ...and start Sluice
      powershell -ExecutionPolicy Bypass -File .\build.ps1 -Installer   # also compile the installer
      powershell -ExecutionPolicy Bypass -File .\build.ps1 -FrameworkDependent   # needs the .NET 10 Desktop Runtime

    dist\app ends up with the app, the bridge and the browser extension (dist\app\extension),
    which is where Options -> Connect browsers and "Load unpacked" expect to find them.

    Keep this file plain ASCII: Windows PowerShell 5 reads a script without a BOM as ANSI, so
    a UTF-8 dash or ellipsis turns into stray quote characters and the script fails to parse.

    Self-contained by default: a download manager someone tries once should not first make
    them install a runtime.
#>
[CmdletBinding()]
param(
    [switch]$Installer,
    [switch]$Run,
    [switch]$FrameworkDependent,
    [switch]$SkipTests,
    [switch]$Sign,
    [string]$CertPath,
    [string]$CertPassword,
    [string]$Thumbprint,
    [string]$TimestampUrl = 'http://timestamp.digicert.com',
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

function Find-SignTool {
    $candidates = Get-ChildItem -Path "${env:ProgramFiles(x86)}\Windows Kits\10\bin" `
        -Filter signtool.exe -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\x64\\' } |
        Sort-Object FullName -Descending
    if ($candidates) { return $candidates[0].FullName }
    $onPath = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($onPath) { return $onPath.Source }
    return $null
}

function Invoke-Sign {
    param([string[]]$Files)

    if (-not $Sign) { return }
    if (-not $Files -or $Files.Count -eq 0) { return }

    $signtool = Find-SignTool
    if (-not $signtool) {
        throw "signtool.exe not found. Install the Windows SDK, or drop -Sign."
    }

    # A timestamp is what keeps a signature valid after the certificate expires. Without
    # one, every signed binary goes bad the day the certificate does.
    # Not $args: that is PowerShell's automatic variable for unbound arguments.
    $signArgs = @('sign', '/fd', 'SHA256', '/td', 'SHA256', '/tr', $TimestampUrl)

    if ($Thumbprint)      { $signArgs += @('/sha1', $Thumbprint) }
    elseif ($CertPath)    {
        $signArgs += @('/f', $CertPath)
        if ($CertPassword) { $signArgs += @('/p', $CertPassword) }
    }
    else { throw "Pass -CertPath (with -CertPassword) or -Thumbprint when using -Sign." }

    foreach ($file in $Files) {
        & $signtool @signArgs $file
        if ($LASTEXITCODE -ne 0) { throw "Signing failed for $file" }
    }
    Write-Host "      signed $($Files.Count) file(s)" -ForegroundColor DarkGray
}
function Stop-StagedSluice {
    param([string]$Folder)

    # A running copy of Sluice (or its browser bridge) started from the staging folder keeps
    # its DLLs locked, and the clean step below then fails with "access denied". Only copies
    # running from that folder are stopped; an installed Sluice elsewhere is left alone.
    if (-not (Test-Path $Folder)) { return }
    $prefix = (Resolve-Path $Folder).Path.TrimEnd('\') + '\'

    $running = @(Get-Process -Name 'Sluice.App', 'Sluice.Bridge' -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and $_.Path.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase) })

    foreach ($proc in $running) {
        Write-Host "      closing $($proc.ProcessName) (pid $($proc.Id)) so its files can be replaced" `
            -ForegroundColor DarkGray
        # Sluice closes to the tray rather than exiting, so a polite close would not free the
        # files. Interrupted downloads come back as Paused on the next start.
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        try { $proc.WaitForExit(5000) | Out-Null } catch { }
    }
}

$dist = Join-Path $root 'dist'
$payload = Join-Path $dist 'app'

Write-Host "Sluice build" -ForegroundColor Cyan

if (-not $SkipTests) {
    Write-Host "`n[1/4] Engine tests" -ForegroundColor Cyan
    dotnet run --project (Join-Path $root 'tests\Sluice.Engine.Tests') -c $Configuration
    if ($LASTEXITCODE -ne 0) { throw "Tests failed - not publishing a build that does not pass." }
}
else {
    Write-Host "`n[1/4] Tests skipped" -ForegroundColor Yellow
}

Write-Host "`n[2/4] Cleaning $payload" -ForegroundColor Cyan
Stop-StagedSluice -Folder $payload
if (Test-Path $payload) {
    try {
        Remove-Item $payload -Recurse -Force -ErrorAction Stop
    }
    catch {
        throw ("Could not clear $payload because a file in it is still in use ($($_.Exception.Message)) " +
            "Close anything running from that folder, such as Sluice or a window open there, and run the script again.")
    }
}
New-Item -ItemType Directory -Path $payload -Force | Out-Null

$selfContained = -not $FrameworkDependent
$common = @(
    '-c', $Configuration,
    '-r', 'win-x64',
    "--self-contained=$($selfContained.ToString().ToLower())",
    '-o', $payload,
    '-p:DebugType=none',
    '-p:SatelliteResourceLanguages=en'
)

Write-Host "`n[3/4] Publishing (self-contained: $selfContained)" -ForegroundColor Cyan
dotnet publish (Join-Path $root 'src\Sluice.App\Sluice.App.csproj') @common
if ($LASTEXITCODE -ne 0) { throw 'Publish failed for Sluice.App' }

dotnet publish (Join-Path $root 'src\Sluice.Bridge\Sluice.Bridge.csproj') @common
if ($LASTEXITCODE -ne 0) { throw 'Publish failed for Sluice.Bridge' }

Copy-Item (Join-Path $root 'src\Sluice.App\Assets\sluice.ico') $payload -Force

# The browser extension sits next to the app, as the installer lays it out. The host manifest
# and the ID file are left out: the app writes its own manifest for this folder.
$extensionOut = Join-Path $payload 'extension'
Copy-Item (Join-Path $root 'src\Sluice.Extension') $extensionOut -Recurse -Force
Remove-Item (Join-Path $extensionOut 'com.sluice.bridge.json'), (Join-Path $extensionOut 'EXTENSION_ID') `
    -ErrorAction SilentlyContinue

$size = (Get-ChildItem $payload -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
Write-Host ("      payload: {0:N1} MB" -f $size) -ForegroundColor DarkGray

if ($Sign) {
    Write-Host "      signing binaries..." -ForegroundColor DarkGray
    Invoke-Sign -Files (Get-ChildItem $payload -Recurse -Include *.exe, *.dll |
        Where-Object { $_.Name -like 'Sluice*' } | Select-Object -ExpandProperty FullName)
}

if ($Installer) {
    Write-Host "`n[4/4] Installer" -ForegroundColor Cyan
    $iscc = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
    ) | Where-Object { Test-Path $_ } | Select-Object -First 1

    if (-not $iscc) {
        Write-Warning 'Inno Setup 6 not found. Install it from https://jrsoftware.org/isdl.php'
    }
    else {
        & $iscc (Join-Path $root 'setup\sluice.iss')
        if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed' }

        if ($Sign) {
            Invoke-Sign -Files (Get-ChildItem $dist -Filter 'Sluice-Setup-*.exe' |
                Select-Object -ExpandProperty FullName)
        }
        Write-Host "      installer in $dist" -ForegroundColor DarkGray
    }
}
else {
    Write-Host "`n[4/4] Installer skipped (pass -Installer)" -ForegroundColor Yellow
}

Write-Host "`nDone. Run $payload\Sluice.App.exe" -ForegroundColor Green
Write-Host "Browser extension: $extensionOut (Load unpacked)" -ForegroundColor Green
Write-Host "Start Sluice once after each build: it checks the browser link to its bridge and repairs it." `
    -ForegroundColor Green
if (-not $Sign) {
    Write-Host "Not signed - SmartScreen will warn on another machine. See docs/SIGNING.md." `
        -ForegroundColor Yellow
}

if ($Run) {
    Start-Process (Join-Path $payload 'Sluice.App.exe')
}
