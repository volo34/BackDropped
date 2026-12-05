<#
    Prepara runtime\ ed engine\ dell'installer (Fase 5), nella cartella del pacchetto:

      <Pacchetto>\runtime\python\   Python embeddable x64 (hash verificato), senza DLL VC++
      <Pacchetto>\runtime\python\python313._pth
      <Pacchetto>\runtime\cpu\      dipendenze CPU da build\cpu-requirements.lock (--require-hashes)
      <Pacchetto>\runtime\gpu-requirements.lock
      <Pacchetto>\engine\removebg\  il pacchetto del motore

        .\build\prepara-runtime.ps1
        .\build\prepara-runtime.ps1 -Pacchetto D:\qualcosa\pacchetto

    Tutto cio' che si scarica finisce in <Lavoro>\scaricati\<voce>\ (una cartella per voce) e
    si usa solo dopo il controllo dell'hash (Python: sha256 di python-embed.json; ruote: hash
    del lock). Anche i file temporanei di pip restano in <Lavoro>: nessun file pesante sul
    disco di sistema.

    Visual C++ Redistributable (Fase 5b): non si ridistribuisce piu'. E' un prerequisito che il
    Setup controlla e, se manca, scarica da Microsoft (build\vc-redist.json). Qui si tolgono le
    vcruntime140*.dll che porta Python embeddable, e la verifica d'importazione gira con il
    Redistributable installato su questo PC, come sul PC dell'utente: se manca o e' piu' vecchio
    del minimo di vc-redist.json lo script si ferma.

    Script ASCII puro, compatibile con Windows PowerShell 5.1 (lo usa anche la CI).
#>
[CmdletBinding()]
param(
    [string]$Pacchetto = "",
    [string]$Lavoro = "",
    # Senza .pyc precompilati: installazione piu' piccola, primo avvio piu' lento.
    [switch]$SenzaPyc
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

# In Windows PowerShell 5.1 $PSScriptRoot non vale nei default dei parametri: si completano qui.
if (-not $Lavoro) { $Lavoro = Join-Path $PSScriptRoot "out" }
if (-not $Pacchetto) { $Pacchetto = Join-Path $Lavoro "pacchetto" }
$Radice = Split-Path $PSScriptRoot -Parent
$Info = Get-Content (Join-Path $PSScriptRoot "python-embed.json") -Raw | ConvertFrom-Json
$VcPin = Get-Content (Join-Path $PSScriptRoot "vc-redist.json") -Raw | ConvertFrom-Json
$LockCpu = Join-Path $PSScriptRoot "cpu-requirements.lock"
$LockGpu = Join-Path $PSScriptRoot "gpu-requirements.lock"
$Scaricati = Join-Path $Lavoro "scaricati"
$Runtime = Join-Path $Pacchetto "runtime"
$PyDir = Join-Path $Runtime "python"
$CpuDir = Join-Path $Runtime "cpu"
$PyExe = Join-Path $PyDir "python.exe"
$Inizio = Get-Date

function Write-Passo([string]$testo) { Write-Host ("[{0:mm\:ss}] {1}" -f ((Get-Date) - $Inizio), $testo) -ForegroundColor Cyan }

# Scarica $Url in una cartella tutta sua e controlla lo sha256. Se il file c'e' gia' con
# l'hash giusto non lo riscarica. Restituisce il percorso del file.
function Get-FileVerificato([string]$Url, [string]$Voce, [string]$Nome, [string]$Sha256) {
    $dir = Join-Path $Scaricati $Voce
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $file = Join-Path $dir $Nome
    if (Test-Path $file) {
        if ((Get-FileHash $file -Algorithm SHA256).Hash -eq $Sha256.ToUpperInvariant()) { return $file }
        Remove-Item $file -Force
    }
    Invoke-WebRequest -UseBasicParsing -Uri $Url -OutFile $file
    $h = (Get-FileHash $file -Algorithm SHA256).Hash
    if ($h -ne $Sha256.ToUpperInvariant()) {
        Remove-Item $file -Force
        throw "Hash non valido per $Nome (atteso $Sha256, ottenuto $h): file scartato."
    }
    return $file
}

# Versione del Visual C++ Redistributable x64 installato, $null se manca. Chiave documentata da
# Microsoft (HKLM\SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64: Installed = 1 e
# Major/Minor/Bld/Rbld), letta nella vista a 64 bit come fa il Setup.
function Get-VcRedistInstallato {
    foreach ($vista in @([Microsoft.Win32.RegistryView]::Registry64)) {
        $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, $vista)
        try {
            $k = $base.OpenSubKey("SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64")
            if ($k -and $k.GetValue("Installed") -eq 1) {
                return New-Object Version ([int]$k.GetValue("Major")), ([int]$k.GetValue("Minor")), ([int]$k.GetValue("Bld")), ([int]$k.GetValue("Rbld"))
            }
        } finally { $base.Close() }
    }
    return $null
}

