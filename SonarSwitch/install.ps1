<#
.SYNOPSIS
  Builds, installs, registers startup, and launches SonarSwitch on any Windows PC.
#>
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Programs\SonarSwitch'),
    [string]$Hotkey = '',
    [switch]$SelfContained,
    [switch]$NoStartup,
    [switch]$NoLaunch
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$ProjectFile = Join-Path $ScriptDir 'SonarSwitch.csproj'
$ExePath = Join-Path $InstallDir 'SonarSwitch.exe'
$ConfigDir = Join-Path $env:LOCALAPPDATA 'SonarSwitch'
$ConfigPath = Join-Path $ConfigDir 'config.json'

if (-not (Test-Path $ProjectFile)) {
    throw "Could not find $ProjectFile"
}

Write-Host "Stopping existing SonarSwitch instances..."
Get-Process -Name 'SonarSwitch' -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 300

New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null

$scFlag = if ($SelfContained) { 'true' } else { 'false' }
Write-Host "Publishing SonarSwitch (win-x64, self-contained=$scFlag) -> $InstallDir"
dotnet publish $ProjectFile -c Release -r win-x64 --self-contained $scFlag -p:PublishSingleFile=true -o $InstallDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

if (-not [string]::IsNullOrWhiteSpace($Hotkey)) {
    New-Item -ItemType Directory -Path $ConfigDir -Force | Out-Null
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
if (-not $NoStartup) {
    Set-ItemProperty -Path $runKey -Name 'SonarSwitch' -Value "`"$ExePath`""
    Write-Host "Registered startup entry: $runKey\SonarSwitch -> `"$ExePath`""
} else {
    Remove-ItemProperty -Path $runKey -Name 'SonarSwitch' -ErrorAction SilentlyContinue
}

if (-not $NoLaunch) {
    # Use Win32_Process.Create so the tray app survives after the shell session exits.
    $res = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{
        CommandLine = "`"$ExePath`""
        CurrentDirectory = $InstallDir
    }
    if ($res.ReturnValue -ne 0) {
        throw "Failed to launch SonarSwitch detached (ReturnValue=$($res.ReturnValue))"
    }
    Start-Sleep -Seconds 2
    $proc = Get-Process -Id $res.ProcessId -ErrorAction SilentlyContinue
    if (-not $proc) {
        throw "SonarSwitch exited immediately; check $ConfigDir\sonarswitch.log"
    }
    Write-Host "SonarSwitch running (PID $($proc.Id)) from $ExePath"
}

Write-Host "Checking status..."
Start-Process -FilePath $ExePath -ArgumentList '--status' -Wait -NoNewWindow
$statusFile = Join-Path $ConfigDir 'last-status.json'
if (Test-Path $statusFile) {
    Get-Content $statusFile
}
