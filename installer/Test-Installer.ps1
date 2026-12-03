param(
    [Parameter(Mandatory)][string]$Installer,
    [Parameter(Mandatory)][string]$ExpectedVersion,
    [Parameter(Mandatory)][string]$PreviousInstaller,
    [string]$PreviousVersion = "0.1.0",
    [string]$PreviousChecksProject
)

$ErrorActionPreference = 'Stop'
$checks = Join-Path $PSScriptRoot '../tests/Mail.SmokeTests/Mail.SmokeTests.csproj'
$Installer = (Resolve-Path -LiteralPath $Installer).Path
$PreviousInstaller = (Resolve-Path -LiteralPath $PreviousInstaller).Path
$uninstallKey = '{26C33FDA-A773-4839-9A69-602F91AAE1E0}_is1'
foreach ($key in @(
    "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$uninstallKey",
    "HKCU:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\$uninstallKey"
)) {
    if (Test-Path -LiteralPath $key) {
        throw 'Run this check on Windows without an existing Mail installation.'
    }
}
if (Test-Path -LiteralPath (Join-Path ([Environment]::GetFolderPath('Programs')) 'Mail.lnk')) {
    throw 'Run this check on Windows without an existing Mail shortcut.'
}

$root = Join-Path ([IO.Path]::GetTempPath()) "MailInstallerTest-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $root | Out-Null
$app = Join-Path $root 'Programs'
$data = New-Item -ItemType Directory -Path (Join-Path $root 'MailApp')
$uninstaller = Join-Path $app 'unins000.exe'

function Invoke-Setup([string]$File, [string[]]$Arguments) {
    $process = Start-Process -FilePath $File -ArgumentList $Arguments -WindowStyle Hidden -Wait -PassThru
    if ($process.ExitCode -ne 0) {
        throw "$(Split-Path -Leaf $File) exited with code $($process.ExitCode)."
    }
}

function Assert-InstalledVersion([string]$Version) {
    $program = Get-Item -LiteralPath (Join-Path $app 'Mail.App.exe')
    if ($program.VersionInfo.ProductVersion.Split('+', 2)[0] -ne $Version) {
        throw "Expected installed version $Version, found $($program.VersionInfo.ProductVersion)."
    }
    Get-Item -LiteralPath (Join-Path $app 'LICENSE'), (Join-Path $app 'coreclr.dll') | Out-Null
}

$silent = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART')
$installOptions = $silent + @('/SP-', '/NORESTARTAPPLICATIONS', ('/DIR="{0}"' -f $app))

try {
    Invoke-Setup $Installer $installOptions
    Assert-InstalledVersion $ExpectedVersion
    $notificationName = Get-ItemPropertyValue -LiteralPath 'HKCU:\Software\Classes\AppUserModelId\SysadminAnywhere.Mail' -Name DisplayName
    if ($notificationName -cne 'Mail') {
        throw 'The Windows notification display name must be Mail.'
    }
    Invoke-Setup $uninstaller $silent
    if (Test-Path -LiteralPath (Join-Path $app 'Mail.App.exe')) {
        throw 'Uninstall left the executable installed.'
    }
    Write-Output "Clean installation and removal of $ExpectedVersion passed."

    Invoke-Setup $PreviousInstaller $installOptions
    Assert-InstalledVersion $PreviousVersion
    if ($PreviousChecksProject) {
        dotnet run --project $PreviousChecksProject --configuration Release -- seed $data.FullName
    }
    else {
        dotnet run --project $checks --configuration Release --no-build -- seed $data.FullName
    }
    if ($LASTEXITCODE -ne 0) { throw 'Could not create fixture mail data.' }

    Invoke-Setup $Installer $installOptions
    Assert-InstalledVersion $ExpectedVersion
    dotnet run --project $checks --configuration Release --no-build -- check $data.FullName
    if ($LASTEXITCODE -ne 0) { throw 'Could not read the fixture mail data after upgrade.' }
    Write-Output "In-place upgrade from $PreviousVersion to $ExpectedVersion passed."
}
finally {
    if (Test-Path -LiteralPath $uninstaller) {
        Invoke-Setup $uninstaller $silent
    }
}