function Invoke-Nativo([string]$Exe, [string[]]$Argomenti, [string]$Cosa) {
    & $Exe @Argomenti
    if ($LASTEXITCODE -ne 0) { throw "$Cosa non riuscito (exit $LASTEXITCODE)" }
}

# ---------------------------------------------------------------- Python embeddable
Write-Passo "Python $($Info.versione) embeddable x64"
if (Test-Path $Runtime) { Remove-Item $Runtime -Recurse -Force }
New-Item -ItemType Directory -Force -Path $PyDir, $CpuDir | Out-Null
$zip = Get-FileVerificato $Info.url "python-$($Info.versione)" ($Info.url.Split("/")[-1]) $Info.sha256
Expand-Archive -Path $zip -DestinationPath $PyDir -Force
$pthNome = $Info.pth
if (-not (Test-Path (Join-Path $PyDir $pthNome))) { throw "Il pacchetto di Python non contiene $pthNome" }
$zipStd = [IO.Path]::GetFileNameWithoutExtension($pthNome) + ".zip"
# Contratto della Fase 5: niente "import site", niente PYTHONPATH. Percorsi relativi alla
# cartella di python.exe; ..\gpu prima di ..\cpu (il supporto NVIDIA sostituisce torch).
# Scritto con WriteAllLines: da shell "\e" in "..\..\engine" verrebbe interpretato.
[IO.File]::WriteAllLines((Join-Path $PyDir $pthNome),
    [string[]]@($zipStd, ".", "..\..\engine", "..\gpu", "..\cpu"), (New-Object Text.ASCIIEncoding))

# ---------------------------------------------------------------- niente DLL VC++ nel pacchetto
# Python embeddable porta vcruntime140.dll e vcruntime140_1.dll: sono DLL Microsoft e non si
# ridistribuiscono (Fase 5b). Senza, Python usa quelle del Redistributable in System32, che il
# Setup controlla (versione minima in vc-redist.json) e, se manca, scarica da Microsoft.
Write-Passo "Niente DLL VC++ nel pacchetto: si usa il Visual C++ Redistributable di sistema"
$vcPython = @(Get-ChildItem $PyDir -File | Where-Object { $_.Name -match $VcPin.nomi_dll })
$vcPython | Remove-Item -Force
Write-Host "  tolte da Python embeddable: $(($vcPython | ForEach-Object { $_.Name }) -join ', ')"
$vcSistema = Get-VcRedistInstallato
$vcMinimo = [version]$VcPin.versione_minima
if (-not $vcSistema -or $vcSistema -lt $vcMinimo) {
    $trovato = if ($vcSistema) { "$vcSistema" } else { "nessuno" }
    throw ("Visual C++ Redistributable x64 $vcMinimo o successivo non installato su questo PC (trovato: $trovato): " +
           "la verifica del motore qui sotto lo usa come lo usera' l'app installata. Installalo (url e sha256 in build\vc-redist.json) e rilancia.")
}
Write-Host "  Visual C++ Redistributable di sistema: $vcSistema (minimo $vcMinimo)"

# ---------------------------------------------------------------- dipendenze CPU
Write-Passo "Dipendenze CPU da cpu-requirements.lock"
# pip non c'e' nel Python embeddable: si usa la sua ruota (dal lock, hash verificato)
# eseguendola come zip, poi pip si installa da solo in cpu\ come tutto il resto.
$lockTesto = Get-Content $LockCpu
$i = [array]::FindIndex([string[]]$lockTesto, [Predicate[string]]{ param($r) $r -match '^pip==' })
if ($i -lt 0) { throw "pip manca da cpu-requirements.lock" }
$pipVer = ($lockTesto[$i] -replace '^pip==([^\s\\]+).*$', '$1')
$pipSha = ($lockTesto[$i + 1] -replace '^\s*--hash=sha256:([0-9a-f]+).*$', '$1')
$pipNome = "pip-$pipVer-py3-none-any.whl"
$pipJson = Invoke-RestMethod -UseBasicParsing -Uri "https://pypi.org/pypi/pip/$pipVer/json"
$pipUrl = ($pipJson.urls | Where-Object { $_.filename -eq $pipNome } | Select-Object -First 1).url
if (-not $pipUrl) { throw "$pipNome non trovato su PyPI" }
$pipWhl = Get-FileVerificato $pipUrl "pip-$pipVer" $pipNome $pipSha

