<#
    Costruisce il Setup per utente (Fase 5) in <Lavoro>\setup\<AppId>-Setup-<Versione>.exe:

      1. legge l'identita' da installer\identita.iss e la confronta col lato app
         (controlla-identita.ps1); controlla che il runtime abbia Python e che il motore in
         <Pacchetto>\engine\removebg sia uguale a removebg\ del repo (se no: rilanciare
         prepara-runtime.ps1);
      2. pubblica l'app (Release x64; .NET self-contained, Windows App SDK framework-dependent) in
         <Pacchetto>\app con la versione data e controlla che l'exe pubblicato abbia nome,
         ProductName e versione giusti e che app\shell\ contenga solo le DLL dell'elenco RbShellDll
         del .csproj;
      3. toglie dal pacchetto le cache di numba (*.nbi, *.nbc) rimaste da prove locali;
      4. si ferma se nel pacchetto ci sono componenti Microsoft che non si ridistribuiscono (Fase 5b):
         DLL del runtime C++ (nomi in vc-redist.json) o binari del Windows App SDK (in app\ sono
         ammessi solo l'exe, le DLL .NET e le poche DLL native dell'elenco nel codice);
      5. controlla che versioni minime e famiglie dei pacchetti in windows-app-runtime.json siano
         quelle del pacchetto NuGet Microsoft.WindowsAppSDK.Runtime usato dal publish (Fase 5c);
         riscarica in <Lavoro>\scaricati gli installer dei prerequisiti (windows-app-runtime.json,
         vc-redist.json) e ricontrolla sha256, firma Microsoft e dimensione: un URL non piu' valido
         si vede qui, non dal primo utente;
      6. compila installer\BackDropped.iss con ISCC (Inno Setup 6.6 o successivo), con i
         prerequisiti da argomenti-prerequisiti.ps1.

    runtime\ ed engine\ li prepara prima build\prepara-runtime.ps1 nella stessa <Pacchetto>.

        .\build\prepara-runtime.ps1
        .\build\costruisci-setup.ps1 -Versione 0.1.0
        .\build\costruisci-setup.ps1 -Versione 0.1.0 -ProvaPrerequisiti

    -ProvaPrerequisiti: Setup di sviluppo <AppId>-Setup-<Versione>-prova-prerequisiti.exe con sei
    interruttori: /FINGI_MANCANTI=1 fa risultare mancanti i prerequisiti, /FINGI_DDLM=1 fa come su
    Windows 10 con framework e Main del runtime ma senza DDLM (manca solo il runtime; uno dei due
    serve agli altri quattro),
    /FINGI_SENZA_RETE=1 scarica da un indirizzo che non esiste, /FINGI_HTTP_ERRORE=1 da un indirizzo
    di Microsoft che risponde 404, /FINGI_HASH_ERRATO=1 si aspetta uno sha256 sbagliato e
    /FINGI_FILE_CAMBIATO=1 prova a sovrascrivere e cancellare l'installer scaricato dopo averlo
    bloccato (deve essere rifiutato). Gli installer scaricati non si eseguono mai e il Setup si ferma
    prima di copiare i file. Serve solo a provare e catturare le pagine dei prerequisiti: non si
    pubblica.

    ISCC.exe si cerca in quest'ordine: variabile d'ambiente ISCC_PATH (il file ISCC.exe o la sua
    cartella), D:\Tools\InnoSetup6, le cartelle di Programmi, la voce di Inno Setup 6 in App
    installate (HKCU e HKLM). In CI lo installa build\installa-inno-setup.ps1.

    Compressione: lzma2/ultra64 solida con 4 thread (-Compressione, -ThreadLzma per provarne
    altre). Misure di T7 sul pacchetto 0.1.1 (1,59 GB, 28.772 file; solo ISCC, PC con 12 thread):
      lzma2/normal  4 thread   77 s  343,1 MB
      lzma2/max     8 thread   89 s  326,0 MB
      lzma2/max     1 thread  261 s  323,4 MB
      lzma2/ultra64 4 thread  163 s  313,1 MB   <- scelta: la piu' piccola, tempo accettabile
    (l'MSI di WiX era ~380 MB in ~12 minuti). Per decomprimere ultra64 servono ~65 MB di memoria.

    Identita' (AppId, NomeApp, NomeExe, Produttore, GuidSetup): solo in installer\identita.iss,
    nessun parametro qui. Cambiare nome all'app, lato pacchetto = cambiare quel file.

    Script ASCII puro, compatibile con Windows PowerShell 5.1 (lo usa anche la CI).
#>
[CmdletBinding()]
param(
    [string]$Versione = "0.1.0",
    [string]$Pacchetto = "",
    [string]$Lavoro = "",
    [string]$Compressione = "lzma2/ultra64",
    [int]$ThreadLzma = 4,
    [switch]$ProvaPrerequisiti
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

# In Windows PowerShell 5.1 $PSScriptRoot non vale nei default dei parametri: si completano qui.
if (-not $Lavoro) { $Lavoro = Join-Path $PSScriptRoot "out" }
if (-not $Pacchetto) { $Pacchetto = Join-Path $Lavoro "pacchetto" }
# Percorsi assoluti rispetto alla cartella corrente di PowerShell (dotnet e ISCC non la conoscono).
$Lavoro = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Lavoro)
$Pacchetto = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Pacchetto)
$Radice = Split-Path $PSScriptRoot -Parent
$Progetto = Join-Path $Radice "app\BackDropped\BackDropped.csproj"
$Script = Join-Path $Radice "installer\BackDropped.iss"
$ControllaIdentita = Join-Path $PSScriptRoot "controlla-identita.ps1"
$AppDir = Join-Path $Pacchetto "app"
$SetupDir = Join-Path $Lavoro "setup"
$Inizio = Get-Date

