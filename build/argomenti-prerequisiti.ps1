<#
    Argomenti /D... dei prerequisiti Microsoft (Fase 5b) per ISCC e installer\BackDropped.iss, letti
    da build\windows-app-runtime.json e build\vc-redist.json: le versioni, gli URL e gli sha256 stanno
    solo li'. Li usano costruisci-setup.ps1 e il job "setup" della CI.

        $argomenti = & .\build\argomenti-prerequisiti.ps1

    Script ASCII puro, compatibile con Windows PowerShell 5.1.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"
$war = Get-Content (Join-Path $PSScriptRoot "windows-app-runtime.json") -Raw -Encoding UTF8 | ConvertFrom-Json
$vc = Get-Content (Join-Path $PSScriptRoot "vc-redist.json") -Raw -Encoding UTF8 | ConvertFrom-Json
$valori = [ordered]@{
    WarVersione  = $war.versione
    WarMinima    = $war.versione_minima
    WarUrl       = $war.url
    WarSha256    = $war.sha256
    WarMB        = $war.dimensione_mb
    WarFramework = $war.pacchetti.framework
    WarMain      = $war.pacchetti.main
    WarSingleton = $war.pacchetti.singleton
    WarSingletonMinima = $war.versione_minima_singleton
    WarDdlm      = $war.pacchetti.ddlm_x64
    VcMinima     = $vc.versione_minima
    VcUrl        = $vc.url
    VcSha256     = $vc.sha256
    VcMB         = $vc.dimensione_mb
}
foreach ($k in $valori.Keys) {
    $v = "$($valori[$k])"
    # Finiscono dentro stringhe Pascal fra apici e nella riga di comando di ISCC fra virgolette.
    if (-not $v -or $v -match "['""]") { throw "Valore non valido per $k nei file dei prerequisiti: '$v'" }
    "/D$k=$v"
}