$tmpPip = Join-Path $Lavoro "tmp-pip"
New-Item -ItemType Directory -Force -Path $tmpPip | Out-Null
$vecchiTemp = $env:TEMP, $env:TMP
$env:TEMP = $tmpPip; $env:TMP = $tmpPip
# Nessuna variabile PIP_* o PYTHON* ereditata deve cambiare cosa si installa.
Get-ChildItem env: | Where-Object { $_.Name -like "PIP_*" -or $_.Name -like "PYTHON*" } |
    ForEach-Object { Remove-Item "env:$($_.Name)" }
try {
    $avvio = "import runpy, sys; sys.path.insert(0, sys.argv.pop(1)); runpy.run_module('pip', run_name='__main__', alter_sys=True)"
    Invoke-Nativo $PyExe @("-I", "-c", $avvio, $pipWhl, "install", "--isolated", "--disable-pip-version-check",
        "--no-input", "--no-warn-script-location", "--require-hashes", "--no-deps", "--only-binary=:all:",
        "--no-compile", "--target", $CpuDir, "--cache-dir", (Join-Path $Lavoro "cache-pip"), "-r", $LockCpu) "pip install del runtime CPU"
} finally {
    $env:TEMP, $env:TMP = $vecchiTemp
    Remove-Item $tmpPip -Recurse -Force -ErrorAction SilentlyContinue
}

# ---------------------------------------------------------------- pulizia
Write-Passo "Pulizia"
# pip --target lascia a volte una ruota da 0 byte nella cartella di destinazione.
Get-ChildItem $CpuDir -Filter "*.whl" -File | Remove-Item -Force
# I lanciatori degli script (pip.exe, torchrun.exe, ...) contengono il percorso del Python di
# build e non servono: il motore si lancia con python.exe -m.
Remove-Item (Join-Path $CpuDir "bin") -Recurse -Force -ErrorAction SilentlyContinue
# Intestazioni C++, file CMake e librerie di importazione di torch servono solo a compilare
# estensioni: migliaia di file che renderebbero l'installazione molto piu' lenta.
foreach ($p in @("torch\include", "torch\share")) {
    Remove-Item (Join-Path $CpuDir $p) -Recurse -Force -ErrorAction SilentlyContinue
}
Get-ChildItem (Join-Path $CpuDir "torch\lib") -Filter "*.lib" -File -ErrorAction SilentlyContinue | Remove-Item -Force
Get-ChildItem $CpuDir -Recurse -Directory -Filter "__pycache__" | Remove-Item -Recurse -Force
# FFmpeg (cv2\opencv_videoio_ffmpeg*.dll, LGPL-2.1, circa 30 MB) serve a OpenCV solo per i video: il
# motore legge le foto con Pillow e scrive i PNG con cv2.imencode, quindi non si distribuisce (niente
# obblighi LGPL per un componente che non serve). La verifica qui sotto controlla che non ci sia piu'.
Get-ChildItem (Join-Path $CpuDir "cv2") -Filter "opencv_videoio_ffmpeg*.dll" -File -ErrorAction SilentlyContinue | Remove-Item -Force

# ---------------------------------------------------------------- motore e lock GPU
Write-Passo "Motore (engine\removebg) e gpu-requirements.lock"
$engine = Join-Path $Pacchetto "engine"
if (Test-Path $engine) { Remove-Item $engine -Recurse -Force }
$engPkg = Join-Path $engine "removebg"
New-Item -ItemType Directory -Force -Path $engPkg | Out-Null
Copy-Item (Join-Path $Radice "removebg\*.py") $engPkg
# Codice di terze parti (FeyNobg, withoutBG) con le sue licenze, senza le cache di Python.
Copy-Item (Join-Path $Radice "removebg\terzi") $engPkg -Recurse
Get-ChildItem $engPkg -Recurse -Directory -Filter "__pycache__" | Remove-Item -Recurse -Force
foreach ($f in @("catalogo.json", "catalogo.json.sig")) {
    $src = Join-Path $Radice "removebg\$f"
    if (-not (Test-Path $src)) { throw "Manca removebg\$f" }
    Copy-Item $src $engPkg
}
Copy-Item $LockGpu (Join-Path $Runtime "gpu-requirements.lock")

