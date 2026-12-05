# Esegue la scala di risoluzioni CRESCENTE del profiler di cf, in sequenza.
# Crescente per due motivi: ogni stadio da' una pendenza e non un punto solo, e un
# MemoryError sulla finestra unica a piena risoluzione non uccide il lavoro fatto.
# Un run per riga, ognuno con il suo log: se uno cede, gli altri restano.
# ASCII puro (trappola nota 2 di STATO.md: gli .ps1 non UTF-8 si rompono in CP1252).

$ErrorActionPreference = "Continue"
Set-Location $PSScriptRoot
New-Item -ItemType Directory -Force results\cf_logs | Out-Null

$py = ".\.venv\Scripts\python.exe"
$ppm08 = "input_bigres\ppm_08_49020513826_d8fffe604d_o.png"
$ppm04 = "input_bigres\ppm_04_27378578609_9fb95e6d18_o.png"

$jobs = @(
    @{ img = $ppm08; model = "birefnet_matting";    probe = $true  },
    @{ img = $ppm04; model = "birefnet_matting";    probe = $false },
    @{ img = $ppm08; model = "birefnet_hr_matting"; probe = $false },
    @{ img = $ppm04; model = "birefnet_hr_matting"; probe = $false }
)

foreach ($j in $jobs) {
    $stem = [System.IO.Path]::GetFileNameWithoutExtension($j.img)
    foreach ($mp in 2000000, 4000000, 8000000, 0) {
        $log = "results\cf_logs\$($stem)_$($j.model)_mp$mp.log"
        Write-Output "=== $stem / $($j.model) / max-pixels=$mp -> $log ==="
        $pyArgs = @("profile_cf.py", "--image", $j.img, "--model", $j.model,
                    "--max-pixels", "$mp")
        # Il probe (area vs incerti) e' lo stesso esperimento a ogni risoluzione:
        # basta farlo una volta, a piena risoluzione, sul primo modello.
        if ($j.probe -and $mp -eq 0) { $pyArgs += "--probe" }
        & $py $pyArgs | Tee-Object $log
        Write-Output "    exit code $LASTEXITCODE"
    }
}

Write-Output "=== cf_geometry: i 6 punti dati contro il run di riferimento ==="
& $py cf_geometry.py | Tee-Object results\cf_logs\cf_geometry.log
Write-Output "    exit code $LASTEXITCODE"
Write-Output "=== FINITO ==="
