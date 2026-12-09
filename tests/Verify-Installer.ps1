[CmdletBinding()]
param(
    [string]$Dotnet = 'dotnet',
    [string]$Iscc = 'ISCC.exe'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$output = Join-Path $root 'artifacts\installer-test'
$product = 'Daily EMI Collection Manager (Installer Test)'
$installation = Join-Path $env:ProgramFiles $product
$testParent = 'DailyEMICollectionManager-InstallerTest-' + [guid]::NewGuid().ToString('N')
$data = Join-Path $env:ProgramData "$testParent\Data"
$shortcut = Join-Path ([Environment]::GetFolderPath('CommonPrograms')) "$product\$product.lnk"
$exe = Join-Path $installation 'DailyEMICollectionManager.exe'
$uninstall = Join-Path $installation 'unins000.exe'
$older = Join-Path $output 'DailyEMICollectionManager-TestSetup-1.4.0-x64.exe'
$current = Join-Path $output 'DailyEMICollectionManager-TestSetup-1.12.0-x64.exe'
$checks = Join-Path $root 'tests\RetentionChecks\bin\Release\net10.0\RetentionChecks.dll'
$journey = Join-Path $root 'tests\WindowsJourneyChecks\bin\Release\net10.0-windows\WindowsJourneyChecks.dll'
$silent = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-')
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this isolated installer check from an elevated Windows shell.'
}
if ((Test-Path -LiteralPath $installation) -or (Test-Path -LiteralPath $data)) {
    throw 'An installer test already exists. Use a clean test machine or review the existing test data before running again.'
}
if (!(Test-Path -LiteralPath $checks) -or !(Test-Path -LiteralPath $journey)) {
    throw 'Build tests/RetentionChecks and tests/WindowsJourneyChecks before running the installer check.'
}

function Invoke-Setup([string]$Path) {
    $process = Start-Process -FilePath $Path -ArgumentList $silent -WindowStyle Hidden -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw "$Path returned exit code $($process.ExitCode)." }
}

function Invoke-Check([string]$Assembly, [string]$Phase) {
    & $Dotnet $Assembly $Phase $data
    if ($LASTEXITCODE -ne 0) { throw "Retention phase $Phase failed." }
}

function Assert-Path([string]$Path, [bool]$Expected) {
    if ((Test-Path -LiteralPath $Path) -ne $Expected) { throw "Unexpected presence or absence of $Path." }
}

New-Item -ItemType Directory -Path $output -Force | Out-Null
foreach ($version in @('1.4.0', '1.12.0')) {
    & $Iscc /Qp /DIsolatedTest "/DTestDataParent=$testParent" "/DProductVersion=$version" "/DSetupOutputDir=$output" (Join-Path $root 'installer\DailyEMICollectionManager.iss')
    if ($LASTEXITCODE -ne 0) { throw "Failed to compile test installer $version." }
}

Invoke-Setup $older
Assert-Path $exe $true
Assert-Path $shortcut $true
if (!(Get-Acl -LiteralPath $data).AreAccessRulesProtected) { throw 'The data ACL still inherits generic ProgramData rights.' }
if (!(Get-Acl -LiteralPath $data).Access.IdentityReference.Value.Contains($identity.Name)) {
    throw 'Setup did not grant immediate access to the current Windows account.'
}
Invoke-Check $journey 'first'
$backupFolder = Join-Path $data 'Backups'
New-Item -ItemType Directory -Path $backupFolder -Force | Out-Null
$backup = Join-Path $data 'Backups\operator-backup.sqlite'
Invoke-Check $checks 'journey-backup'
$sampleReceipt = Join-Path $data 'receipt-check.txt'
$companion = Join-Path $data 'retained-copy.sqlite-wal'
Set-Content -LiteralPath $sampleReceipt -Value 'Managed receipt retention check'
Set-Content -LiteralPath $companion -Value 'Companion file retention check'
$hashes = Get-FileHash -LiteralPath $backup, $sampleReceipt, $companion

Invoke-Setup $uninstall
Assert-Path $exe $false
Assert-Path $shortcut $false
foreach ($item in $hashes) {
    if ((Get-FileHash -LiteralPath $item.Path).Hash -ne $item.Hash) { throw "Uninstall altered $($item.Path)." }
}

Invoke-Setup $older
Assert-Path $exe $true
Assert-Path $shortcut $true
Invoke-Check $journey 'return'
Invoke-Check $checks 'previous'
Invoke-Setup $current
Invoke-Check $journey 'return'
if (!(Get-ChildItem -LiteralPath $backupFolder -Filter 'pre-upgrade-v1-*.sqlite')) {
    throw 'The updated application did not write a pre-upgrade backup.'
}
foreach ($item in $hashes) {
    if ((Get-FileHash -LiteralPath $item.Path).Hash -ne $item.Hash) { throw "Reinstallation or upgrade altered $($item.Path)." }
}
Invoke-Setup $uninstall
Assert-Path $exe $false
Assert-Path $shortcut $false
Invoke-Check $journey 'return'
Write-Output "Installer lifecycle passed. Isolated test data remains in $data."