# ---------------------------------------------------------------- .pyc precompilati
if (-not $SenzaPyc) {
    Write-Passo "Precompilazione .pyc (unchecked-hash)"
    # unchecked-hash: il .pyc vale senza confrontare data e dimensione del .py, che un
    # installer puo' non conservare (il cabinet dell'MSI le arrotondava a 2 s). Python non
    # riscrive niente nella cartella del programma.
    & $PyExe -I -m compileall -q -j 0 --invalidation-mode unchecked-hash $CpuDir $engine | Out-Null
    if ($LASTEXITCODE -ne 0) { Write-Host "  (alcuni file non compilano: restano solo .py, li compila Python quando servono)" -ForegroundColor DarkGray }
}

# ---------------------------------------------------------------- verifica minima
Write-Passo "Verifica: import dei moduli del motore"
$prova = "import sys; import torch, torchvision, onnxruntime, cv2, numpy, scipy, skimage, numba, pymatting, transformers, timm, kornia, piexif, psutil, pip, removebg; " +
         "import removebg.terzi.nobg, removebg.terzi.withoutbg; " +
         "assert 'site' not in sys.modules, 'site importato'; " +
         "assert hasattr(cv2, 'ximgproc'), 'cv2 senza ximgproc'; " +
         "import glob, os, io; from PIL import Image; " +
         "assert not glob.glob(os.path.join(os.path.dirname(cv2.__file__), 'opencv_videoio_ffmpeg*.dll')), 'FFmpeg ancora in cv2'; " +
         "a = numpy.zeros((8, 8, 3), numpy.uint8); a[2:6, 2:6] = 200; " +
         "[cv2.imdecode(cv2.imencode(e, a)[1], cv2.IMREAD_UNCHANGED).shape == (8, 8, 3) or sys.exit('cv2 non scrive/legge ' + e) for e in ('.jpg', '.png', '.webp', '.tiff')]; " +
         "[Image.open(io.BytesIO(cv2.imencode(e, a)[1].tobytes())).load() for e in ('.jpg', '.png', '.webp', '.tiff')]; " +
         "import re; vc = [m.path for m in psutil.Process().memory_maps() if re.match(r'(vcruntime140|msvcp140|vcomp140)[^\\\\]*\.dll$', os.path.basename(m.path), re.I)]; " +
         "fuori = [p for p in vc if os.path.dirname(p).lower() != os.path.join(os.environ['SystemRoot'], 'System32').lower() and not os.path.dirname(p).lower().endswith('.libs')]; " +
         "assert vc and not fuori, 'DLL VC++ non di sistema: %r' % (fuori or 'nessuna caricata'); " +
         "print('DLL VC++ caricate:', sorted(set(os.path.basename(p).lower() for p in vc))); " +
         "print('python', sys.version.split()[0], 'torch', torch.__version__, 'onnxruntime', onnxruntime.__version__, onnxruntime.get_available_providers())"
Push-Location $engine
try { Invoke-Nativo $PyExe @("-P", "-c", $prova) "Import dei moduli dal runtime" } finally { Pop-Location }

# Nessuna DLL del runtime C++ nel pacchetto, tranne le copie con nome cambiato (msvcp140-<hash>.dll)
# che delvewheel mette dentro le ruote di numpy e llvmlite e che le loro estensioni caricano per quel
# nome: sono parte delle ruote, non le aggiunge questo script (THIRD-PARTY-NOTICES.md).
$vcNelPacchetto = @(Get-ChildItem $Runtime, $engine -Recurse -File | Where-Object {
    $_.Name -match $VcPin.nomi_dll -and -not ($_.Name -match $VcPin.eccezione_ruote -and $_.Directory.Name -like "*.libs") })
if ($vcNelPacchetto.Count) { throw "DLL del runtime C++ nel pacchetto: $(($vcNelPacchetto | ForEach-Object { $_.FullName }) -join ', ')" }

$mb = [math]::Round((Get-ChildItem $Runtime -Recurse -File | Measure-Object -Sum Length).Sum / 1MB)
$n = (Get-ChildItem $Runtime -Recurse -File).Count
Write-Passo "Runtime pronto: $Runtime ($mb MB, $n file)"
