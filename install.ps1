<#
.SYNOPSIS
  Build AI Usage HUD (Native AOT) and install it for the current user.

.DESCRIPTION
  One command, no admin rights needed for the app itself:
    .\install.ps1              build + install + launch
    .\install.ps1 -BuildOnly   build into .\dist\publish, install nothing
    .\install.ps1 -Uninstall   stop the app and remove everything it installed

  What it does, in order:
    1. Finds a .NET 10 SDK, or downloads one into .\.dotnet (repo-local, nothing global).
    2. Checks for the MSVC C++ build tools that Native AOT needs. If missing it offers to
       install them with winget (this part needs admin + several GB); declining falls back to a
       regular self-contained build (works everywhere, but uses noticeably more RAM).
    3. Publishes, stops any running copy, installs to %LOCALAPPDATA%\Programs\AiUsageHud and
       adds a Start Menu shortcut.
  Enable "Launch at startup" from the app's Settings; the app manages that entry itself.
#>
[CmdletBinding()]
param(
  [switch]$BuildOnly,
  [switch]$Uninstall,
  [switch]$NoAot,
  [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Programs\AiUsageHud')
)

$ErrorActionPreference = 'Stop'
$root     = $PSScriptRoot
$project  = Join-Path $root 'src\AiUsageHud.App\AiUsageHud.App.csproj'
$stage    = Join-Path $root 'dist\publish'
$localSdk = Join-Path $root '.dotnet'
$exeName  = 'AiUsageHud.exe'
$startMenu = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\AI Usage HUD.lnk'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

function Step($m) { Write-Host "==> $m" -ForegroundColor Cyan }

function Stop-Hud {
  Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($exeName)) -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -like "$InstallDir*" -or $_.Path -like "$stage*" } |
    ForEach-Object { $_ | Stop-Process -Force; $_.WaitForExit(5000) | Out-Null }
}

# ---------------------------------------------------------------- uninstall
if ($Uninstall) {
  Step 'Uninstalling'
  Stop-Hud
  if (Test-Path $InstallDir) { Remove-Item $InstallDir -Recurse -Force }
  if (Test-Path $startMenu)  { Remove-Item $startMenu -Force }
  Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'AI Usage Bar' -ErrorAction SilentlyContinue
  Write-Host 'Removed. Config/cache under %APPDATA%\ai-usage-hud and %LOCALAPPDATA%\ai-usage-hud were left in place.'
  return
}

# ---------------------------------------------------------------- .NET SDK
function Get-Dotnet {
  $global = Get-Command dotnet -ErrorAction SilentlyContinue
  if ($global) {
    $has10 = & $global.Source --list-sdks 2>$null | Where-Object { $_ -match '^10\.' }
    if ($has10) { return $global.Source }
  }
  $local = Join-Path $localSdk 'dotnet.exe'
  if (-not (Test-Path $local)) {
    Step 'No .NET 10 SDK found - installing one into .\.dotnet (repo-local)'
    New-Item -ItemType Directory -Force $localSdk | Out-Null
    $script = Join-Path $localSdk 'dotnet-install.ps1'
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest 'https://dot.net/v1/dotnet-install.ps1' -OutFile $script -UseBasicParsing
    & $script -Channel 10.0 -InstallDir $localSdk -NoPath
    if ($LASTEXITCODE -ne 0) { throw 'dotnet-install failed' }
  }
  $env:DOTNET_ROOT = $localSdk
  return $local
}

# ---------------------------------------------------------------- MSVC (Native AOT)
function Test-Msvc {
  $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
  if (-not (Test-Path $vswhere)) { return $false }
  $p = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
  return [bool]$p
}

function Install-Msvc {
  if (-not (Get-Command winget -ErrorAction SilentlyContinue)) { return $false }
  $a = Read-Host 'Native AOT needs the MSVC C++ Build Tools (~3-6 GB, asks for admin). Install now with winget? [y/N]'
  if ($a -notmatch '^[yYoO]') { return $false }
  winget install --id Microsoft.VisualStudio.2022.BuildTools --exact --source winget `
    --override '--passive --wait --norestart --add Microsoft.VisualStudio.Component.VC.Tools.x86.x64 --add Microsoft.VisualStudio.Component.Windows11SDK.22621'
  return (Test-Msvc)
}

# The ILC linker step needs vswhere on PATH and the MSVC/Windows SDK environment (LIB, INCLUDE...).
# Load it the same way a "Developer PowerShell for VS" would, for this process only.
function Import-VsEnv {
  $vsInstaller = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
  $env:PATH = "$vsInstaller;$env:PATH"
  $vswhere = Join-Path $vsInstaller 'vswhere.exe'
  $vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
  $bat = Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat'
  if (-not (Test-Path $bat)) { throw "vcvars64.bat not found under $vs" }
  cmd /c "`"$bat`" >nul && set" | ForEach-Object {
    if ($_ -match '^([^=]+)=(.*)$') { Set-Item -Path "env:$($Matches[1])" -Value $Matches[2] }
  }
}

$dotnet = Get-Dotnet
$useAot = -not $NoAot
if ($useAot -and -not (Test-Msvc)) {
  if (-not (Install-Msvc)) {
    Write-Warning 'MSVC build tools unavailable - building a regular self-contained app instead of Native AOT (higher RAM use).'
    $useAot = $false
  }
}

if ($useAot) { Import-VsEnv }

# ---------------------------------------------------------------- publish
Step ("Publishing (" + ($(if ($useAot) { 'Native AOT' } else { 'self-contained, JIT' })) + ')')
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }

$pubArgs = @('publish', $project, '-c', 'Release', '-r', 'win-x64', '-o', $stage, '--nologo', '-v', 'q')
if (-not $useAot) { $pubArgs += @('-p:PublishAot=false', '--self-contained', '-p:PublishTrimmed=false', '-p:PublishSingleFile=false') }
& $dotnet @pubArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)" }
if (-not (Test-Path (Join-Path $stage $exeName))) { throw "$exeName missing from publish output" }

if ($BuildOnly) { Write-Host "Built: $stage"; return }

# ---------------------------------------------------------------- install
Step "Installing to $InstallDir"
Stop-Hud
New-Item -ItemType Directory -Force $InstallDir | Out-Null
Get-ChildItem $InstallDir -Force | Remove-Item -Recurse -Force
Get-ChildItem $stage -File | Where-Object { $_.Extension -ne '.pdb' } | Copy-Item -Destination $InstallDir

$ws = New-Object -ComObject WScript.Shell
$lnk = $ws.CreateShortcut($startMenu)
$lnk.TargetPath = Join-Path $InstallDir $exeName
$lnk.WorkingDirectory = $InstallDir
$lnk.Description = 'AI Usage HUD'
$lnk.Save()

Start-Process (Join-Path $InstallDir $exeName)
Write-Host "Installed and started. Look for the 'ai' icon in the system tray." -ForegroundColor Green
Write-Host 'Tip: Settings > Launch at startup keeps it running after login. Uninstall: .\install.ps1 -Uninstall'
