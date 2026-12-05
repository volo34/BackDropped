<#
    Prova il motore dal runtime preparato da prepara-runtime.ps1 (o da quello installato),
    come il prototipo della Fase 5: ambiente pulito (niente PYTHONPATH, niente variabili del
    motore), python.exe -P -m removebg dalla cartella engine\, cache di numba in
    %LOCALAPPDATA%\<AppId>\cache\numba come fa l'app installata.

      1. --preset veloce, 2 foto, backend torch (cartella ONNX vuota)
      2. --preset veloce, 2 foto, backend onnx (export in -OnnxDir), se la cartella esiste
      3. --preset massima, 1 foto

    Servono i pesi dei modelli nella cache di HuggingFace dell'utente: e' una prova locale,
    in CI gira solo l'import dei moduli (fine di prepara-runtime.ps1).

        .\build\prova-motore.ps1 -Foto <cartella con .png>
        .\build\prova-motore.ps1 -Radice "$env:LOCALAPPDATA\Programs\BackDropped" -Foto ... -SoloVeloce
        .\build\prova-motore.ps1 -Foto ... -Confronta <python.exe del venv>   # PNG identici?

    Script ASCII puro, compatibile con Windows PowerShell 5.1.
#>
[CmdletBinding()]
param(
    # Cartella che contiene runtime\ ed engine\ (il pacchetto o l'installazione).
    [string]$Radice = "",
    [Parameter(Mandatory = $true)][string]$Foto,
    [string]$OnnxDir = "",
    # Un altro python.exe (es. il venv di sviluppo) con cui rifare le stesse prove e
    # confrontare i PNG byte per byte. Usa lo stesso engine\ (PYTHONPATH).
    [string]$Confronta = "",
    [switch]$SoloVeloce,
    [string]$Lavoro = ""
)

$ErrorActionPreference = "Stop"
if (-not $Lavoro) { $Lavoro = Join-Path $PSScriptRoot "out" }
if (-not $Radice) { $Radice = Join-Path $Lavoro "pacchetto" }
$py = Join-Path $Radice "runtime\python\python.exe"
$engine = Join-Path $Radice "engine"
if (-not (Test-Path $py)) { throw "python.exe non trovato: $py" }
$png = @(Get-ChildItem $Foto -Filter "*.png" -File | Sort-Object Name)
if ($png.Count -lt 2) { throw "Servono almeno 2 .png in $Foto" }
$base = Join-Path $Lavoro "prova-motore"
if (Test-Path $base) { Remove-Item $base -Recurse -Force }
$onnxVuota = Join-Path $base "onnx-vuota"
New-Item -ItemType Directory -Force -Path $onnxVuota | Out-Null

# Ambiente pulito: nessuna variabile di Python o del motore ereditata.
Get-ChildItem env: | Where-Object { $_.Name -like "PYTHON*" -or $_.Name -like "REMOVEBG*" } |
    ForEach-Object { Remove-Item "env:$($_.Name)" }
# Cache di numba dove la mette l'app installata (AppLayout.NumbaCacheDirectory):
# %LOCALAPPDATA%\<AppId>\cache\numba. Senza, numba scrive .nbi/.nbc accanto ai .py di pymatting,
# nella cartella del programma, e li' sopravvivono a un aggiornamento.
$Id = & (Join-Path $PSScriptRoot "controlla-identita.ps1")
$env:NUMBA_CACHE_DIR = Join-Path $env:LOCALAPPDATA "$($Id.AppId)\cache\numba"

