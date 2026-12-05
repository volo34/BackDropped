# Secondo passaggio: a piena risoluzione misura TUTTI i tile, non un campione.
# Motivo: con 3 tile equispaziati la stima tempo_tile x n_tiles ha sbagliato di
# 2.05x su ppm_08 e di 0.71x su ppm_04 -- in direzioni opposte. Il costo per tile
# e' troppo eterogeneo perche' un campione lo rappresenti, quindi l'attribuzione
# per stadio a piena risoluzione va fatta sulla popolazione intera.
# L'alpha grezzo e' gia' in cache dalla scala precedente: nessuna inferenza.
# ASCII puro (trappola nota 2 di STATO.md).

$ErrorActionPreference = "Continue"
Set-Location $PSScriptRoot

$py = ".\.venv\Scripts\python.exe"
$ppm08 = "input_bigres\ppm_08_49020513826_d8fffe604d_o.png"
$ppm04 = "input_bigres\ppm_04_27378578609_9fb95e6d18_o.png"

$jobs = @(
    @{ img = $ppm08; model = "birefnet_matting" },
    @{ img = $ppm04; model = "birefnet_matting" },
    @{ img = $ppm08; model = "birefnet_hr_matting" },
    @{ img = $ppm04; model = "birefnet_hr_matting" }
)

foreach ($j in $jobs) {
    $stem = [System.IO.Path]::GetFileNameWithoutExtension($j.img)
    $log = "results\cf_logs\alltiles_$($stem)_$($j.model).log"
    Write-Output "=== TUTTI I TILE: $stem / $($j.model) -> $log ==="
    # --max-window-gb 0 salta la finestra unica: l'ha gia' misurata la scala
    # precedente, qui interessa solo la somma sui tile contro il tempo reale.
    & $py profile_cf.py --image $j.img --model $j.model --max-pixels 0 `
        --tiles 0 --max-window-gb 0 --out results/cf_alltiles | Tee-Object $log
    Write-Output "    exit code $LASTEXITCODE"
}
Write-Output "=== FINITO ALLTILES ==="
