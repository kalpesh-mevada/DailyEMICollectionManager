<#
  Creates the PDF user guides from the HTML guides using Microsoft Edge (or Chrome) in headless mode:
    User-Guide.html    -> User-Guide.pdf     (English)
    User-Guide.gu.html -> User-Guide.gu.pdf  (Gujarati)
  Run it after every change to a guide or its screenshots. build.ps1 runs it automatically.
#>
[CmdletBinding()]
param(
    [string]$Browser
)

$ErrorActionPreference = 'Stop'
$docDir = $PSScriptRoot

if (-not $Browser) {
    $candidates = @(
        "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe",
        "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe",
        "$env:ProgramFiles\Google\Chrome\Application\chrome.exe",
        "${env:ProgramFiles(x86)}\Google\Chrome\Application\chrome.exe"
    )
    $Browser = $candidates | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
    if (-not $Browser) { throw 'Microsoft Edge or Google Chrome is needed to create the PDF user guides.' }
}

foreach ($name in 'User-Guide', 'User-Guide.gu') {
    $html = Join-Path $docDir "$name.html"
    $pdf = Join-Path $docDir "$name.pdf"
    $profileDir = Join-Path ([IO.Path]::GetTempPath()) ('guide-pdf-' + [guid]::NewGuid().ToString('N'))
    $staging = Join-Path ([IO.Path]::GetTempPath()) ('guide-pdf-' + [guid]::NewGuid().ToString('N') + '.pdf')
    $url = ([Uri]$html).AbsoluteUri
    try {
        $arguments = @(
            '--headless=new', '--disable-gpu', '--no-first-run', '--no-pdf-header-footer',
            "--user-data-dir=`"$profileDir`"", '--virtual-time-budget=10000',
            "--print-to-pdf=`"$staging`"", "`"$url`""
        )
        $process = Start-Process -FilePath $Browser -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
        if ($process.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $staging) -or (Get-Item -LiteralPath $staging).Length -lt 10000) {
            throw "The browser could not create $name.pdf (exit code $($process.ExitCode))."
        }
        Move-Item -LiteralPath $staging -Destination $pdf -Force
        Write-Host "Created $pdf"
    }
    finally {
        Remove-Item -LiteralPath $profileDir -Recurse -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $staging -Force -ErrorAction SilentlyContinue
    }
}
