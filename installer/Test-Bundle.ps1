# Installs the setup bundle silently, checks that WinFsp and ExtDrive are installed, optionally runs a mount test
# with the installed program, then uninstalls ExtDrive (WinFsp stays, as on users' computers). Needs administrator rights.
# -Action runs one part only (Install, Mount, Uninstall), so CI can give each part a step of its own: if the runner is
# lost, the step that never finished still shows where it happened. -MountMode passes session or manager to the test.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SetupPath,
    [Parameter(Mandatory)][ValidateSet('8', '10')][string]$DotNetMajor,
    [string[]]$MountTests = @(),
    [string]$LogDirectory = 'artifacts/bundle-logs',
    [ValidateSet('All', 'Install', 'Mount', 'Uninstall')][string]$Action = 'All',
    [ValidateSet('both', 'session', 'manager')][string]$MountMode = 'both'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$setup = (Resolve-Path -LiteralPath $SetupPath).Path
New-Item -ItemType Directory -Force -Path $LogDirectory | Out-Null
$logs = (Resolve-Path -LiteralPath $LogDirectory).Path

function Stage([string]$Text) { Write-Host ("{0:HH:mm:ss} {1}" -f (Get-Date), $Text) }

# Waits for a process and prints new lines of its log file meanwhile, so that a hang shows where it happened.
function Wait-WithLog([System.Diagnostics.Process]$Process, [string]$LogFile, [int]$TimeoutSeconds) {
    $shown = 0
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while (-not $Process.WaitForExit(2000)) {
        if (Test-Path $LogFile) {
            $lines = @(Get-Content $LogFile -ErrorAction SilentlyContinue)
            for (; $shown -lt $lines.Count; $shown++) { Write-Host "  | $($lines[$shown])" }
        }
        if ((Get-Date) -gt $deadline) {
            Stage "timeout: killing $($Process.Id)"
            Get-Process | Where-Object { $_.ProcessName -match 'ExtDrive|msiexec|setup' } | Format-Table Id, ProcessName, CPU, Responding -AutoSize | Out-Host
            try { $Process.Kill($true) } catch { }
            return $false
        }
    }
    if (Test-Path $LogFile) {
        $lines = @(Get-Content $LogFile -ErrorAction SilentlyContinue)
        for (; $shown -lt $lines.Count; $shown++) { Write-Host "  | $($lines[$shown])" }
    }
    return $true
}

function Invoke-Setup([string[]]$Arguments, [string]$Log) {
    Stage "setup $($Arguments -join ' ')"
    $p = Start-Process -FilePath $setup -ArgumentList ($Arguments + @('/log', (Join-Path $logs $Log))) -PassThru
    $null = $p.Handle  # keeps the exit code readable later
    # WaitForExit, not -Wait: -Wait also waits for every process the setup starts (services of WinFsp).
    if (-not $p.WaitForExit(600000)) { $p.Kill(); throw "setup $($Arguments -join ' ') did not finish in 10 minutes" }
    Stage "setup finished with $($p.ExitCode)"
    if ($p.ExitCode -notin 0, 3010) { throw "setup $($Arguments -join ' ') failed with exit code $($p.ExitCode)" }
}

$exe = Join-Path ${env:ProgramFiles} "ExtDrive-net$DotNetMajor\ExtDrive.exe"

if ($Action -in 'All', 'Install') {
    Invoke-Setup @('/install', '/quiet', '/norestart') 'install.log'
    $winfsp = (Get-ItemProperty -Path 'HKLM:\SOFTWARE\WOW6432Node\WinFsp' -Name InstallDir -ErrorAction Stop).InstallDir
    if (-not (Test-Path (Join-Path $winfsp 'bin\winfsp-x64.dll'))) { throw "WinFsp is not installed ($winfsp)" }
    "WinFsp: $winfsp"
    if (-not (Test-Path $exe)) { throw "ExtDrive is not installed: $exe" }
    "ExtDrive: $exe"
}

if ($Action -in 'All', 'Mount') {
    if (-not (Test-Path $exe)) { throw "ExtDrive is not installed: $exe" }
    $data = Join-Path $env:LOCALAPPDATA 'ExtDrive'
    foreach ($server in $MountTests) {
        Stage "Mount test ($MountMode): $server"
        $log = Join-Path $data 'mount-test.log'
        Remove-Item $log -ErrorAction SilentlyContinue
        $p = Start-Process -FilePath $exe -ArgumentList @('--mount-test', $server, $MountMode) -PassThru
        $null = $p.Handle
        if (-not (Wait-WithLog $p $log 300)) {
            Copy-Item $log (Join-Path $logs "mount-test-$MountMode-timeout.log") -ErrorAction SilentlyContinue
            throw "The mount test of $server did not finish in 5 minutes"
        }
        Stage "mount test exited with $($p.ExitCode)"
        Copy-Item $log (Join-Path $logs ("mount-test-$MountMode-" + ($server -replace '[^\w]+', '_') + ".log")) -ErrorAction SilentlyContinue
        if ($p.ExitCode -ne 0) {
            Get-Content (Join-Path $data 'error.log') -ErrorAction SilentlyContinue
            throw "Mount test of $server failed with exit code $($p.ExitCode)"
        }
    }
}

if ($Action -in 'All', 'Uninstall') {
    Invoke-Setup @('/uninstall', '/quiet', '/norestart') 'uninstall.log'
    if (Test-Path $exe) { throw "ExtDrive is still installed after uninstall: $exe" }
    "Uninstalled; WinFsp kept."
}