function Invoke-Prova([string]$Etichetta, [string]$Python, [string]$Preset, [int]$N, [string]$Onnx, [string]$BackendAtteso, [bool]$ConEnginePath) {
    $dir = Join-Path $base $Etichetta
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $png | Select-Object -First $N | ForEach-Object { Copy-Item $_.FullName $dir }
    $files = @(Get-ChildItem $dir -Filter "*.png" | ForEach-Object FullName)
    $env:REMOVEBG_ONNX_DIR = $Onnx
    if ($ConEnginePath) { $env:PYTHONPATH = $engine } else { Remove-Item env:PYTHONPATH -ErrorAction SilentlyContinue }
    $out = Join-Path $base "$Etichetta.out"
    $err = Join-Path $base "$Etichetta.err"
    $t = [Diagnostics.Stopwatch]::StartNew()
    Push-Location $engine
    try {
        $p = Start-Process -FilePath $Python -ArgumentList (@("-P", "-m", "removebg", "--preset", $Preset) + ($files | ForEach-Object { '"' + $_ + '"' })) `
            -NoNewWindow -Wait -PassThru -RedirectStandardOutput $out -RedirectStandardError $err
    } finally { Pop-Location; Remove-Item env:REMOVEBG_ONNX_DIR, env:PYTHONPATH -ErrorAction SilentlyContinue }
    $t.Stop()
    $eventi = @(Get-Content $out | Where-Object { $_.StartsWith("{") } | ForEach-Object { $_ | ConvertFrom-Json })
    $start = $eventi | Where-Object { $_.event -eq "start" } | Select-Object -First 1
    $done = $eventi | Where-Object { $_.event -eq "done" } | Select-Object -First 1
    $cut = @(Get-ChildItem $dir -Filter "*_cutout.png")
    $ok = ($p.ExitCode -eq 0) -and ($cut.Count -eq $N) -and ($start.backend -eq $BackendAtteso)
    $doneS = if ($done -and $done.PSObject.Properties["seconds"]) { $done.seconds } else { "?" }
    Write-Host ("{0,-22} exit {1}  cutout {2}/{3}  backend {4}  modello {5}  done {6} s  (parete {7:N1} s)  {8}" -f `
        $Etichetta, $p.ExitCode, $cut.Count, $N, $start.backend, $start.model, $doneS, $t.Elapsed.TotalSeconds,
        $(if ($ok) { "OK" } else { "ERRORE" })) -ForegroundColor $(if ($ok) { "Green" } else { "Red" })
    if (-not $ok) { Get-Content $err -Tail 15 | ForEach-Object { Write-Host "    $_" } }
    return [pscustomobject]@{ Ok = $ok; Cutout = $cut }
}

$prove = @(@{ E = "veloce-torch"; P = "veloce"; N = 2; O = $onnxVuota; B = "torch" })
if ($OnnxDir -and (Test-Path $OnnxDir)) { $prove += @{ E = "veloce-onnx"; P = "veloce"; N = 2; O = $OnnxDir; B = "onnx" } }
elseif ($OnnxDir) { Write-Host "Cartella ONNX $OnnxDir assente: salto la prova onnx" -ForegroundColor Yellow }
if (-not $SoloVeloce) { $prove += @{ E = "massima"; P = "massima"; N = 1; O = $onnxVuota; B = "torch" } }

$tuttoOk = $true
foreach ($pr in $prove) {
    $r = Invoke-Prova $pr.E $py $pr.P $pr.N $pr.O $pr.B $false
    $tuttoOk = $tuttoOk -and $r.Ok
    if ($Confronta) {
        $c = Invoke-Prova ($pr.E + "-confronto") $Confronta $pr.P $pr.N $pr.O $pr.B $true
        foreach ($f in $r.Cutout) {
            $g = $c.Cutout | Where-Object { $_.Name -eq $f.Name }
            $uguale = $g -and ((Get-FileHash $f.FullName).Hash -eq (Get-FileHash $g.FullName).Hash)
            Write-Host ("    {0}: {1}" -f $f.Name, $(if ($uguale) { "identico al confronto" } else { "DIVERSO dal confronto" })) `
                -ForegroundColor $(if ($uguale) { "DarkGray" } else { "Yellow" })
        }
    }
}
Remove-Item $base -Recurse -Force -ErrorAction SilentlyContinue
if (-not $tuttoOk) { Write-Host "Prova del motore NON riuscita" -ForegroundColor Red; exit 1 }
Write-Host "Prova del motore riuscita" -ForegroundColor Green
