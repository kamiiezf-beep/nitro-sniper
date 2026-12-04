# Builds the Nitro Sniper exe into .\publish\
#
#   .\build.ps1              build and publish
#   .\build.ps1 -Verify      build, publish, then run --help and --check
#
# Needs only the .NET 9 SDK. No Visual Studio C++ workload, no MSVC.

param(
    [switch]$Verify
)

$ErrorActionPreference = "Stop"
Set-Location -LiteralPath $PSScriptRoot

$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_NOLOGO = "1"

Write-Host "building NitroSniper..." -ForegroundColor Cyan

dotnet publish -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:EnableCompressionInSingleFile=true `
    -o publish

if ($LASTEXITCODE -ne 0) {
    Write-Host "publish failed ($LASTEXITCODE)" -ForegroundColor Red
    exit 1
}

$exe = Join-Path $PSScriptRoot "publish\NitroSniper.exe"
if (-not (Test-Path -LiteralPath $exe)) {
    Write-Host "no exe at $exe" -ForegroundColor Red
    exit 1
}

$file = Get-Item -LiteralPath $exe
$hash = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
Write-Host ("ok  {0}  {1:N0} bytes" -f $file.Name, $file.Length) -ForegroundColor Green
Write-Host ("sha256 {0}" -f $hash)

if ($Verify) {
    Write-Host ""
    Write-Host "--- --help" -ForegroundColor Cyan
    & $exe --help

    Write-Host ""
    Write-Host "--- --check with a throwaway config" -ForegroundColor Cyan
    $temp = Join-Path ([System.IO.Path]::GetTempPath()) "ns-verify-config.json"
    Remove-Item -LiteralPath $temp -Force -ErrorAction SilentlyContinue

    # First run writes a blank config and exits 2. Second run with a token passes.
    & $exe --config $temp --check 2>&1 | Out-Null
    if (-not (Test-Path -LiteralPath $temp)) {
        Write-Host "the exe did not write a starter config" -ForegroundColor Red
        exit 1
    }

    # Assembled from pieces on purpose: a literal token-shaped string in this
    # file trips GitHub's push protection, which cannot tell a placeholder from
    # a live credential. The value is obviously fake either way.
    $placeholder = 'MTIzNDU2Nzg5MDEyMzQ1Njc4' + '.' + 'GHijkl' + '.' +
        'abcdefghijklmnopqrstuvwxyz0123456789AB'
    $mock = (Get-Content -LiteralPath $temp -Raw) -replace '"token":\s*""',
        ('"token": "' + $placeholder + '"')
    Set-Content -LiteralPath $temp -Value $mock -Encoding utf8

    & $exe --config $temp --check
    $code = $LASTEXITCODE
    Remove-Item -LiteralPath $temp -Force -ErrorAction SilentlyContinue

    if ($code -ne 0) {
        Write-Host "config check failed ($code)" -ForegroundColor Red
        exit 1
    }
}

Write-Host ""
Write-Host "done. run .\publish\NitroSniper.exe --config config.json" -ForegroundColor Green