function Write-Passo([string]$testo) { Write-Host ("[{0:mm\:ss}] {1}" -f ((Get-Date) - $Inizio), $testo) -ForegroundColor Cyan }

function Invoke-Nativo([string]$Exe, [string[]]$Argomenti, [string]$Cosa) {
    & $Exe @Argomenti
    if ($LASTEXITCODE -ne 0) { throw "$Cosa non riuscito (exit $LASTEXITCODE)" }
}

# ISCC.exe di Inno Setup 6. La versione minima (6.6, WizardStyle "modern dynamic") la controlla
# BackDropped.iss con #error: i file di Inno non hanno una versione leggibile nelle proprieta'.
function Find-Iscc {
    $candidati = New-Object System.Collections.Generic.List[string]
    if ($env:ISCC_PATH) {
        if (Test-Path $env:ISCC_PATH -PathType Container) { $candidati.Add((Join-Path $env:ISCC_PATH "ISCC.exe")) }
        else { $candidati.Add($env:ISCC_PATH) }
    }
    # In CI (GitHub Actions o CI impostata) niente ripieghi: l'immagine del runner ha gia' un Inno
    # Setup in Programmi, di una versione qualsiasi. Serve ISCC_PATH (lo scrive
    # installa-inno-setup.ps1) e la versione deve essere quella di build\inno-setup.json; il
    # numero lo porta unins000.exe accanto a ISCC.exe (ISCC.exe non ha una versione leggibile).
    if ($env:GITHUB_ACTIONS -or $env:CI) {
        if (-not $candidati.Count -or -not (Test-Path $candidati[0] -PathType Leaf)) {
            throw "In CI serve ISCC_PATH con l'ISCC.exe installato da build\installa-inno-setup.ps1 (ora: '$env:ISCC_PATH')."
        }
        $pin = (Get-Content (Join-Path $PSScriptRoot "inno-setup.json") -Raw -Encoding UTF8 | ConvertFrom-Json).versione
        $unins = Join-Path (Split-Path $candidati[0] -Parent) "unins000.exe"
        $v = if (Test-Path $unins) { ((Get-Item $unins).VersionInfo.ProductVersion -replace "[^0-9.]", "") } else { "sconosciuta" }
        if ($v -ne $pin) { throw "In CI ISCC deve essere Inno Setup $pin (build\inno-setup.json); $($candidati[0]) e' $v." }
        return $candidati[0]
    }
    $candidati.Add("D:\Tools\InnoSetup6\ISCC.exe")
    foreach ($pf in @($env:ProgramFiles, ${env:ProgramFiles(x86)}, (Join-Path $env:LOCALAPPDATA "Programs"))) {
        if ($pf) { $candidati.Add((Join-Path $pf "Inno Setup 6\ISCC.exe")) }
    }
    foreach ($radiceReg in @("HKCU:", "HKLM:")) {
        foreach ($vista in @("SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", "SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall")) {
            $k = Get-ItemProperty "$radiceReg\$vista\Inno Setup 6_is1" -ErrorAction SilentlyContinue
            if ($k -and $k.InstallLocation) { $candidati.Add((Join-Path $k.InstallLocation "ISCC.exe")) }
        }
    }
    foreach ($c in $candidati) { if (Test-Path $c -PathType Leaf) { return $c } }
    throw ("ISCC.exe di Inno Setup 6 non trovato (cercato in: $($candidati -join '; ')). " +
           "Installa Inno Setup 6 (https://jrsoftware.org/isdl.php, oppure build\installa-inno-setup.ps1) o imposta ISCC_PATH.")
}

