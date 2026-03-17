param(
    [string]$WowPath = "",
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release",
    [switch]$FreshStart
)

$ErrorActionPreference = "Stop"

function Ensure-Admin {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    $isAdmin = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

    if (-not $isAdmin) {
        $scriptPath = $MyInvocation.MyCommand.Path
        $args = @("-ExecutionPolicy", "Bypass", "-File", ('"' + $scriptPath + '"'))

        if ($WowPath) {
            $args += @("-WowPath", ('"' + $WowPath + '"'))
        }
        if ($Configuration) {
            $args += @("-Configuration", $Configuration)
        }
        if ($FreshStart) {
            $args += "-FreshStart"
        }

        Start-Process -FilePath "powershell.exe" -ArgumentList $args -Verb RunAs | Out-Null
        exit 0
    }
}

Ensure-Admin

$repoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$botFolder = Join-Path $repoRoot "Bot"

if ($Configuration -eq "Release") {
    $botFolder = Join-Path $botFolder "Release"
}

$bootstrapperExe = Join-Path $botFolder "Bootstrapper.exe"
$settingsPath = Join-Path $botFolder "bootstrapperSettings.json"

if (-not (Test-Path $bootstrapperExe)) {
    throw "Bootstrapper.exe not found: $bootstrapperExe"
}

if (-not $WowPath) {
    if (Test-Path $settingsPath) {
        $settings = Get-Content $settingsPath -Raw | ConvertFrom-Json
        $WowPath = $settings.PathToWoW
    }
}

if (-not $WowPath) {
    throw "WoW path is empty. Pass -WowPath or set Bot\\bootstrapperSettings.json"
}

if (-not (Test-Path $WowPath)) {
    throw "WoW.exe not found: $WowPath"
}

$settingsObject = [PSCustomObject]@{
    PathToWoW = $WowPath
}
$settingsObject | ConvertTo-Json | Set-Content -Path $settingsPath -Encoding UTF8

if ($FreshStart) {
    Get-Process -Name WoW -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Seconds 1
}

Set-Location $botFolder
& $bootstrapperExe

Start-Sleep -Seconds 2
$wow = Get-Process -Name WoW -ErrorAction SilentlyContinue | Sort-Object StartTime -Descending | Select-Object -First 1

if ($wow) {
    Write-Host "OK: $Configuration build launched. WoW running (PID $($wow.Id)). Bootstrapper executed from: $botFolder"
}
else {
    Write-Host "WARN: WoW process not found after launch."
}
