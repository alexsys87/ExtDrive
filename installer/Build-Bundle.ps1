# Builds ExtDrive-netN-win-x64-setup.exe: a WiX bundle that installs WinFsp (if it is missing) and then the ExtDrive MSI.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$MsiPath,
    [Parameter(Mandatory)][string]$WinFspMsiPath,
    [Parameter(Mandatory)][ValidateSet('8', '10')][string]$DotNetMajor,
    [ValidatePattern('^\d+\.\d+\.\d+$')][string]$ProductVersion = '0.1.0',
    [string]$WixPath = 'wix',
    [string]$OutputPath
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$msi = (Resolve-Path -LiteralPath $MsiPath).Path
$winfsp = (Resolve-Path -LiteralPath $WinFspMsiPath).Path
if (-not $OutputPath) { $OutputPath = "artifacts/ExtDrive-net$DotNetMajor-win-x64-setup.exe" }
$output = [IO.Path]::GetFullPath($OutputPath)
$outputDirectory = Split-Path -Parent $output
New-Item -ItemType Directory -Force -Path $outputDirectory | Out-Null
$wxsPath = Join-Path $outputDirectory "ExtDrive-net$DotNetMajor-bundle.wxs"
# One UpgradeCode per variant: a newer setup replaces the older one. Never change them after the first release.
$upgradeCodes = @{
    '8' = '{BE19D5C4-C5AD-4CF9-9369-65CDCC99CD05}'
    '10' = '{FED25309-A18E-4A6F-9E26-989CCB402FD3}'
}
$icon = (Resolve-Path (Join-Path $PSScriptRoot '../src/ExtDrive.App/Assets/app.ico')).Path
$logo = (Resolve-Path (Join-Path $PSScriptRoot '../src/ExtDrive.App/Assets/app.png')).Path
$license = 'https://github.com/alexsys87/ExtDrive/blob/main/LICENSE'

# WinFsp is detected by its registry key (the .NET binding of ExtDrive finds the driver the same way). It stays
# installed when ExtDrive is removed: other programs (rclone, SSHFS-Win) may use it.
$wxs = @"
<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs"
     xmlns:bal="http://wixtoolset.org/schemas/v4/wxs/bal"
     xmlns:util="http://wixtoolset.org/schemas/v4/wxs/util">
  <Bundle Name="ExtDrive (.NET $DotNetMajor)" Version="$ProductVersion" Manufacturer="alexsys87"
          UpgradeCode="$($upgradeCodes[$DotNetMajor])" IconSourceFile="$icon"
          AboutUrl="https://github.com/alexsys87/ExtDrive" HelpUrl="https://github.com/alexsys87/ExtDrive/issues">
    <BootstrapperApplication>
      <bal:WixStandardBootstrapperApplication LicenseUrl="$license" Theme="hyperlinkLicense" LogoFile="$logo" ShowVersion="yes" />
    </BootstrapperApplication>
    <util:RegistrySearch Id="WinFspSearch" Root="HKLM" Key="SOFTWARE\WinFsp" Value="InstallDir" Variable="WinFspInstallDir" Bitness="always32" />
    <Chain>
      <MsiPackage Id="WinFsp" SourceFile="$winfsp" Permanent="yes" Vital="yes" Visible="yes"
                  InstallCondition="NOT WinFspInstallDir" />
      <MsiPackage Id="ExtDrive" SourceFile="$msi" Vital="yes" />
    </Chain>
  </Bundle>
</Wix>
"@
Set-Content -LiteralPath $wxsPath -Value $wxs -Encoding utf8

# Bundle extensions: added to the local cache (.wix in the current folder) and passed by the full path of their DLL,
# because the Bal package of WiX 5 holds WixToolset.BootstrapperApplications.wixext.dll and is not resolved by its name.
function Get-ExtensionPath([string]$Id, [string]$Version) {
    & $WixPath extension add "$Id/$Version" | Out-Host
    $roots = @((Join-Path (Get-Location) '.wix/extensions'), (Join-Path $HOME '.wix/extensions'))
    foreach ($root in $roots) {
        $folder = Join-Path $root "$Id/$Version"
        if (Test-Path $folder) {
            $dll = Get-ChildItem -LiteralPath $folder -Recurse -Filter "*.wixext.dll" | Sort-Object FullName -Descending | Select-Object -First 1
            if ($dll) { return $dll.FullName }
            Get-ChildItem -LiteralPath $folder -Recurse | Select-Object -ExpandProperty FullName | Out-Host
        }
    }
    # Fallback: take the DLL straight from the NuGet package.
    $package = Join-Path ([IO.Path]::GetTempPath()) "$Id.$Version"
    if (-not (Test-Path $package)) {
        $nupkg = "$package.zip"
        Invoke-WebRequest -Uri "https://www.nuget.org/api/v2/package/$Id/$Version" -OutFile $nupkg
        Expand-Archive -LiteralPath $nupkg -DestinationPath $package -Force
    }
    $dll = Get-ChildItem -LiteralPath $package -Recurse -Filter "*.wixext.dll" | Sort-Object FullName -Descending | Select-Object -First 1
    if ($dll) { return $dll.FullName }
    Get-ChildItem -LiteralPath $package -Recurse | Select-Object -ExpandProperty FullName | Out-Host
    throw "The WiX extension $Id/$Version was not found"
}
$bal = Get-ExtensionPath 'WixToolset.Bal.wixext' '5.0.2'
$util = Get-ExtensionPath 'WixToolset.Util.wixext' '5.0.2'
"Extensions: $bal; $util"

& $WixPath build -arch x64 -ext $bal -ext $util -o $output $wxsPath
if ($LASTEXITCODE -ne 0) { throw "wix build failed with exit code $LASTEXITCODE" }
Get-Item -LiteralPath $output | Select-Object Name, Length