# ---------------------------------------------------------------- controlli
if ($Versione -notmatch '^\d+\.\d+\.\d+$') { throw "Versione non valida: '$Versione' (serve X.Y.Z, per esempio 0.1.0)" }
$Id = & $ControllaIdentita -Radice $Radice
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw "dotnet non trovato: serve l'SDK .NET 10" }
$Iscc = Find-Iscc
Write-Host "  ISCC: $Iscc"
foreach ($f in @("runtime\python\python.exe", "runtime\gpu-requirements.lock", "engine\removebg\__main__.py")) {
    if (-not (Test-Path (Join-Path $Pacchetto $f))) { throw "Manca $(Join-Path $Pacchetto $f): lancia prima build\prepara-runtime.ps1" }
}
# Prerequisiti Microsoft (Fase 5b): non stanno nel pacchetto, il Setup li scarica.
$vc = Get-Content (Join-Path $PSScriptRoot "vc-redist.json") -Raw -Encoding UTF8 | ConvertFrom-Json
$war = Get-Content (Join-Path $PSScriptRoot "windows-app-runtime.json") -Raw -Encoding UTF8 | ConvertFrom-Json
# Il motore nel pacchetto deve essere quello del repo: prepara-runtime.ps1 lo copia una volta e i
# .pyc (unchecked-hash) non si accorgono dei .py cambiati. Si confrontano i contenuti dei .py e del
# catalogo firmato, piu' tutto terzi\ (codice e licenze, senza le cache di Python): gli stessi file
# che copia prepara-runtime.ps1.
$motoreRepo = Join-Path $Radice "removebg"
$motorePacchetto = Join-Path $Pacchetto "engine\removebg"
$diversi = New-Object System.Collections.Generic.List[string]
function Get-FileMotore([string]$radice) {
    $cima = @(Get-ChildItem $radice -File | Where-Object { $_.Extension -eq ".py" -or $_.Name -like "catalogo.json*" } | ForEach-Object { $_.Name })
    $terzi = Join-Path $radice "terzi"
    $sotto = @()
    if (Test-Path $terzi) {
        $sotto = @(Get-ChildItem $terzi -File -Recurse | Where-Object { $_.Extension -ne ".pyc" -and $_.FullName -notmatch '\\__pycache__\\' } |
            ForEach-Object { $_.FullName.Substring($radice.Length).TrimStart('\') })
    }
    return @($cima + $sotto)
}
$nomiRepo = @(Get-FileMotore $motoreRepo)
$nomiPacchetto = @(Get-FileMotore $motorePacchetto)
foreach ($n in $nomiRepo) {
    $p = Join-Path $motorePacchetto $n
    if (-not (Test-Path $p)) { $diversi.Add("$n (manca nel pacchetto)") }
    elseif ((Get-FileHash (Join-Path $motoreRepo $n) -Algorithm SHA256).Hash -ne (Get-FileHash $p -Algorithm SHA256).Hash) { $diversi.Add($n) }
}
foreach ($n in $nomiPacchetto) { if ($nomiRepo -notcontains $n) { $diversi.Add("$n (non c'e' piu' nel repo)") } }
if ($diversi.Count) {
    throw "Il motore in $motorePacchetto non e' aggiornato rispetto a removebg\ del repo ($($diversi -join ', ')): rilancia build\prepara-runtime.ps1."
}
if (Test-Path (Join-Path $Pacchetto "runtime\gpu")) { throw "$Pacchetto\runtime\gpu esiste: il supporto NVIDIA non va nel Setup (togli la cartella)" }
# dotnet publish di questa app fallisce se la cartella di destinazione contiene un apostrofo
# (succede con un profilo come C:\Users\Nome D'Altro\...): meglio dirlo subito e chiaramente.
if ($AppDir.Contains("'")) {
    throw "La cartella di publish contiene un apostrofo ($AppDir) e dotnet publish non la gestisce: usa -Lavoro o -Pacchetto con un percorso senza apostrofi."
}

# Publish; alla fine, anche se qualcosa fallisce, si spengono i server di build di dotnet
# (-nodeReuse:false evita gia' i nodi di MSBuild che restano accesi).
try {
    # ---------------------------------------------------------------- publish dell'app
    # La cartella di publish si toglie prima: dentro c'e' solo cio' che porta questo publish.
    Write-Passo "Publish dell'app $Versione (Release x64, .NET self-contained, Windows App SDK framework-dependent) in $AppDir"
    if (Test-Path $AppDir) { Remove-Item $AppDir -Recurse -Force }
    Invoke-Nativo "dotnet" @("publish", $Progetto, "-c", "Release", "-p:Platform=x64", "-r", "win-x64",
        "--self-contained", "true", "-p:Version=$Versione", "-p:PublishDir=$AppDir", "-nodeReuse:false") "dotnet publish dell'app"
} finally {
    & dotnet build-server shutdown | Out-Null
}

# Il target PublishWinUIAndShellFiles del .csproj copia .xbf, .pri, Assets\ e shell\: si controlla.
$base = [IO.Path]::GetFileNameWithoutExtension($Id.NomeExe)
# Il nome della DLL dell'estensione non si scrive a mano: e' la costante ExtensionFileName
# che l'app usa per registrarla (app\BackDropped.Core\ShellRegistration.cs).
$srCs = Get-Content (Join-Path $Radice "app\BackDropped.Core\ShellRegistration.cs") -Raw -Encoding UTF8
$mDll = [regex]::Match($srCs, 'ExtensionFileName\s*=\s*"([^"]+)"')
if (-not $mDll.Success) { throw "Non trovo ExtensionFileName in ShellRegistration.cs: serve per controllare shell\<dll> nel publish" }
$dllEstensione = $mDll.Groups[1].Value
foreach ($f in @($Id.NomeExe, "$base.pri", "shell\$dllEstensione",
                 "Assets\AppIcon.ico", "removebg\catalogo.json")) {
    if (-not (Test-Path (Join-Path $AppDir $f))) { throw "Publish incompleto: manca app\$f" }
}
# In app\shell\ solo le DLL dell'elenco RbShellDll del .csproj (lo stesso che usa la copia):
# un residuo delle cartelle bin (una DLL del nome vecchio) non deve arrivare agli utenti.
[xml]$xc = Get-Content $Progetto -Raw -Encoding UTF8
$attese = @($xc.SelectNodes("/Project/ItemGroup/RbShellDll") | ForEach-Object { $_.GetAttribute("Include") -split ';' } |
    ForEach-Object { $_.Trim() } | Where-Object { $_ })
if (-not $attese.Count) { throw "Non trovo l'elenco RbShellDll nel .csproj dell'app: serve per controllare app\shell\" }
if ($attese -notcontains $dllEstensione) { throw "L'elenco RbShellDll del .csproj non contiene $dllEstensione (ExtensionFileName)" }
$inShell = @(Get-ChildItem (Join-Path $AppDir "shell") -Recurse -File | ForEach-Object { $_.FullName.Substring((Join-Path $AppDir "shell").Length + 1) })
$estranei = @($inShell | Where-Object { $attese -notcontains $_ })
$assenti = @($attese | Where-Object { $inShell -notcontains $_ })
if ($estranei.Count -or $assenti.Count) {
    throw "app\shell\ diversa dall'elenco RbShellDll del .csproj (in piu': $($estranei -join ', '); mancano: $($assenti -join ', ')). Pulisci le cartelle bin dell'estensione o aggiorna l'elenco."
}
Write-Host "  app\shell\: $($inShell -join ', ')"
# L'exe pubblicato deve avere il nome e il ProductName dell'identita'.
& $ControllaIdentita -Radice $Radice -CartellaApp $AppDir | Out-Null
$verExe = (Get-Item (Join-Path $AppDir $Id.NomeExe)).VersionInfo.ProductVersion
if (-not $verExe.StartsWith($Versione)) { throw "$($Id.NomeExe) ha la versione $verExe, attesa $Versione" }

# ---------------------------------------------------------------- pulizia del pacchetto
Write-Passo "Pulizia delle cache di numba e dei log"
# numba (pymatting, cache=True) le scrive accanto ai .py alla prima elaborazione "massima" se
# manca NUMBA_CACHE_DIR: se una prova locale le ha lasciate, non devono finire nel Setup.
$cache = @(Get-ChildItem $Pacchetto -Recurse -File -Include "*.nbi", "*.nbc")
$cache | Remove-Item -Force
if ($cache.Count) { Write-Host "  tolti $($cache.Count) file di cache di numba" }
Remove-Item (Join-Path $AppDir "logs") -Recurse -Force -ErrorAction SilentlyContinue

# ---------------------------------------------------------------- componenti Microsoft (Fase 5b)
# Windows App SDK e Visual C++ Redistributable sono prerequisiti che il Setup scarica da Microsoft:
# nel pacchetto non deve comparirne nessun file.
Write-Passo "Controllo: niente componenti Microsoft che non si ridistribuiscono"
$tutti = @(Get-ChildItem $Pacchetto -Recurse -File)
# Runtime C++ ovunque, tranne le copie con nome cambiato che delvewheel mette nelle ruote (numpy.libs,
# llvmlite.libs) e che le loro estensioni caricano per quel nome (THIRD-PARTY-NOTICES.md).
$vietati = @($tutti | Where-Object {
    $_.Name -match $vc.nomi_dll -and -not ($_.Name -match $vc.eccezione_ruote -and $_.Directory.Name -like "*.libs") })
# In app\: niente risorse del Windows App SDK (.winmd, .mui, .pri che non sono dell'app) e come
# binari nativi solo l'exe, il runtime .NET (MIT) e il bootstrapper del Windows App Runtime, che
# un'app framework-dependent deve avere accanto all'exe. Tutto il resto (le DLL native di WinUI,
# WebView2, Windows ML, DWriteCore...) arriva dal runtime installato o non serve.
$nativiAmmessi = '^(' + [regex]::Escape([IO.Path]::GetFileNameWithoutExtension($Id.NomeExe)) + '\.exe|createdump\.exe|' +
    'coreclr|clrjit|clrgc|clrgcexp|clretwrc|hostfxr|hostpolicy|mscordaccore(_[\w.]+)?|mscordbi|mscorrc|msquic|' +
    'System\.[\w.]+\.Native|Microsoft\.DiaSymReader\.Native\.\w+|Microsoft\.WindowsAppRuntime\.Bootstrap)(\.dll)?$'
$vietati += @($tutti | Where-Object { $_.FullName.StartsWith($AppDir + "\") } | Where-Object {
    if ($_.Extension -in ".winmd", ".mui") { return $true }
    if ($_.Extension -eq ".pri") { return $_.Name -ne "$base.pri" }
    if ($_.Extension -notin ".dll", ".exe") { return $false }
    if ($_.Name -match $nativiAmmessi) { return $false }
    try { [void][Reflection.AssemblyName]::GetAssemblyName($_.FullName); return $false } catch { return $true }
})
if ($vietati.Count) {
    throw ("Nel pacchetto ci sono componenti Microsoft che non si ridistribuiscono (Fase 5b): " +
           "$(($vietati | ForEach-Object { $_.FullName.Substring($Pacchetto.Length + 1) }) -join ', '). " +
           "Toglili dal publish (elenco _RbMicrosoftNonUsati del .csproj) o da prepara-runtime.ps1.")
}
Write-Host "  nessuno ($($tutti.Count) file controllati)"

# ---------------------------------------------------------------- prerequisiti
# Versioni minime e famiglie dei pacchetti del runtime (Fase 5c): devono essere quelle del pacchetto
# NuGet Microsoft.WindowsAppSDK.Runtime con cui e' stata appena pubblicata l'app
# (WindowsAppSDK-VersionInfo.json), altrimenti il Setup controllerebbe un runtime e il bootstrapper
# dell'app ne cercherebbe un altro. Il DDLM ha la versione nel nome: cambia a ogni aggiornamento.
$assets = Get-Content (Join-Path $Radice "app\BackDropped\obj\project.assets.json") -Raw -Encoding UTF8 | ConvertFrom-Json
$libRuntime = @($assets.libraries.PSObject.Properties | Where-Object { $_.Name -like "Microsoft.WindowsAppSDK.Runtime/*" })
if ($libRuntime.Count -ne 1) { throw "project.assets.json: atteso un solo Microsoft.WindowsAppSDK.Runtime, trovati $($libRuntime.Count)" }
$infoRuntime = $null
foreach ($cartella in $assets.packageFolders.PSObject.Properties.Name) {
    $f = Join-Path (Join-Path $cartella $libRuntime[0].Value.path) "WindowsAppSDK-VersionInfo.json"
    if (Test-Path $f) { $infoRuntime = Get-Content $f -Raw -Encoding UTF8 | ConvertFrom-Json; break }
}
if (-not $infoRuntime) { throw "WindowsAppSDK-VersionInfo.json di $($libRuntime[0].Name) non trovato nelle cartelle dei pacchetti NuGet" }
$attesi = [ordered]@{
    "versione_minima"           = @($war.versione_minima, $infoRuntime.Runtime.Version.DotQuadNumber)
    "versione_minima_singleton" = @($war.versione_minima_singleton, $infoRuntime.Runtime.VersionSingleton.String)
    "pacchetti.framework"       = @($war.pacchetti.framework, $infoRuntime.Runtime.Packages.Framework.PackageFamilyName)
    "pacchetti.main"            = @($war.pacchetti.main, $infoRuntime.Runtime.Packages.Main.PackageFamilyName)
    "pacchetti.singleton"       = @($war.pacchetti.singleton, $infoRuntime.Runtime.Packages.Singleton.PackageFamilyName)
    "pacchetti.ddlm_x64"        = @($war.pacchetti.ddlm_x64, $infoRuntime.Runtime.Packages.DDLM.X64.PackageFamilyName)
}
foreach ($k in $attesi.Keys) {
    if ("$($attesi[$k][0])" -ne "$($attesi[$k][1])") {
        throw "windows-app-runtime.json: $k = '$($attesi[$k][0])', ma $($libRuntime[0].Name) dice '$($attesi[$k][1])'. Aggiorna il .json."
    }
}
Write-Host "  windows-app-runtime.json uguale a $($libRuntime[0].Name) (versioni minime e famiglie, DDLM compreso)"

# Gli installer che il Setup scarichera': si riscaricano qui (una volta, poi restano in scaricati) e
# si ricontrollano sha256 e firma, cosi' un URL non piu' valido o un file cambiato fermano la build.
Write-Passo "Prerequisiti: Windows App Runtime $($war.versione) e Visual C++ Redistributable $($vc.versione)"
$Scaricati = Join-Path $Lavoro "scaricati"
foreach ($p in @(
    @{ Url = $war.url; Sha = $war.sha256; Voce = "windows-app-runtime-$($war.versione)"; Nome = "WindowsAppRuntimeInstall-x64.exe"; MB = $war.dimensione_mb },
    @{ Url = $vc.url; Sha = $vc.sha256; Voce = "vc_redist-$($vc.versione)"; Nome = "vc_redist.x64.exe"; MB = $vc.dimensione_mb })) {
    $dir = Join-Path $Scaricati $p.Voce
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $file = Join-Path $dir $p.Nome
    if (-not (Test-Path $file) -or (Get-FileHash $file -Algorithm SHA256).Hash -ne $p.Sha.ToUpperInvariant()) {
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -UseBasicParsing -Uri $p.Url -OutFile $file
    }
    $h = (Get-FileHash $file -Algorithm SHA256).Hash
    if ($h -ne $p.Sha.ToUpperInvariant()) { Remove-Item $file -Force; throw "$($p.Nome) da $($p.Url): sha256 $h, atteso $($p.Sha). Aggiorna il file .json del prerequisito." }
    $firma = Get-AuthenticodeSignature -FilePath $file
    if ($firma.Status -ne "Valid" -or $firma.SignerCertificate.Subject -notmatch "O=Microsoft Corporation") {
        throw "$($p.Nome): firma non valida o non di Microsoft ($($firma.Status), $($firma.SignerCertificate.Subject))"
    }
    $mbVeri = [math]::Round((Get-Item $file).Length / 1MB)
    if ([math]::Abs($mbVeri - $p.MB) -gt 2) { throw "$($p.Nome) pesa $mbVeri MB, il .json dice $($p.MB): aggiorna dimensione_mb (si vede nella pagina Pronto)." }
    Write-Host "  $($p.Nome): sha256 e firma Microsoft verificati, $mbVeri MB"
}

# ---------------------------------------------------------------- Setup
# L'identita' non si passa: BackDropped.iss la include da identita.iss.
Write-Passo "Setup con Inno Setup ($Compressione, $ThreadLzma thread)"
New-Item -ItemType Directory -Force -Path $SetupDir | Out-Null
$suffisso = if ($ProvaPrerequisiti) { "-prova-prerequisiti" } else { "" }
$setup = Join-Path $SetupDir "$($Id.AppId)-Setup-$Versione$suffisso.exe"
Remove-Item $setup -Force -ErrorAction SilentlyContinue
$t = [Diagnostics.Stopwatch]::StartNew()
# L'uscita intera di ISCC (una riga per ognuno dei 28.000 file) va in iscc.log; a schermo solo
# avvisi ed errori. Start-Process: in Windows PowerShell 5.1 lo stderr di un exe con 2>&1
# diventerebbe un errore di PowerShell.
$logIscc = Join-Path $SetupDir "iscc.log"
$errIscc = Join-Path $SetupDir "iscc.err.log"
$argIscc = @("/DVersione=$Versione", "/DPacchetto=$Pacchetto", "/DCompressione=$Compressione", "/DThreadLzma=$ThreadLzma") +
    @(& (Join-Path $PSScriptRoot "argomenti-prerequisiti.ps1")) +
    @(if ($ProvaPrerequisiti) { "/DProvaPrerequisiti=1" }) +
    @("/O$SetupDir", $Script) | ForEach-Object { '"' + $_ + '"' }
$p = Start-Process -FilePath $Iscc -ArgumentList $argIscc -NoNewWindow -Wait -PassThru `
    -RedirectStandardOutput $logIscc -RedirectStandardError $errIscc
$t.Stop()
$righe = @(Get-Content $logIscc, $errIscc -Encoding UTF8 -ErrorAction SilentlyContinue)
# Avvisi ed errori di ISCC iniziano con "Warning:" / "Error" (le righe "Compressing:" no, anche se
# un file si chiama test_warnings.py).
$avvisi = @($righe | Where-Object { $_ -match '^\s*(Warning|Error)\b' })
$avvisi | ForEach-Object { Write-Host "  $_" -ForegroundColor Yellow }
Write-Host "  avvisi di ISCC: $($avvisi.Count)"
if ($p.ExitCode -ne 0) {
    $righe | Select-Object -Last 15 | ForEach-Object { Write-Host "  $_" }
    throw "Compilazione del Setup non riuscita (exit $($p.ExitCode)), uscita completa in $logIscc"
}
if (-not (Test-Path $setup)) { throw "Setup non trovato: $setup" }

$mb = [math]::Round((Get-Item $setup).Length / 1MB, 1)
$sha = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Passo ("Setup pronto: $setup ($mb MB, compilazione {0:N0} s)" -f $t.Elapsed.TotalSeconds)
Write-Host "  sha256 $sha"
