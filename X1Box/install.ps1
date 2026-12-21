<#
.SYNOPSIS
  Builds, installs, registers startup, and launches X1Box on any Windows PC.
  Automatically stops and cleans up legacy SonarSwitch process/startup entries.
#>
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Programs\X1Box'),
    [string]$Hotkey = '',
    [switch]$SelfContained,
    [switch]$NoStartup,
    [switch]$NoLaunch
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$ProjectFile = Join-Path $ScriptDir 'X1Box.csproj'
$ExePath = Join-Path $InstallDir 'X1Box.exe'
$ConfigDir = Join-Path $env:LOCALAPPDATA 'X1Box'
$ConfigPath = Join-Path $ConfigDir 'config.json'

if (-not (Test-Path $ProjectFile)) {
    throw "Could not find $ProjectFile"
}

Write-Host "Stopping existing X1Box / legacy SonarSwitch instances..."
Get-Process -Name 'X1Box','SonarSwitch' -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 300

New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null

$scFlag = if ($SelfContained) { 'true' } else { 'false' }
Write-Host "Publishing X1Box (win-x64, self-contained=$scFlag) -> $InstallDir"
dotnet publish $ProjectFile -c Release -r win-x64 --self-contained $scFlag -p:PublishSingleFile=true -o $InstallDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

if (-not [string]::IsNullOrWhiteSpace($Hotkey)) {
    New-Item -ItemType Directory -Path $ConfigDir -Force | Out-Null
    $legacyCfg = Join-Path $env:LOCALAPPDATA 'SonarSwitch\config.json'
    if (-not (Test-Path $ConfigPath) -and (Test-Path $legacyCfg)) {
        Copy-Item $legacyCfg $ConfigPath -Force
    }
    if (Test-Path $ConfigPath) {
        $cfg = Get-Content $ConfigPath -Raw | ConvertFrom-Json
        $cfg.Hotkey = $Hotkey
    } else {
        $cfg = [pscustomobject]@{ Hotkey = $Hotkey }
    }
    $cfg | ConvertTo-Json -Depth 6 | Set-Content -Path $ConfigPath -Encoding UTF8
    Write-Host "Set Hotkey in $ConfigPath -> $Hotkey"
}

$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
# Always clean up legacy SonarSwitch startup entry so both never run together.
Remove-ItemProperty -Path $runKey -Name 'SonarSwitch' -ErrorAction SilentlyContinue

if (-not $NoStartup) {
    Set-ItemProperty -Path $runKey -Name 'X1Box' -Value "`"$ExePath`""
    Write-Host "Registered startup entry: $runKey\X1Box -> `"$ExePath`""
} else {
    Remove-ItemProperty -Path $runKey -Name 'X1Box' -ErrorAction SilentlyContinue
}

if (-not $NoLaunch) {
    # Use Win32_Process.Create so the tray app survives after the shell session exits.
    $res = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{
        CommandLine = "`"$ExePath`""
        CurrentDirectory = $InstallDir
    }
    if ($res.ReturnValue -ne 0) {
        throw "Failed to launch X1Box detached (ReturnValue=$($res.ReturnValue))"
    }
    Start-Sleep -Seconds 2
    $proc = Get-Process -Id $res.ProcessId -ErrorAction SilentlyContinue
    if (-not $proc) {
        throw "X1Box exited immediately; check $ConfigDir\x1box.log"
    }
    Write-Host "X1Box running (PID $($proc.Id)) from $ExePath"
}

Write-Host "Checking status..."
Start-Process -FilePath $ExePath -ArgumentList '--status' -Wait -NoNewWindow
$statusFile = Join-Path $ConfigDir 'last-status.json'
if (Test-Path $statusFile) {
    Get-Content $statusFile
}
