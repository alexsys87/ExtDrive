# Installs the setup bundle silently, checks that WinFsp and ExtDrive are installed, optionally runs a mount test
# with the installed program, then uninstalls ExtDrive (WinFsp stays, as on users' computers). Needs administrator rights.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SetupPath,
    [Parameter(Mandatory)][ValidateSet('8', '10')][string]$DotNetMajor,
    [string[]]$MountTests = @(),
    [string]$LogDirectory = 'artifacts/bundle-logs'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$setup = (Resolve-Path -LiteralPath $SetupPath).Path
New-Item -ItemType Directory -Force -Path $LogDirectory | Out-Null
$logs = (Resolve-Path -LiteralPath $LogDirectory).Path

function Invoke-Setup([string[]]$Arguments, [string]$Log) {
    $p = Start-Process -FilePath $setup -ArgumentList ($Arguments + @('/log', (Join-Path $logs $Log))) -PassThru
    $null = $p.Handle  # keeps the exit code readable later
    # WaitForExit, not -Wait: -Wait also waits for every process the setup starts (services of WinFsp).
    if (-not $p.WaitForExit(600000)) { $p.Kill(); throw "setup $($Arguments -join ' ') did not finish in 10 minutes" }
    if ($p.ExitCode -notin 0, 3010) { throw "setup $($Arguments -join ' ') failed with exit code $($p.ExitCode)" }
}

Invoke-Setup @('/install', '/quiet', '/norestart') 'install.log'
$winfsp = (Get-ItemProperty -Path 'HKLM:\SOFTWARE\WOW6432Node\WinFsp' -Name InstallDir -ErrorAction Stop).InstallDir
if (-not (Test-Path (Join-Path $winfsp 'bin\winfsp-x64.dll'))) { throw "WinFsp is not installed ($winfsp)" }
"WinFsp: $winfsp"
$exe = Join-Path ${env:ProgramFiles} "ExtDrive-net$DotNetMajor\ExtDrive.exe"
if (-not (Test-Path $exe)) { throw "ExtDrive is not installed: $exe" }
"ExtDrive: $exe"

$data = Join-Path $env:LOCALAPPDATA 'ExtDrive'
foreach ($server in $MountTests) {
    "Mount test: $server"
    $p = Start-Process -FilePath $exe -ArgumentList @('--mount-test', $server) -PassThru
    $null = $p.Handle
    if (-not $p.WaitForExit(300000)) { $p.Kill(); throw "The mount test of $server did not finish" }
    $log = Join-Path $data 'mount-test.log'
    Get-Content $log -ErrorAction SilentlyContinue
    Copy-Item $log (Join-Path $logs ("mount-test-" + ($server -replace '[^\w]+', '_') + ".log")) -ErrorAction SilentlyContinue
    if ($p.ExitCode -ne 0) {
        Get-Content (Join-Path $data 'error.log') -ErrorAction SilentlyContinue
        throw "Mount test of $server failed with exit code $($p.ExitCode)"
    }
}

Invoke-Setup @('/uninstall', '/quiet', '/norestart') 'uninstall.log'
if (Test-Path $exe) { throw "ExtDrive is still installed after uninstall: $exe" }
"Uninstalled; WinFsp kept."
