[CmdletBinding()]
param(
    [string]$Dotnet = 'dotnet',
    [string]$Iscc = 'ISCC.exe',
    [string]$GoogleDesktopClient,
    [ValidatePattern('^[A-Fa-f0-9]{40}$')]
    [string]$CertificateThumbprint,
    [string]$SignTool = 'signtool.exe',
    [switch]$MachineCertificateStore,
    [ValidatePattern('^https?://[^\s"]+$')]
    [string]$TimestampUrl = 'http://timestamp.digicert.com'
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$project = Join-Path $root 'src\DailyEMICollectionManager\DailyEMICollectionManager.csproj'
$publish = Join-Path $root 'artifacts\publish'
$config = Join-Path $root 'NuGet.Config'
$guidePath = Join-Path $root 'doc\User-Guide.html'
$projectXml = [xml](Get-Content -Raw -LiteralPath $project)
$version = $projectXml.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
foreach ($guideFile in $guidePath, (Join-Path $root 'doc\User-Guide.gu.html')) {
    $guide = [xml](Get-Content -Raw -Encoding UTF8 -LiteralPath $guideFile)
    $guideVersion = $guide.SelectSingleNode("//*[@id='application-version']").InnerText
    if ($guideVersion -ne $version) {
        throw "Update doc/$(Split-Path -Leaf $guideFile) for application version $version before building Setup.exe."
    }
}

& (Join-Path $root 'doc\Build-UserGuidePdf.ps1')

& $Dotnet publish $project -c Release -r win-x64 --self-contained true --configfile $config -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $publish
if ($LASTEXITCODE -ne 0) { throw 'Application publishing failed.' }

$installer = Join-Path $root 'installer\DailyEMICollectionManager.iss'
$compilerArgs = @("/DProductVersion=$version")
if (!$GoogleDesktopClient -and (Test-Path -LiteralPath (Join-Path $root 'google-client.json'))) {
    $GoogleDesktopClient = Join-Path $root 'google-client.json'
}
if ($GoogleDesktopClient) {
    $clientPath = (Resolve-Path -LiteralPath $GoogleDesktopClient).Path
    $client = (Get-Content -Raw -LiteralPath $clientPath | ConvertFrom-Json).installed
    if ($client.client_id -notmatch '^[A-Za-z0-9._-]+\.apps\.googleusercontent\.com$' -or
        !$client.client_secret -or 'http://localhost' -notin $client.redirect_uris) {
        throw 'Provide the OAuth JSON downloaded from Google for a Desktop app client.'
    }
    $compilerArgs += "/DGoogleClientFile=$clientPath"
}
if ($CertificateThumbprint) {
    $signer = (Get-Command $SignTool -CommandType Application).Source
    $app = Join-Path $publish 'DailyEMICollectionManager.exe'
    $signArgs = @('sign', '/sha1', $CertificateThumbprint, '/fd', 'SHA256', '/tr', $TimestampUrl, '/td', 'SHA256')
    if ($MachineCertificateStore) { $signArgs += '/sm' }
    & $signer @signArgs $app
    if ($LASTEXITCODE -ne 0) { throw 'Application signing failed.' }
    & $signer verify /pa $app
    if ($LASTEXITCODE -ne 0) { throw 'Application signature could not be verified.' }
    $signCommand = '/Srelease=$q' + $signer + '$q ' + ($signArgs -join ' ') + ' $f'
    $compilerArgs += @('/DSignedBuild', $signCommand)
}

& $Iscc @compilerArgs $installer
if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed.' }
if ($CertificateThumbprint) {
    & $signer verify /pa (Join-Path $root 'artifacts\Setup.exe')
    if ($LASTEXITCODE -ne 0) { throw 'Installer signature could not be verified.' }
}
