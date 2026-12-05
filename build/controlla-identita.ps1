<#
    Legge l'identita' del pacchetto da installer\identita.iss (l'unico posto del lato installer:
    righe #define Nome "valore") e controlla che coincida con il lato app:

      - AppIdentity.Id e AppIdentity.DisplayName in app\BackDropped.Core\AppIdentity.cs;
      - <Product> e <AssemblyTitle> del .csproj dell'app = NomeApp, nome dell'assembly + .exe = NomeExe;
      - con -CartellaApp: l'exe costruito (cercato anche nelle sottocartelle) si chiama NomeExe e ha
        ProductName = NomeApp.

    Restituisce l'identita' (AppId, NomeApp, NomeExe, Produttore, GuidSetup); al primo scostamento
    si ferma con un errore che dice cosa cambiare. La usano costruisci-setup.ps1, prova-motore.ps1
    e la CI.

        .\build\controlla-identita.ps1 -RichiediAppIdentity
        .\build\controlla-identita.ps1 -CartellaApp build\out\pacchetto\app

    Senza -RichiediAppIdentity un AppIdentity.cs mancante e' solo un avviso (ramo del pacchetto
    prima dell'unione con il lato app); la CI lo richiede sempre.

    Script ASCII puro, compatibile con Windows PowerShell 5.1.
#>
[CmdletBinding()]
param(
    [string]$Radice = "",
    [string]$CartellaApp = "",
    [switch]$RichiediAppIdentity
)

$ErrorActionPreference = "Stop"
if (-not $Radice) { $Radice = Split-Path $PSScriptRoot -Parent }
$Iss = Join-Path $Radice "installer\identita.iss"
$Csproj = Join-Path $Radice "app\BackDropped\BackDropped.csproj"
$AppIdentityCs = Join-Path $Radice "app\BackDropped.Core\AppIdentity.cs"

function Get-Valore([xml]$x, [string]$nome) {
    $n = $x.SelectSingleNode("/Project/PropertyGroup/$nome")
    if ($n -eq $null -or -not $n.InnerText.Trim()) { return $null }
    return $n.InnerText.Trim()
}

# Righe '#define Nome "valore"' di identita.iss (la stessa sintassi che legge Inno Setup).
$def = @{}
foreach ($riga in (Get-Content $Iss -Encoding UTF8)) {
    $m = [regex]::Match($riga, '^\s*#define\s+([A-Za-z]+)\s+"([^"]*)"\s*$')
    if ($m.Success) { $def[$m.Groups[1].Value] = $m.Groups[2].Value.Trim() }
}
$id = [pscustomobject]@{
    AppId      = $def["AppId"]
    NomeApp    = $def["NomeApp"]
    NomeExe    = $def["NomeExe"]
    Produttore = $def["Produttore"]
    GuidSetup  = $def["GuidSetup"]
}
foreach ($p in $id.PSObject.Properties) { if (-not $p.Value) { throw "identita.iss: manca #define $($p.Name) ($Iss)" } }
if ($id.AppId -notmatch '^[A-Za-z][A-Za-z0-9_.-]*$') { throw "identita.iss: AppId '$($id.AppId)' non valido (lettere, cifre, punto, trattino: e' il nome di una cartella)" }
if ($id.NomeExe -notmatch '^[A-Za-z0-9_.-]+\.exe$') { throw "identita.iss: NomeExe '$($id.NomeExe)' non valido" }
if ($id.GuidSetup -notmatch '^[0-9A-Fa-f]{8}-([0-9A-Fa-f]{4}-){3}[0-9A-Fa-f]{12}$') { throw "identita.iss: GuidSetup '$($id.GuidSetup)' non e' un GUID (senza graffe)" }

$errori = @()

# ---------------------------------------------------------------- AppIdentity.cs
if (Test-Path $AppIdentityCs) {
    $cs = Get-Content $AppIdentityCs -Raw -Encoding UTF8
    $mId = [regex]::Match($cs, 'const\s+string\s+Id\s*=\s*"([^"]*)"')
    $mNome = [regex]::Match($cs, 'const\s+string\s+DisplayName\s*=\s*"([^"]*)"')
    if (-not $mId.Success -or -not $mNome.Success) { $errori += "AppIdentity.cs: non trovo le costanti Id e DisplayName ($AppIdentityCs)" }
    else {
        if ($mId.Groups[1].Value -cne $id.AppId) { $errori += "AppIdentity.Id = '$($mId.Groups[1].Value)', identita.iss AppId = '$($id.AppId)'" }
        if ($mNome.Groups[1].Value -cne $id.NomeApp) { $errori += "AppIdentity.DisplayName = '$($mNome.Groups[1].Value)', identita.iss NomeApp = '$($id.NomeApp)'" }
    }
} elseif ($RichiediAppIdentity) {
    $errori += "Manca ${AppIdentityCs}: serve per confrontare l'identita' del pacchetto con quella dell'app"
} else {
    Write-Host "AVVISO: $AppIdentityCs non c'e' (ramo prima dell'unione con il lato app): confronto con AppIdentity saltato" -ForegroundColor Yellow
}

# ---------------------------------------------------------------- .csproj dell'app
[xml]$xc = Get-Content $Csproj -Raw -Encoding UTF8
$assembly = Get-Valore $xc "AssemblyName"
if (-not $assembly) { $assembly = [IO.Path]::GetFileNameWithoutExtension($Csproj) }
if ("$assembly.exe" -ne $id.NomeExe) { $errori += "Il .csproj produce $assembly.exe, identita.iss NomeExe = '$($id.NomeExe)'" }
foreach ($tag in @("Product", "AssemblyTitle")) {
    $v = Get-Valore $xc $tag
    if ($v -cne $id.NomeApp) { $errori += "<$tag> del .csproj = '$v', identita.iss NomeApp = '$($id.NomeApp)'" }
}

# ---------------------------------------------------------------- exe costruito
if ($CartellaApp) {
    $exe = Get-ChildItem $CartellaApp -Recurse -File -Filter $id.NomeExe -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $exe) { $errori += "In $CartellaApp non c'e' $($id.NomeExe)" }
    elseif ($exe.VersionInfo.ProductName -cne $id.NomeApp) {
        $errori += "$($exe.FullName) ha ProductName '$($exe.VersionInfo.ProductName)', identita.iss NomeApp = '$($id.NomeApp)'"
    }
}

if ($errori.Count) {
    throw ("Identita' del pacchetto diversa da quella dell'app:`n  - " + ($errori -join "`n  - ") +
           "`nCambiare nome: installer\identita.iss sul lato pacchetto, AppIdentity.cs e il .csproj sul lato app.")
}
Write-Host "Identita' coerente: $($id.AppId) / '$($id.NomeApp)' / $($id.NomeExe)" -ForegroundColor DarkGray
return $id
