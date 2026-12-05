<#
    Installa Inno Setup nella versione fissata in build\inno-setup.json (per la CI e per chi non
    ce l'ha): scarica il setup ufficiale, lo accetta solo con lo sha256 del file json, lo installa
    in silenzio per l'utente in <Lavoro>\strumenti\InnoSetup-<versione> e controlla ISCC.exe.
    Con GitHub Actions scrive ISCC_PATH in $GITHUB_ENV, dove lo trova costruisci-setup.ps1.

        .\build\installa-inno-setup.ps1

    In locale non serve se Inno Setup 6.6+ e' gia' installato (costruisci-setup.ps1 lo cerca).
    Attenzione: l'installazione aggiorna la voce «Inno Setup 6» dell'utente in App installate.

    Script ASCII puro, compatibile con Windows PowerShell 5.1.
#>
[CmdletBinding()]
param(
    [string]$Lavoro = ""
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
if (-not $Lavoro) { $Lavoro = Join-Path $PSScriptRoot "out" }
$Lavoro = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Lavoro)
$Pin = Get-Content (Join-Path $PSScriptRoot "inno-setup.json") -Raw -Encoding UTF8 | ConvertFrom-Json
$Cartella = Join-Path $Lavoro "strumenti\InnoSetup-$($Pin.versione)"
$Iscc = Join-Path $Cartella "ISCC.exe"

if (-not (Test-Path $Iscc)) {
    $dir = Join-Path $Lavoro "scaricati\innosetup-$($Pin.versione)"
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $exe = Join-Path $dir "innosetup-$($Pin.versione).exe"
    if (-not (Test-Path $exe) -or (Get-FileHash $exe -Algorithm SHA256).Hash -ne $Pin.sha256.ToUpperInvariant()) {
        Invoke-WebRequest -UseBasicParsing -Uri $Pin.url -OutFile $exe
    }
    $h = (Get-FileHash $exe -Algorithm SHA256).Hash
    if ($h -ne $Pin.sha256.ToUpperInvariant()) {
        Remove-Item $exe -Force
        throw "Hash non valido per il setup di Inno Setup (atteso $($Pin.sha256), ottenuto $h): file scartato."
    }
    Write-Host "Installo Inno Setup $($Pin.versione) in $Cartella"
    $p = Start-Process -FilePath $exe -Wait -PassThru -ArgumentList @(
        "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/SP-", "/CURRENTUSER", "/NOICONS", "/DIR=`"$Cartella`"")
    if ($p.ExitCode -ne 0) { throw "Installazione di Inno Setup non riuscita (exit $($p.ExitCode))" }
}
if (-not (Test-Path $Iscc)) { throw "ISCC.exe non trovato in $Cartella dopo l'installazione" }
# ISCC.exe non ha una versione nelle proprieta' del file: la porta il disinstallatore di Inno Setup.
$v = (Get-Item (Join-Path $Cartella "unins000.exe")).VersionInfo.ProductVersion -replace "[^0-9.]", ""
if ($v -ne $Pin.versione) { throw "Inno Setup in $Cartella ha la versione $v, attesa $($Pin.versione)" }
Write-Host "ISCC: $Iscc ($v)"
if ($env:GITHUB_ENV) { "ISCC_PATH=$Iscc" | Out-File -FilePath $env:GITHUB_ENV -Encoding utf8 -Append }
