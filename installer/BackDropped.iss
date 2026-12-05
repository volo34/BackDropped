; Setup per utente della Fase 5 (Inno Setup 6.7): niente amministratore, tutto sotto
; %LOCALAPPDATA%\Programs\<AppId> (struttura del contratto: app\, engine\, runtime\), aspetto che
; segue il tema chiaro o scuro di Windows. Si costruisce con build\costruisci-setup.ps1, che prima
; pubblica l'app in <Pacchetto>\app; runtime\ ed engine\ li prepara build\prepara-runtime.ps1.
;
;   ISCC.exe /DVersione=0.1.0 /DPacchetto=<cartella> /O<uscita> installer\BackDropped.iss
;
; Identita' (AppId, NomeApp, NomeExe, Produttore, GuidSetup): solo in identita.iss. Testi scritti
; per BackDropped (inglese e italiano): solo in testi.iss. Tutto ASCII qui: i testi stanno in testi.iss.
;
; Il comportamento e' quello dell'MSI della Fase 5 (provato in T5b), portato senza azioni .NET:
;   - installazione: rileva la NVIDIA, pagina "Accelerazione hardware", file, registro, collegamento, poi
;     BackDropped.exe --register-shell-extension (al massimo 60 s, un errore va solo nel log);
;   - aggiornamento (Setup nuovo sopra la versione installata, stesso GuidSetup): una sola voce in
;     App installate, prima di copiare si tolgono app\, engine\ e runtime\ tranne runtime\gpu; il
;     menu del tasto destro NON si toglie (lo riregistra la fine dell'installazione); versione piu'
;     vecchia di quella installata: si ferma; stessa versione: reinstalla (il "Ripara" dell'MSI);
;   - disinstallazione: --unregister-shell-extension, una domanda (impostazioni e modelli), con Si'
;     --disinstalla-dati --con-modelli, poi via quello che resta nella cartella del programma.
;   - prerequisiti Microsoft (Fase 5b): Windows App Runtime e Visual C++ Redistributable non stanno nel
;     Setup. Si controllano all'avvio; se mancano la pagina "Pronto" lo dice e, cliccando Installa, il
;     Setup li scarica da Microsoft (URL con versione e sha256 fissati in build\windows-app-runtime.json
;     e build\vc-redist.json), installa il Redistributable con la richiesta UAC (e' per tutto il PC) e il
;     runtime per l'utente, poi copia i file. Se qualcosa non va si ferma prima di copiare.
;     Del runtime si controllano framework e Main x64 e, dove il bootstrapper lo usa (sotto Windows 11
;     24H2, quindi anche su Windows 10), il DDLM x64 (Fase 5c); il Singleton solo per completezza.
;     Dopo l'installer i pacchetti si ricontrollano: se ne manca ancora uno il Setup si ferma.
; Riga di comando (anche con /SILENT o /VERYSILENT):
;   /SUPPORTO_NVIDIA=0|1   1 = chiedi all'app di scaricare il supporto NVIDIA, 0 = no; senza, la
;                          scelta e' quella predefinita (si' con una NVIDIA da almeno 6 GB, mai in
;                          un aggiornamento);
;   unins000.exe /DISINSTALLA_DATI=1   elimina anche impostazioni e modelli (in silenzio non si chiede).
; In silenzio i prerequisiti mancanti si scaricano e si installano lo stesso (per il Redistributable
; compare la richiesta UAC, a meno che il Setup non giri gia' come amministratore); se non si puo'
; (niente rete, UAC rifiutata, errore dell'installer) il Setup esce con il codice 7 e il motivo nel log.

#include "identita.iss"

; WizardStyle "modern dynamic" e le immagini PNG a piu' misure vogliono Inno Setup 6.6 o successivo.
#if Ver < EncodeVer(6, 6, 0)
  #error Serve Inno Setup 6.6 o successivo (build\inno-setup.json ha la versione usata dalla CI)
#endif
; Il codice di EseguiApp (TStartupInfo, handle Longint, si.cb = 68) vale solo per un Setup a 32 bit,
; come sono tutti quelli di Inno Setup 6. Inno Setup 7 porta il Setup a 64 bit: ci si ferma qui invece
; di costruire un Setup che sbaglia in silenzio a lanciare l'app.
#if Ver >= EncodeVer(7, 0, 0)
  #error EseguiApp presuppone un Setup a 32 bit (Inno Setup 6): con Inno Setup 7 vanno rivisti TStartupInfo e gli handle
#endif
#ifndef Versione
  #error Manca /DVersione=X.Y.Z: il Setup si costruisce con build\costruisci-setup.ps1
#endif
#ifndef Pacchetto
  #define Pacchetto AddBackslash(SourcePath) + "..\build\out\pacchetto"
#endif
; Prerequisiti Microsoft: li passa build\argomenti-prerequisiti.ps1 (da windows-app-runtime.json e
; vc-redist.json), mai scritti qui.
#if !Defined(WarVersione) || !Defined(WarMinima) || !Defined(WarUrl) || !Defined(WarSha256) || !Defined(WarMB) || \
    !Defined(WarFramework) || !Defined(WarMain) || !Defined(WarSingleton) || !Defined(WarSingletonMinima) || !Defined(WarDdlm) || \
    !Defined(VcMinima) || !Defined(VcUrl) || !Defined(VcSha256) || !Defined(VcMB)
  #error Mancano i prerequisiti (/DWar... /DVc...): il Setup si costruisce con build\costruisci-setup.ps1
#endif
; /DProvaPrerequisiti=1 (costruisci-setup.ps1 -ProvaPrerequisiti): Setup di sviluppo per provare le
; pagine dei prerequisiti senza installare niente; vedi ProvaPrerequisiti nel codice.
#ifdef ProvaPrerequisiti
  #define SuffissoProva "-prova-prerequisiti"
#else
  #define SuffissoProva ""
#endif
; Compressione: lzma2 solida, livello misurato in T7 (vedi costruisci-setup.ps1).
#ifndef Compressione
  #define Compressione "lzma2/ultra64"
#endif
#ifndef ThreadLzma
  #define ThreadLzma "4"
#endif
#define Radice AddBackslash(SourcePath) + ".."
; Sempre "modern dynamic"; /DStileWizard="modern light" serve solo a catturare le pagine in tema
; chiaro su un PC in tema scuro.
#ifndef StileWizard
  #define StileWizard "modern dynamic"
#endif
#define ImmaginiGrandi "immagini\grande-202x386.png,immagini\grande-336x643.png,immagini\grande-430x824.png"
#define ImmaginiPiccole "immagini\piccola-58.png,immagini\piccola-97.png,immagini\piccola-124.png"

[Setup]
AppId={{{#GuidSetup}}
AppName={#NomeApp}
AppVersion={#Versione}
AppPublisher={#Produttore}
VersionInfoVersion={#Versione}
VersionInfoCompany={#Produttore}
; Per utente, senza amministratore, solo Windows x64 (l'app e il runtime sono x64), da Windows 10
; 1809 come l'app (TargetPlatformMinVersion).
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
; Cartella fissa: niente pagina della cartella, niente gruppo di programmi. UsePreviousAppDir=no e
; InitializeWizard (piu' sotto) ignorano anche un /DIR= da riga di comando: alla disinstallazione
; e nell'aggiornamento la pulizia tocca solo %LOCALAPPDATA%\Programs\<AppId>.
DefaultDirName={localappdata}\Programs\{#AppId}
DisableDirPage=yes
UsePreviousAppDir=no
DirExistsWarning=no
DisableProgramGroupPage=yes
DisableWelcomePage=no
; Lingua: quella dell'interfaccia di Windows, senza chiederla. Se non e' fra quelle di [Languages]
; Inno usa la prima, l'inglese (documentazione di Inno Setup, LanguageDetectionMethod).
LanguageDetectionMethod=uilanguage
ShowLanguageDialog=no
; Voce in App installate: nome senza versione (la versione sta nella sua colonna), icona dell'exe.
UninstallDisplayName={#NomeApp}
UninstallDisplayIcon={app}\app\{#NomeExe}
; Segue il tema chiaro o scuro di Windows (letto all'avvio del Setup). Le immagini hanno il fondo
; trasparente: le stesse vanno bene con i due temi (installer\immagini\genera_immagini.py), ma con
; "dynamic" il tema scuro usa le direttive ...DynamicDark, altrimenti torna la scatola di Inno.
WizardStyle={#StileWizard}
WizardImageFile={#ImmaginiGrandi}
WizardImageFileDynamicDark={#ImmaginiGrandi}
WizardSmallImageFile={#ImmaginiPiccole}
WizardSmallImageFileDynamicDark={#ImmaginiPiccole}
SetupIconFile={#Radice}\app\BackDropped\Assets\AppIcon.ico
; Se l'app (o il motore) e' aperta con file da sostituire, la pagina "Preparazione" propone di
; chiuderla (Restart Manager); in silenzio la chiude. Niente riavvio dopo: l'app non si registra
; per il riavvio e una coda interrotta non va ripresa a meta'.
CloseApplications=yes
RestartApplications=no
; Log sempre in %TEMP% (Setup Log ... .txt, Uninstall Log.txt): l'esito dei comandi dell'app ci va.
SetupLogging=yes
UninstallLogging=yes
Compression={#Compressione}
SolidCompression=yes
LZMAUseSeparateProcess=yes
LZMANumBlockThreads={#ThreadLzma}
OutputBaseFilename={#AppId}-Setup-{#Versione}{#SuffissoProva}

[Languages]
; L'inglese per primo: e' il ripiego per le lingue di Windows che non sono qui. I .isl sono quelli
; standard di Inno Setup (Italian.isl e' fra le traduzioni ufficiali installate con Inno).
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "it"; MessagesFile: "compiler:Languages\Italian.isl"

#include "testi.iss"

[Files]
; BeforeInstall su ogni voce: PrimaDellaCopia toglie la versione precedente una volta sola, prima
; del primo file, cioe' dopo che il Restart Manager ha chiuso l'app (in ssInstall sarebbe troppo
; presto: l'app aperta e' ancora viva e i suoi file non si cancellano).
; L'output di publish dell'app, la licenza del programma (GPL-3.0), il suo permesso aggiuntivo
; (sezione 7, componenti Microsoft) e gli avvisi di terze parti: tutti come .txt, che Windows apre
; sempre (per .md spesso non c'e' un programma associato).
Source: "{#Pacchetto}\app\*"; DestDir: "{app}\app"; Flags: ignoreversion recursesubdirs createallsubdirs; BeforeInstall: PrimaDellaCopia
Source: "{#Radice}\LICENSE"; DestDir: "{app}\app"; DestName: "LICENSE.txt"; Flags: ignoreversion; BeforeInstall: PrimaDellaCopia
Source: "{#Radice}\LICENSE-EXCEPTION.md"; DestDir: "{app}\app"; DestName: "LICENSE-EXCEPTION.txt"; Flags: ignoreversion; BeforeInstall: PrimaDellaCopia
Source: "{#Radice}\THIRD-PARTY-NOTICES.md"; DestDir: "{app}\app"; DestName: "THIRD-PARTY-NOTICES.txt"; Flags: ignoreversion; BeforeInstall: PrimaDellaCopia
Source: "{#Pacchetto}\engine\*"; DestDir: "{app}\engine"; Flags: ignoreversion recursesubdirs createallsubdirs; BeforeInstall: PrimaDellaCopia
; Python embeddable (senza DLL VC++: usa il Redistributable di sistema), runtime\cpu e
; gpu-requirements.lock. runtime\gpu non c'e': lo scarica l'app (contratto, "Supporto NVIDIA").
Source: "{#Pacchetto}\runtime\*"; DestDir: "{app}\runtime"; Flags: ignoreversion recursesubdirs createallsubdirs; BeforeInstall: PrimaDellaCopia

[Icons]
; Il lancio senza argomenti apre le Impostazioni. Direttamente nel menu Start, senza sottocartella.
Name: "{userprograms}\{#NomeApp}"; Filename: "{app}\app\{#NomeExe}"; WorkingDir: "{app}\app"; Comment: "{cm:DescrizioneCollegamento}"

[Registry]
; Alla disinstallazione la chiave si toglie intera (anche i valori scritti dall'app e
; SupportoNvidiaRichiesto, scritto dal codice).
Root: HKCU; Subkey: "Software\{#AppId}"; ValueType: string; ValueName: "InstallDir"; ValueData: "{app}\"; Flags: uninsdeletekey

[Code]
const
  // Classe "Display" dei driver: una sottochiave 0000, 0001, ... per scheda video.
  ClasseSchedeVideo = 'SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}';
  // Voce in App installate scritta da Inno Setup (per utente: HKCU).
  ChiaveDisinstallazione = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{' + '{#GuidSetup}' + '}_is1';
  ChiaveApp = 'Software\{#AppId}';
  // Stessa soglia di pick_device nel motore: sotto, la scheda si usa solo con la forzatura.
  SogliaGb = 6;
  CREATE_NO_WINDOW = $08000000;
  STARTF_USESHOWWINDOW = 1;
  WAIT_OBJECT_0 = 0;
  WAIT_TIMEOUT = $00000102;
  // Prerequisiti Microsoft.
  ChiaveVc = 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64';
  ERROR_SUCCESS = 0;
  ERROR_INSUFFICIENT_BUFFER = 122;
  ERROR_CANCELLED = 1223;
  SEE_MASK_NOCLOSEPROCESS = $00000040;
  SEE_MASK_NOASYNC = $00000100;
  SEE_MASK_FLAG_NO_UI = $00000400;

type
  // Setup e disinstallatore sono processi a 32 bit: puntatori e handle a 32 bit (Longint).
  TStartupInfo = record
    cb: DWORD;
    lpReserved, lpDesktop, lpTitle: Longint;
    dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags: DWORD;
    wShowWindow, cbReserved2: Word;
    lpReserved2, hStdInput, hStdOutput, hStdError: Longint;
  end;
  TProcessInformation = record
    hProcess, hThread: Longint;
    dwProcessId, dwThreadId: DWORD;
  end;
  // SHELLEXECUTEINFOW a 32 bit (60 byte). I testi sono puntatori (CastStringToInteger).
  TShellExecuteInfo = record
    cbSize, fMask: DWORD;
    hwnd, lpVerb, lpFile, lpParameters, lpDirectory: Longint;
    nShow: Integer;
    hInstApp, lpIDList, lpClass, hkeyClass: Longint;
    dwHotKey: DWORD;
    hIconOrMonitor, hProcess: Longint;
  end;

function CreateProcess(lpApplicationName: Longint; lpCommandLine: String; lpProcessAttributes, lpThreadAttributes: Longint;
  bInheritHandles: BOOL; dwCreationFlags: DWORD; lpEnvironment: Longint; lpCurrentDirectory: String;
  const lpStartupInfo: TStartupInfo; var lpProcessInformation: TProcessInformation): BOOL;
  external 'CreateProcessW@kernel32.dll stdcall';
function WaitForSingleObject(hHandle: Longint; dwMilliseconds: DWORD): DWORD;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function GetExitCodeProcess(hProcess: Longint; var lpExitCode: DWORD): BOOL;
  external 'GetExitCodeProcess@kernel32.dll stdcall';
function TerminateProcess(hProcess: Longint; uExitCode: UINT): BOOL;
  external 'TerminateProcess@kernel32.dll stdcall';
function CloseHandle(hObject: Longint): BOOL;
  external 'CloseHandle@kernel32.dll stdcall';
// Elevazione del Redistributable: ShellExec di Inno non restituisce il codice d'uscita del processo.
function ShellExecuteEx(var lpExecInfo: TShellExecuteInfo): BOOL;
  external 'ShellExecuteExW@shell32.dll stdcall';
// Pacchetti MSIX di una famiglia registrati per l'utente corrente (appmodel.h, Windows 8 e successivi).
function GetPackagesByPackageFamily(packageFamilyName: String; var count: Cardinal; packageFullNames: Longint;
  var bufferLength: Cardinal; buffer: Longint): Longint;
  external 'GetPackagesByPackageFamily@kernel32.dll stdcall';
// Per sapere se il bootstrapper del runtime usera' il DDLM (DdlmNecessario).
function GetModuleHandle(lpModuleName: String): Longint;
  external 'GetModuleHandleW@kernel32.dll stdcall';
function GetProcAddress(hModule: Longint; lpProcName: AnsiString): Longint;
  external 'GetProcAddress@kernel32.dll stdcall';

var
  // nuova, aggiornamento (versione installata piu' vecchia), reinstallazione (stessa versione).
  TipoInstallazione: String;
  // assente, consigliato (NVIDIA da almeno 6 GB), forzatura (NVIDIA con meno memoria).
  StatoNvidia, NomeNvidia, GbNvidia: String;
  SceltaPredefinita: Boolean;
  PaginaScheda: TInputOptionWizardPage;
  // PrimaDellaCopia ha gia' tolto la versione precedente (BeforeInstall si chiama per ogni file).
  VersionePrecedenteTolta: Boolean;
  // Prerequisiti Microsoft da installare (rilevati in InitializeSetup), e un riavvio chiesto dal
  // Redistributable (3010).
  MancaVc, MancaWar, RiavvioRichiesto: Boolean;
  // Pagine dei prerequisiti, create la prima volta che servono (Indietro e Installa le riusano).
  PaginaDownload: TDownloadWizardPage;
  PaginaComponenti: TOutputMarqueeProgressWizardPage;

// ------------------------------------------------------------------ cartella del programma

function CartellaAttesa: String;
begin
  Result := ExpandConstant('{localappdata}\Programs\{#AppId}');
end;

// Vero se Cartella e' proprio %LOCALAPPDATA%\Programs\<AppId>: la pulizia non tocca mai altro.
function CartellaGiusta(const Cartella: String): Boolean;
begin
  Result := SameText(RemoveBackslashUnlessRoot(Cartella), CartellaAttesa);
  if not Result then
    Log('Cartella ' + Cartella + ' diversa da ' + CartellaAttesa + ': non tocco niente');
end;

// Vero se il percorso esiste ed e' un reparse point (junction, link simbolico).
function ELink(const Percorso: String): Boolean;
var
  r: TFindRec;
begin
  Result := False;
  if FindFirst(Percorso, r) then
  try
    Result := (r.Attributes and FILE_ATTRIBUTE_REPARSE_POINT) <> 0;
  finally
    FindClose(r);
  end;
end;

// DelTree non entra mai in un reparse point: di una junction o di un link toglie il link, non
// cio' a cui punta (documentazione di Inno Setup, DelTree). Quello che non si cancella (file
// aperti) va nel log.
procedure CancellaAlbero(const Percorso: String);
begin
  if DirExists(Percorso) and not DelTree(Percorso, True, True, True) then
    Log('Non tolta del tutto (file in uso?): ' + Percorso);
end;

// ------------------------------------------------------------------ comandi dell'app

// Lancia BackDropped.exe con un comando, nascosto, e aspetta al massimo Secondi; poi chiude il
// processo: un exe che non conosce il comando (aprirebbe la finestra) non blocca mai il Setup.
// Un errore non ferma niente: l'esito va nel log.
procedure EseguiApp(const Argomenti: String; Secondi: Integer);
var
  Exe: String;
  si: TStartupInfo;
  pi: TProcessInformation;
  Codice: DWORD;
begin
  Exe := ExpandConstant('{app}\app\{#NomeExe}');
  if not FileExists(Exe) then
  begin
    Log('EseguiApp: ' + Exe + ' non trovato, salto "' + Argomenti + '"');
    exit;
  end;
  si.cb := 68; // SizeOf(TStartupInfo) a 32 bit
  si.dwFlags := STARTF_USESHOWWINDOW;
  si.wShowWindow := SW_HIDE;
  if not CreateProcess(0, '"' + Exe + '" ' + Argomenti, 0, 0, False, CREATE_NO_WINDOW, 0,
                       ExtractFileDir(Exe), si, pi) then
  begin
    Log('EseguiApp: "' + Argomenti + '" non avviato: ' + SysErrorMessage(DLLGetLastError));
    exit;
  end;
  try
    if WaitForSingleObject(pi.hProcess, Secondi * 1000) = WAIT_OBJECT_0 then
    begin
      GetExitCodeProcess(pi.hProcess, Codice);
      Log('EseguiApp: "' + Argomenti + '" terminato con codice ' + IntToStr(Codice));
    end else
    begin
      TerminateProcess(pi.hProcess, 1);
      Log('EseguiApp: "' + Argomenti + '" non ha finito in ' + IntToStr(Secondi) + ' s, processo chiuso');
    end;
  finally
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
  end;
end;

// ------------------------------------------------------------------ scheda video NVIDIA

// Memoria della scheda in byte: HardwareInformation.qwMemorySize (QWORD: anche oltre 4 GB),
// altrimenti (valore assente o 0, come scrivono alcuni driver) HardwareInformation.MemorySize
// (DWORD o binario a 4 byte), letti come byte senza segno.
function ValoreSenzaSegno(const Chiave, Nome: String; Byte: Integer): Extended;
var
  b: AnsiString;
  i: Integer;
begin
  Result := 0;
  if RegQueryBinaryValue(HKLM, Chiave, Nome, b) and (Length(b) >= Byte) then
    for i := Byte downto 1 do
      Result := Result * 256 + Ord(b[i]);
end;

function MemoriaScheda(const Chiave: String): Extended;
begin
  Result := ValoreSenzaSegno(Chiave, 'HardwareInformation.qwMemorySize', 8);
  if Result <= 0 then
    Result := ValoreSenzaSegno(Chiave, 'HardwareInformation.MemorySize', 4);
end;

// La NVIDIA con piu' memoria fra le schede installate (DriverDesc o ProviderName con "NVIDIA").
// Imposta StatoNvidia, NomeNvidia e GbNvidia (GB per difetto con una cifra: 5,99 -> "5,9", sotto
// soglia come per l'app e il motore; il separatore dei decimali e' quello della lingua del Setup).
procedure RilevaNvidia;
var
  Sotto: TArrayOfString;
  i: Integer;
  Chiave, Descr, Forn: String;
  Trovata: Boolean;
  Mem, MemMax, Gb: Extended;
  Decimi: Int64;
begin
  Trovata := False;
  MemMax := 0;
  NomeNvidia := '';
  if RegGetSubkeyNames(HKLM, ClasseSchedeVideo, Sotto) then
    for i := 0 to GetArrayLength(Sotto) - 1 do
    begin
      if (Length(Sotto[i]) <> 4) or (StrToIntDef(Sotto[i], -1) < 0) then continue;
      Chiave := ClasseSchedeVideo + '\' + Sotto[i];
      Descr := '';
      Forn := '';
      RegQueryStringValue(HKLM, Chiave, 'DriverDesc', Descr);
      RegQueryStringValue(HKLM, Chiave, 'ProviderName', Forn);
      if (Pos('NVIDIA', Uppercase(Descr)) = 0) and (Pos('NVIDIA', Uppercase(Forn)) = 0) then continue;
      Mem := MemoriaScheda(Chiave);
      if not Trovata or (Mem > MemMax) then
      begin
        Trovata := True;
        MemMax := Mem;
        if Descr <> '' then NomeNvidia := Descr else NomeNvidia := 'NVIDIA';
      end;
    end;

  Gb := MemMax / 1073741824.0;
  if not Trovata then StatoNvidia := 'assente'
  else if Gb >= SogliaGb then StatoNvidia := 'consigliato'
  else StatoNvidia := 'forzatura';
  GbNvidia := '';
  if Trovata then
  begin
    Decimi := Trunc(Gb * 10);
    GbNvidia := IntToStr(Decimi div 10);
    if Decimi mod 10 <> 0 then GbNvidia := GbNvidia + CustomMessage('SeparatoreDecimale') + IntToStr(Decimi mod 10);
  end;
  Log('RilevaNvidia: stato=' + StatoNvidia + ' nome=' + NomeNvidia + ' gb=' + GbNvidia);
end;

// La casella spuntata, o la scelta predefinita se la pagina non c'e'. Mai in una reinstallazione
// della stessa versione (come il "Ripara" dell'MSI: non riscrive una richiesta che l'app ha gia'
// preso e azzerato) e mai senza NVIDIA.
function SupportoScelto: Boolean;
begin
  if (TipoInstallazione = 'reinstallazione') or (StatoNvidia = 'assente') then
    Result := False
  else if PaginaScheda <> nil then
    Result := PaginaScheda.Values[0]
  else
    Result := SceltaPredefinita;
end;

// ------------------------------------------------------------------ versione installata

procedure CalcolaTipoInstallazione(var PiuNuova: Boolean);
var
  Installata: String;
  VInstallata, VQuesta: Int64;
begin
  PiuNuova := False;
  TipoInstallazione := 'nuova';
  if not RegQueryStringValue(HKCU, ChiaveDisinstallazione, 'DisplayVersion', Installata) then exit;
  TipoInstallazione := 'aggiornamento';
  if StrToVersion(Installata, VInstallata) and StrToVersion('{#Versione}', VQuesta) then
  begin
    if ComparePackedVersion(VInstallata, VQuesta) > 0 then PiuNuova := True
    else if ComparePackedVersion(VInstallata, VQuesta) = 0 then TipoInstallazione := 'reinstallazione';
  end;
  if PiuNuova then
    Log('Versione installata ' + Installata + ', piu'' nuova di questa ({#Versione}): mi fermo')
  else
    Log('Versione installata ' + Installata + ', questa {#Versione}: ' + TipoInstallazione);
end;

// ------------------------------------------------------------------ aggiornamento

// Prima di copiare: via i file della versione precedente in app\, engine\ e runtime\, cosi' non
// restano file vecchi. Restano runtime\gpu (il supporto NVIDIA scaricato dall'app) e gli altri
// runtime\gpu.* che l'app gestisce da se' (gpu.tmp, gpu.da-togliere-*), oltre ai dati utente, che
// stanno fuori (%LOCALAPPDATA%\<AppId>). Solo dentro %LOCALAPPDATA%\Programs\<AppId>, mai dentro
// un link.
procedure TogliVersionePrecedente;
var
  Cartella, Runtime: String;
  Nomi: TStringList;
  r: TFindRec;
  i: Integer;
begin
  Cartella := RemoveBackslashUnlessRoot(ExpandConstant('{app}'));
  if not DirExists(Cartella) or not CartellaGiusta(Cartella) then exit;
  if ELink(Cartella) then
  begin
    Log('TogliVersionePrecedente: ' + Cartella + ' e'' un link, non tocco niente');
    exit;
  end;
  Log('TogliVersionePrecedente: tolgo app\, engine\ e runtime\ tranne runtime\gpu');
  CancellaAlbero(Cartella + '\app');
  CancellaAlbero(Cartella + '\engine');
  Runtime := Cartella + '\runtime';
  if not DirExists(Runtime) then exit;
  if ELink(Runtime) then
  begin
    CancellaAlbero(Runtime);
    exit;
  end;
  Nomi := TStringList.Create;
  try
    if FindFirst(Runtime + '\*', r) then
    try
      repeat
        if (r.Name <> '.') and (r.Name <> '..') and not SameText(r.Name, 'gpu')
           and not SameText(Copy(r.Name, 1, 4), 'gpu.') then
          Nomi.Add(r.Name);
      until not FindNext(r);
    finally
      FindClose(r);
    end;
    for i := 0 to Nomi.Count - 1 do
      if DirExists(Runtime + '\' + Nomi[i]) then
        CancellaAlbero(Runtime + '\' + Nomi[i])
      else if not DeleteFile(Runtime + '\' + Nomi[i]) then
        Log('Non cancellato (in uso?): ' + Runtime + '\' + Nomi[i]);
  finally
    Nomi.Free;
  end;
end;

// BeforeInstall delle voci di [Files]: la prima chiamata (prima del primo file) toglie la versione
// precedente. Gira dopo la chiusura delle app del Restart Manager ("Shutting down applications"),
// che Inno fa dopo ssInstall: in ssInstall l'app aperta sarebbe ancora viva e app\ resterebbe a meta'.
procedure PrimaDellaCopia;
begin
  if VersionePrecedenteTolta then exit;
  VersionePrecedenteTolta := True;
  TogliVersionePrecedente;
end;

// ------------------------------------------------------------------ prerequisiti Microsoft

// Setup di sviluppo (/DProvaPrerequisiti=1): /FINGI_MANCANTI=1 fa risultare mancanti i due
// prerequisiti, /FINGI_DDLM=1 fa come su Windows 10 con framework e Main gia' presenti ma senza
// DDLM (il DDLM serve e manca: si scarica il runtime), /FINGI_SENZA_RETE=1 scarica da un indirizzo
// che non esiste, /FINGI_HTTP_ERRORE=1 da un indirizzo di Microsoft che risponde 404,
// /FINGI_HASH_ERRATO=1 si aspetta uno sha256 sbagliato e /FINGI_FILE_CAMBIATO=1 prova a cambiare il
// file scaricato dopo averlo bloccato (deve essere rifiutato). Gli installer scaricati non si
// eseguono mai: il Setup si ferma con un messaggio di prova prima di copiare qualunque file.
function Fingi(const Parametro: String): Boolean;
begin
#ifdef ProvaPrerequisiti
  Result := ExpandConstant('{param:' + Parametro + '|0}') = '1';
#else
  Result := False;
#endif
end;

// Vero se per l'utente corrente e' registrato un pacchetto x64 della famiglia con versione almeno
// Minima. Il nome completo e' Nome_Versione_Architettura_Risorsa_IdEditore.
function PacchettoPresente(const Famiglia, Minima: String): Boolean;
var
  Conta, Lunghezza: Cardinal;
  Nomi, Buffer, Nome, Versione, Arch: String;
  Codice, p: Longint;
  VMinima, VTrovata: Int64;
begin
  Result := False;
  Conta := 0;
  Lunghezza := 0;
  Codice := GetPackagesByPackageFamily(Famiglia, Conta, 0, Lunghezza, 0);
  if (Codice = ERROR_SUCCESS) and (Conta = 0) then
  begin
    Log('Pacchetti ' + Famiglia + ': nessuno');
    exit;
  end;
  if Codice <> ERROR_INSUFFICIENT_BUFFER then
  begin
    Log('Pacchetti ' + Famiglia + ': GetPackagesByPackageFamily ha risposto ' + IntToStr(Codice));
    exit;
  end;
  // Un puntatore (4 byte, 2 caratteri) per nome e il testo dei nomi separati da #0.
  SetLength(Nomi, Conta * 2);
  SetLength(Buffer, Lunghezza);
  Codice := GetPackagesByPackageFamily(Famiglia, Conta, CastStringToInteger(Nomi), Lunghezza, CastStringToInteger(Buffer));
  if Codice <> ERROR_SUCCESS then
  begin
    Log('Pacchetti ' + Famiglia + ': GetPackagesByPackageFamily ha risposto ' + IntToStr(Codice));
    exit;
  end;
  if not StrToVersion(Minima, VMinima) then exit;
  while Buffer <> '' do
  begin
    p := Pos(#0, Buffer);
    if p = 0 then p := Length(Buffer) + 1;
    Nome := Copy(Buffer, 1, p - 1);
    Delete(Buffer, 1, p);
    if Nome = '' then continue;
    // Nome_Versione_Arch_...: dopo il primo "_" la versione, dopo il secondo l'architettura.
    Versione := Copy(Nome, Pos('_', Nome) + 1, Length(Nome));
    Arch := Copy(Versione, Pos('_', Versione) + 1, Length(Versione));
    Versione := Copy(Versione, 1, Pos('_', Versione) - 1);
    Arch := Copy(Arch, 1, Pos('_', Arch) - 1);
    Log('Pacchetto trovato: ' + Nome);
    if SameText(Arch, 'x64') and StrToVersion(Versione, VTrovata)
       and (ComparePackedVersion(VTrovata, VMinima) >= 0) then
      Result := True;
  end;
end;

// Vero se il bootstrapper del runtime (Microsoft.WindowsAppRuntime.Bootstrap.dll nell'app) usera'
// il DDLM (Dynamic Dependency Lifetime Manager) per tenere in uso il framework. Stessa regola del
// bootstrapper (WindowsAppSDK, dev/WindowsAppRuntime_BootstrapDLL/MddBootstrap.cpp e
// dev/DynamicDependency/API/MddWin11.h): per un runtime 1.7 o successivo usa le dipendenze dinamiche
// di Windows solo se kernelbase.dll esporta TryCreatePackageDependency2, cioe' da Windows 11 24H2
// (build 26100); prima, Windows 10 compreso, serve il DDLM. Nel dubbio (kernelbase non trovata) si'.
function DdlmNecessario: Boolean;
var
  Modulo: Longint;
  Versione: TWindowsVersion;
begin
  GetWindowsVersionEx(Versione);
  Modulo := GetModuleHandle('kernelbase.dll');
  Result := (Modulo = 0) or (GetProcAddress(Modulo, 'TryCreatePackageDependency2') = 0);
  if Fingi('FINGI_DDLM') then Result := True;
  Log(Format('Windows %d.%d.%d: il bootstrapper usa il DDLM: %d', [Versione.Major, Versione.Minor, Versione.Build, Ord(Result)]));
end;

// Windows App Runtime per un'app x64 (guida Microsoft al deploy delle app framework-dependent non
// impacchettate, "Option 2", controllo per l'utente corrente): il framework x64 e il Main x64, e il
// DDLM x64 dove il bootstrapper lo usa (DdlmNecessario); sono i pacchetti senza i quali l'app non
// parte. Il DDLM ha la versione nel nome della famiglia: si cerca quella del runtime voluto (da
// WindowsAppSDK-VersionInfo.json). Un DDLM di un'altra release (per esempio 2.8) ha un'altra famiglia
// e non serve a questa app: il bootstrapper, per una richiesta 2.7, cerca solo il DDLM della release
// 2.7 (MddBootstrap.cpp, "package family for release <major>.<minor>"); quindi manca davvero e
// l'installer 2.7 serve. Visto che gli altri pacchetti ci sono, aggiunge solo quello che manca
// (installer\dev\install.cpp di Microsoft). Il Singleton serve solo a
// notifiche push e notifiche dell'app, che BackDropped non usa: se manca si rilancia l'installer
// (Microsoft consiglia di installarli sempre tutti), ma non e' fra quelli che servono.
// Restituisce vero se c'e' tutto; Utilizzabile = ci sono quelli che servono all'app.
function ControllaWar(var Utilizzabile: Boolean): Boolean;
var
  Framework, Main, Ddlm, Singleton, ServeDdlm: Boolean;
begin
  Framework := PacchettoPresente('{#WarFramework}', '{#WarMinima}');
  Main := PacchettoPresente('{#WarMain}', '{#WarMinima}');
  Singleton := PacchettoPresente('{#WarSingleton}', '{#WarSingletonMinima}');
  ServeDdlm := DdlmNecessario;
  Ddlm := PacchettoPresente('{#WarDdlm}', '{#WarMinima}');
  if Fingi('FINGI_DDLM') then Ddlm := False;
  // Una riga sola: in [Code] una riga che comincia con "[" sembrerebbe a ISCC una sezione.
  Log(Format('Windows App Runtime: framework %d, Main %d, DDLM %d (serve: %d), Singleton %d', [Ord(Framework), Ord(Main), Ord(Ddlm), Ord(ServeDdlm), Ord(Singleton)]));
  Utilizzabile := Framework and Main and (Ddlm or not ServeDdlm);
  Result := Utilizzabile and Singleton;
  if Fingi('FINGI_MANCANTI') then
  begin
    Utilizzabile := False;
    Result := False;
  end;
  Log('Windows App Runtime {#WarMinima} o successivo, pacchetti che servono all''app: ' + IntToStr(Ord(Utilizzabile))
    + ', tutti: ' + IntToStr(Ord(Result)));
end;

// Visual C++ Redistributable x64: chiave documentata da Microsoft, Installed = 1 e Major.Minor.Bld.Rbld
// almeno VcMinima, nella vista a 64 bit del registro (quella del Redistributable x64; la copia sotto
// Wow6432Node non serve al rilevamento e una chiave rimasta li' darebbe un falso positivo).
function VcInRegistro(Radice: Integer): Boolean;
var
  Installato, Major, Minor, Bld, Rbld: Cardinal;
  VMinima: Int64;
begin
  Result := RegQueryDWordValue(Radice, ChiaveVc, 'Installed', Installato) and (Installato = 1)
    and RegQueryDWordValue(Radice, ChiaveVc, 'Major', Major) and RegQueryDWordValue(Radice, ChiaveVc, 'Minor', Minor)
    and RegQueryDWordValue(Radice, ChiaveVc, 'Bld', Bld) and RegQueryDWordValue(Radice, ChiaveVc, 'Rbld', Rbld);
  if not Result then exit;
  Log(Format('Visual C++ Redistributable nel registro: %d.%d.%d.%d', [Major, Minor, Bld, Rbld]));
  Result := StrToVersion('{#VcMinima}', VMinima)
    and (ComparePackedVersion(PackVersionComponents(Major, Minor, Bld, Rbld), VMinima) >= 0);
end;

function VcPresente: Boolean;
begin
  Result := VcInRegistro(HKLM64);
  if Fingi('FINGI_MANCANTI') then Result := False;
  Log('Visual C++ Redistributable {#VcMinima} o successivo: ' + IntToStr(Ord(Result)));
end;

// Apre l'installer scaricato bloccandolo e ne controlla lo sha256 sul file aperto. Sta in {tmp}, una
// cartella scrivibile dall'utente, e il Redistributable gira come amministratore: il chiamante tiene
// lo stream aperto finche' il processo avviato da quel file non finisce (anche mentre l'UAC aspetta
// la risposta, anche se viene rifiutata), poi lo libera. Con fmShareDenyWrite gli altri possono solo
// leggerlo: niente scrittura e, senza condivisione in cancellazione, niente rinomina ne' cancellazione.
// Il loader di Windows e l'installer lo aprono in lettura, quindi si avvia lo stesso.
// nil se il file non si apre o ha uno sha256 diverso.
function ApriVerificato(const File_, Sha256: String): TFileStream;
var
  Trovato: String;
begin
  Result := nil;
  try
    Result := TFileStream.Create(File_, fmOpenRead or fmShareDenyWrite);
    Trovato := GetSHA256OfStream(Result);
  except
    Trovato := 'illeggibile: ' + GetExceptionMessage;
  end;
  if SameText(Trovato, Sha256) then exit;
  Log('ATTENZIONE: ' + File_ + ' ha sha256 ' + Trovato + ', atteso ' + Sha256 + ': non lo eseguo');
  if Result <> nil then
  begin
    Result.Free;
    Result := nil;
  end;
end;

// Aspetta la fine di un processo animando la pagina (la finestra resta viva) e ne restituisce il
// codice d'uscita. Niente limite di tempo: gli installer di Microsoft decidono loro. Senza handle, o
// se l'attesa fallisce (WAIT_FAILED o un altro valore inatteso), si smette subito con $FFFFFFFF, che
// diventa il messaggio d'errore dell'installer: mai un ciclo infinito.
function AttendiProcesso(Processo: Longint; Pagina: TOutputMarqueeProgressWizardPage): DWORD;
var
  Esito: DWORD;
  Errore: Integer;
begin
  Result := $FFFFFFFF;
  if Processo = 0 then
  begin
    Log('Attesa del processo: nessun handle, non aspetto');
    exit;
  end;
  repeat
    Esito := WaitForSingleObject(Processo, 100);
    if Esito = WAIT_TIMEOUT then Pagina.Animate;
  until Esito <> WAIT_TIMEOUT;
  if Esito <> WAIT_OBJECT_0 then
  begin
    Errore := DLLGetLastError;
    Log('Attesa del processo non riuscita: WaitForSingleObject ha risposto 0x' + Format('%.8x', [Esito])
      + ', errore ' + IntToStr(Errore) + ' ' + SysErrorMessage(Errore));
    exit;
  end;
  if not GetExitCodeProcess(Processo, Result) then Result := $FFFFFFFF;
end;

// Visual C++ Redistributable: /install /quiet /norestart (opzioni documentate da Microsoft), elevato
// con il verbo "runas" perche' si installa per tutto il PC e il Setup gira senza amministratore.
// Restituisce '' se e' andato bene, altrimenti il messaggio per l'utente.
function InstallaVc(const Exe, Sha256: String; Pagina: TOutputMarqueeProgressWizardPage): String;
var
  sei: TShellExecuteInfo;
  Verbo, File_, Argomenti, Cartella: String;
  Codice: DWORD;
  Errore: Integer;
  Bloccato: TFileStream;
begin
  Result := '';
  Pagina.SetText(CustomMessage('InstallazioneVc'), CustomMessage('PermessoVc'));
  Verbo := 'runas';
  File_ := Exe;
  Argomenti := '/install /quiet /norestart';
  Cartella := ExtractFileDir(Exe);
  sei.cbSize := 60; // SizeOf(SHELLEXECUTEINFOW) a 32 bit
  sei.fMask := SEE_MASK_NOCLOSEPROCESS or SEE_MASK_NOASYNC or SEE_MASK_FLAG_NO_UI;
  if WizardSilent then sei.hwnd := 0 else sei.hwnd := WizardForm.Handle;
  sei.lpVerb := CastStringToInteger(Verbo);
  sei.lpFile := CastStringToInteger(File_);
  sei.lpParameters := CastStringToInteger(Argomenti);
  sei.lpDirectory := CastStringToInteger(Cartella);
  sei.nShow := SW_HIDE;
  Log('Visual C++ Redistributable: "' + Exe + '" ' + Argomenti + ' (runas)');
  Bloccato := ApriVerificato(Exe, Sha256);
  if Bloccato = nil then
  begin
    Result := CustomMessage('FileNonAtteso');
    exit;
  end;
  try
    if ShellExecuteEx(sei) then
    begin
      try
        Codice := AttendiProcesso(sei.hProcess, Pagina);
      finally
        CloseHandle(sei.hProcess);
      end;
    end else
    begin
      Errore := DLLGetLastError;
      Log('Visual C++ Redistributable non avviato: ' + IntToStr(Errore) + ' ' + SysErrorMessage(Errore));
      if Errore = ERROR_CANCELLED then
        Result := CustomMessage('VcRifiutato')
      else
        Result := FmtMessage(CustomMessage('VcNonRiuscito'), [IntToStr(Errore)]);
    end;
  finally
    Bloccato.Free;
  end;
  if Result <> '' then exit;
  Log('Visual C++ Redistributable terminato con codice ' + IntToStr(Codice));
  // 0 installato; 1638 c'e' gia' una versione uguale o piu' nuova; 3010 installato, serve un
  // riavvio; 1641 riavvio gia' avviato (con /norestart non dovrebbe succedere).
  case Codice of
    0, 1638: ;
    3010, 1641: RiavvioRichiesto := True;
  else
    Result := FmtMessage(CustomMessage('VcNonRiuscito'), [IntToStr(Codice)]);
  end;
end;

// Windows App Runtime: --quiet, per l'utente corrente, senza amministratore (con un Setup non elevato
// l'installer salta solo il provisioning per tutti gli utenti). Senza --force: chiuderebbe le altre
// app che usano il runtime. Restituisce '' se e' andato bene, altrimenti il messaggio per l'utente.
function InstallaWar(const Exe, Sha256: String; Pagina: TOutputMarqueeProgressWizardPage): String;
var
  si: TStartupInfo;
  pi: TProcessInformation;
  Codice: DWORD;
  Errore: Integer;
  Bloccato: TFileStream;
begin
  Result := '';
  Pagina.SetText(CustomMessage('InstallazioneWar'), '');
  si.cb := 68; // SizeOf(TStartupInfo) a 32 bit
  si.dwFlags := STARTF_USESHOWWINDOW;
  si.wShowWindow := SW_HIDE;
  Log('Windows App Runtime: "' + Exe + '" --quiet');
  // Bloccato come il Redistributable: qui non c'e' l'amministratore di mezzo, ma non costa niente.
  Bloccato := ApriVerificato(Exe, Sha256);
  if Bloccato = nil then
  begin
    Result := CustomMessage('FileNonAtteso');
    exit;
  end;
  try
    if CreateProcess(0, '"' + Exe + '" --quiet', 0, 0, False, CREATE_NO_WINDOW, 0, ExtractFileDir(Exe), si, pi) then
    begin
      try
        Codice := AttendiProcesso(pi.hProcess, Pagina);
      finally
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
      end;
    end else
    begin
      Errore := DLLGetLastError;
      Log('Windows App Runtime non avviato: ' + IntToStr(Errore) + ' ' + SysErrorMessage(Errore));
      Result := FmtMessage(CustomMessage('WarNonRiuscito'), [IntToStr(Errore)]);
    end;
  finally
    Bloccato.Free;
  end;
  if Result <> '' then exit;
  // 0 = installato (codici documentati da Microsoft: 0x80073D06 un pacchetto non si e' installato,
  // 0x80070005 installazione per tutti gli utenti non permessa).
  Log('Windows App Runtime terminato con codice 0x' + Format('%.8x', [Codice]));
  if Codice <> 0 then
    Result := FmtMessage(CustomMessage('WarNonRiuscito'), ['0x' + Format('%.8x', [Codice])]);
end;

#ifdef ProvaPrerequisiti
// Setup di prova: blocca e ricontrolla gli installer scaricati come InstallaVc/InstallaWar, senza
// eseguirli. Con /FINGI_FILE_CAMBIATO=1, a file bloccato, prova a sovrascrivere e a cancellare il
// primo, come farebbe un altro processo dell'utente fra il controllo e l'esecuzione: deve essere
// rifiutato tutto. Restituisce il messaggio con cui il Setup di prova si ferma.
function ProvaBlocco(const ShaVc, ShaWar: String): String;
var
  FileVc, FileWar, Bersaglio: String;
  BloccoVc, BloccoWar: TFileStream;
  Scritto, Cancellato: Boolean;
begin
  Result := '';
  FileVc := ExpandConstant('{tmp}\vc_redist.x64.exe');
  FileWar := ExpandConstant('{tmp}\WindowsAppRuntimeInstall-x64.exe');
  BloccoVc := nil;
  BloccoWar := nil;
  try
    if MancaVc then
    begin
      BloccoVc := ApriVerificato(FileVc, ShaVc);
      if BloccoVc = nil then Result := CustomMessage('FileNonAtteso');
    end;
    if (Result = '') and MancaWar then
    begin
      BloccoWar := ApriVerificato(FileWar, ShaWar);
      if BloccoWar = nil then Result := CustomMessage('FileNonAtteso');
    end;
    if (Result = '') and Fingi('FINGI_FILE_CAMBIATO') then
    begin
      if MancaVc then Bersaglio := FileVc else Bersaglio := FileWar;
      Scritto := SaveStringToFile(Bersaglio, 'x', True);
      Cancellato := DeleteFile(Bersaglio);
      Log('Setup di prova: ' + Bersaglio + ' bloccato, scrittura riuscita: ' + IntToStr(Ord(Scritto))
        + ', cancellazione riuscita: ' + IntToStr(Ord(Cancellato)));
      if Scritto or Cancellato then Result := CustomMessage('FileNonAtteso');
    end;
  finally
    if BloccoVc <> nil then BloccoVc.Free;
    if BloccoWar <> nil then BloccoWar.Free;
  end;
  if Result <> '' then exit;
  Log('Setup di prova: installer scaricati, bloccati e verificati, non eseguiti');
  Result := CustomMessage('ProvaFerma');
end;
#endif

// Vero se il download e' fallito perche' la rete manca o non arriva al server: errori WinHTTP 12002
// (tempo scaduto), 12007 (nome non risolto), 12029 (connessione non riuscita), 12030 (connessione
// interrotta). Gli errori TLS e di certificato (per esempio dietro un proxy che ispeziona il
// traffico) non lo sono: la rete c'e'.
function ErroreDiRete(const Errore: String): Boolean;
begin
  Result := (Pos('(12002)', Errore) > 0) or (Pos('(12007)', Errore) > 0)
    or (Pos('(12029)', Errore) > 0) or (Pos('(12030)', Errore) > 0);
end;

// Scarica gli installer che servono ({tmp}, sha256 verificato da Inno) e li esegue: prima il
// Redistributable (chiede l'UAC: se l'utente rifiuta non si e' installato ancora niente), poi il
// runtime. '' = tutto a posto; altrimenti il messaggio, e il Setup si ferma prima di copiare i file.
function InstallaPrerequisiti: String;
var
  Download: TDownloadWizardPage;
  Pagina: TOutputMarqueeProgressWizardPage;
  UrlWar, UrlVc, ShaWar, ShaVc, Errore: String;
  WarUtilizzabile, WarCompleto: Boolean;
begin
  Result := '';
  if not MancaVc and not MancaWar then exit;
  UrlWar := '{#WarUrl}';
  UrlVc := '{#VcUrl}';
  if Fingi('FINGI_SENZA_RETE') then
  begin
    UrlWar := 'https://backdropped-prova.invalid/WindowsAppRuntimeInstall-x64.exe';
    UrlVc := 'https://backdropped-prova.invalid/vc_redist.x64.exe';
  end;
  if Fingi('FINGI_HTTP_ERRORE') then
  begin
    UrlWar := 'https://download.microsoft.com/download/backdropped-prova-inesistente/WindowsAppRuntimeInstall-x64.exe';
    UrlVc := 'https://download.microsoft.com/download/backdropped-prova-inesistente/vc_redist.x64.exe';
  end;
  ShaWar := '{#WarSha256}';
  ShaVc := '{#VcSha256}';
  if Fingi('FINGI_HASH_ERRATO') then
  begin
    ShaWar := '0000000000000000000000000000000000000000000000000000000000000000';
    ShaVc := ShaWar;
  end;

  if PaginaDownload = nil then
  begin
    PaginaDownload := CreateDownloadPage(CustomMessage('TitoloComponenti'), CustomMessage('DownloadComponenti'), nil);
    PaginaDownload.ShowBaseNameInsteadOfUrl := True;
  end;
  Download := PaginaDownload;
  Download.Clear;
  if MancaVc then Download.Add(UrlVc, 'vc_redist.x64.exe', ShaVc);
  if MancaWar then Download.Add(UrlWar, 'WindowsAppRuntimeInstall-x64.exe', ShaWar);
  Download.Show;
  try
    try
      Download.Download;
    except
      if Download.AbortedByUser then
      begin
        Log('Download dei prerequisiti annullato');
        Result := CustomMessage('DownloadAnnullato');
      end else
      begin
        Errore := GetExceptionMessage;
        Log('Download dei prerequisiti non riuscito: ' + Download.LastBaseNameOrUrl + ': ' + Errore);
        // sha256 diverso: il messaggio di Inno; rete assente o irraggiungibile: solo alcuni errori
        // WinHTTP ("(12007) Impossibile risolvere il nome..."); il resto (HTTP 404, 403..., TLS e
        // certificati come 12044, 12045, 12057, 12175) col messaggio generico.
        if Pos(SetupMessage(msgVerificationFileHashIncorrect), Errore) > 0 then
          Result := CustomMessage('FileNonAtteso')
        else if ErroreDiRete(Errore) then
          Result := CustomMessage('SenzaRete')
        else
          Result := CustomMessage('DownloadNonRiuscito');
      end;
      exit;
    end;
  finally
    Download.Hide;
  end;

#ifdef ProvaPrerequisiti
  // Il ricontrollo dello sha256 di InstallaVc/InstallaWar, col file bloccato, senza eseguire niente.
  Result := ProvaBlocco(ShaVc, ShaWar);
  exit;
#endif

  if PaginaComponenti = nil then
    PaginaComponenti := CreateOutputMarqueeProgressPage(CustomMessage('TitoloComponenti'), CustomMessage('InstallazioneComponenti'));
  Pagina := PaginaComponenti;
  Pagina.Show;
  try
    if MancaVc then
    begin
      Result := InstallaVc(ExpandConstant('{tmp}\vc_redist.x64.exe'), ShaVc, Pagina);
      if Result <> '' then exit;
      if not VcPresente then
      begin
        Result := FmtMessage(CustomMessage('AncoraMancante'), ['Visual C++ Redistributable']);
        exit;
      end;
      MancaVc := False;
    end;
    if MancaWar then
    begin
      Result := InstallaWar(ExpandConstant('{tmp}\WindowsAppRuntimeInstall-x64.exe'), ShaWar, Pagina);
      if Result <> '' then exit;
      // Codice 0 non basta: i pacchetti si ricontrollano. Se ne manca uno che serve all'app ci si
      // ferma qui, prima di copiare (l'app non partirebbe).
      WarCompleto := ControllaWar(WarUtilizzabile);
      if WarUtilizzabile and not WarCompleto then
        Log('ATTENZIONE: dopo l''installer manca ancora il Singleton del Windows App Runtime: BackDropped non lo usa, vado avanti');
      if not WarUtilizzabile then
      begin
        Result := CustomMessage('WarIncompleto');
        exit;
      end;
      MancaWar := False;
    end;
  finally
    Pagina.Hide;
  end;
end;

// ------------------------------------------------------------------ eventi del Setup

function InitializeSetup: Boolean;
var
  PiuNuova, Utilizzabile: Boolean;
  Parametro: String;
begin
  Result := True;
  CalcolaTipoInstallazione(PiuNuova);
  if PiuNuova then
  begin
    SuppressibleMsgBox(FmtMessage(CustomMessage('VersionePiuNuova'), ['{#NomeApp}']), mbCriticalError, MB_OK, IDOK);
    Result := False;
    exit;
  end;
  RilevaNvidia;
  // /SUPPORTO_NVIDIA=0|1 da riga di comando vince; senza, si' solo con una NVIDIA da almeno 6 GB e
  // mai in un aggiornamento: chi aveva tolto o rifiutato il supporto non se lo ritrova richiesto.
  Parametro := ExpandConstant('{param:SUPPORTO_NVIDIA|}');
  if (StatoNvidia = 'assente') or (Parametro = '0') then SceltaPredefinita := False
  else if Parametro = '1' then SceltaPredefinita := True
  else SceltaPredefinita := (StatoNvidia = 'consigliato') and (TipoInstallazione = 'nuova');
  Log('SUPPORTO_NVIDIA=' + Parametro + ', scelta predefinita: ' + IntToStr(Ord(SceltaPredefinita)));
  // Prerequisiti Microsoft: si installano dopo "Pronto" (PrepareToInstall), qui solo il controllo,
  // che serve alla pagina "Pronto".
  MancaVc := not VcPresente;
  MancaWar := not ControllaWar(Utilizzabile);
end;

// Pagina "Pronto": la cartella e, se mancano, i componenti Microsoft che il Setup scarichera'.
function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo, MemoComponentsInfo,
  MemoGroupInfo, MemoTasksInfo: String): String;
var
  Sezioni: array of String;
  i: Integer;
begin
  // Le sezioni standard come le mette Inno (oggi di solito vuote: cartella fissa, niente gruppo ne'
  // attivita'), separate da una riga vuota, poi i componenti Microsoft.
  SetArrayLength(Sezioni, 6);
  Sezioni[0] := MemoUserInfoInfo;
  Sezioni[1] := MemoDirInfo;
  Sezioni[2] := MemoTypeInfo;
  Sezioni[3] := MemoComponentsInfo;
  Sezioni[4] := MemoGroupInfo;
  Sezioni[5] := MemoTasksInfo;
  Result := '';
  for i := 0 to GetArrayLength(Sezioni) - 1 do
    if Sezioni[i] <> '' then
    begin
      if Result <> '' then Result := Result + NewLine + NewLine;
      Result := Result + Sezioni[i];
    end;
  if MancaVc or MancaWar then
  begin
    if Result <> '' then Result := Result + NewLine + NewLine;
    Result := Result + CustomMessage('MemoComponenti');
    if MancaWar then
      Result := Result + NewLine + Space + FmtMessage(CustomMessage('MemoWar'), ['{#WarVersione}', '{#WarMB}']);
    if MancaVc then
      Result := Result + NewLine + Space + FmtMessage(CustomMessage('MemoVc'), ['{#VcMB}']);
  end;
end;

// Dopo "Installa", prima di copiare qualunque file: i prerequisiti mancanti. Un messaggio non vuoto
// ferma il Setup sulla pagina "Preparazione" (in silenzio: codice d'uscita 7, messaggio nel log).
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := InstallaPrerequisiti;
  if Result <> '' then
    Log('Prerequisiti: ' + Result);
end;

// Il Redistributable ha chiesto un riavvio (3010): la pagina finale lo propone.
function NeedRestart: Boolean;
begin
  Result := RiavvioRichiesto;
end;

// Testo sotto la casella che va a capo e si allunga quanto serve.
function AggiungiTesto(Pagina: TWizardPage; Top: Integer; const Testo: String): TNewStaticText;
begin
  Result := TNewStaticText.Create(Pagina);
  Result.Parent := Pagina.Surface;
  Result.WordWrap := True;
  Result.AutoSize := False;
  Result.Left := 0;
  Result.Top := Top;
  Result.Width := Pagina.SurfaceWidth;
  Result.Caption := Testo;
  Result.AdjustHeight;
end;

procedure InitializeWizard;
var
  Spiegazione: String;
  Testo: TNewStaticText;
begin
  // Cartella fissa anche con un /DIR= da riga di comando.
  WizardForm.DirEdit.Text := CartellaAttesa;

  // Pagina "Accelerazione hardware": una casella e la spiegazione dello stato trovato. Senza NVIDIA la
  // casella e' spenta. Il download non lo fa il Setup: la scelta va nel registro e l'app scarica
  // al primo avvio.
  PaginaScheda := CreateInputOptionPage(wpWelcome, CustomMessage('TitoloAccelerazioneHardware'), '', '', False, False);
  PaginaScheda.Add(CustomMessage('CasellaNvidia'));
  PaginaScheda.Values[0] := SceltaPredefinita;
  // Senza sottotitolo la casella sale al posto della riga vuota (nascosta: con lo stile scuro le
  // etichette sono trasparenti e coprirebbero meta' della casella).
  PaginaScheda.SubCaptionLabel.Visible := False;
  PaginaScheda.CheckListBox.Top := PaginaScheda.SubCaptionLabel.Top;
  PaginaScheda.CheckListBox.Height := ScaleY(36);
  if StatoNvidia = 'assente' then
  begin
    PaginaScheda.CheckListBox.ItemEnabled[0] := False;
    Spiegazione := CustomMessage('SpiegazioneAssente');
  end
  else if StatoNvidia = 'consigliato' then
    Spiegazione := FmtMessage(CustomMessage('SpiegazioneConsigliato'), [NomeNvidia, GbNvidia])
  else
    Spiegazione := FmtMessage(CustomMessage('SpiegazioneForzatura'), [NomeNvidia, GbNvidia]);
  Testo := AggiungiTesto(PaginaScheda, PaginaScheda.CheckListBox.Top + PaginaScheda.CheckListBox.Height + ScaleY(8), Spiegazione);
  AggiungiTesto(PaginaScheda, Testo.Top + Testo.Height + ScaleY(16), CustomMessage('NotaImpostazioni'));
end;

// Stessa versione: la pagina non serve (la reinstallazione non scrive la richiesta).
function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := (PaginaScheda <> nil) and (PageID = PaginaScheda.ID) and (TipoInstallazione = 'reinstallazione');
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    // Richiesta del supporto NVIDIA: HKCU\Software\<AppId> SupportoNvidiaRichiesto = 1 (DWORD),
    // che l'app legge (e azzera) al primo avvio. Solo installazione nuova o aggiornamento con la
    // casella spuntata.
    if SupportoScelto then
    begin
      if RegWriteDWordValue(HKCU, ChiaveApp, 'SupportoNvidiaRichiesto', 1) then
        Log('HKCU\' + ChiaveApp + '\SupportoNvidiaRichiesto = 1')
      else
        Log('SupportoNvidiaRichiesto non scritto');
    end
    else if TipoInstallazione = 'reinstallazione' then
      Log('SupportoNvidiaRichiesto non scritto: reinstallazione della stessa versione (come il Ripara dell''MSI), /SUPPORTO_NVIDIA ignorato')
    else
      Log('SupportoNvidiaRichiesto non scritto: casella non spuntata o nessuna NVIDIA');
    // Anche negli aggiornamenti: il menu resta registrato durante la copia e qui passa all'exe nuovo.
    EseguiApp('--register-shell-extension', 60);
  end;
end;

// ------------------------------------------------------------------ disinstallazione

// Vero se un processo qualsiasi gira da un exe dentro la cartella del programma (BackDropped.exe,
// python.exe o pythonw.exe del motore, pip...), tranne il disinstallatore nella radice
// ({app}\unins*.exe). ExecutablePath e' vuoto per i processi di altri
// utenti o di sistema: non sono nostri.
function AppAperta: Boolean;
var
  Wmi, Servizio, Elenco, Processo: Variant;
  Cartella, Percorso: String;
  i: Integer;
begin
  Result := False;
  Cartella := AddBackslash(ExpandConstant('{app}'));
  try
    Wmi := CreateOleObject('WbemScripting.SWbemLocator');
    Servizio := Wmi.ConnectServer('.', 'root\CIMV2');
    Elenco := Servizio.ExecQuery('SELECT ExecutablePath FROM Win32_Process');
    for i := 0 to Elenco.Count - 1 do
    begin
      Processo := Elenco.ItemIndex(i);
      if VarIsNull(Processo.ExecutablePath) then continue;
      Percorso := Processo.ExecutablePath;
      // Non il disinstallatore stesso: la prima fase ({app}\unins000.exe) resta viva finche' la
      // seconda (una copia in %TEMP%) non finisce, e senza questa eccezione il messaggio
      // tornerebbe all'infinito anche ad app chiusa (prova T8).
      if SameText(ExtractFilePath(Percorso), Cartella)
         and SameText(Copy(ExtractFileName(Percorso), 1, 5), 'unins') then continue;
      if SameText(Copy(Percorso, 1, Length(Cartella)), Cartella) then
      begin
        Log('In esecuzione: ' + Percorso);
        Result := True;
        exit;
      end;
    end;
  except
    Log('Controllo dei processi non riuscito: ' + GetExceptionMessage);
  end;
end;

// Con l'app aperta i suoi file resterebbero: si chiede di chiuderla (messaggio standard di Inno).
// In silenzio si va avanti: quello che resta lo toglie la pulizia alla fine, se nel frattempo si
// e' chiuso.
function InitializeUninstall: Boolean;
begin
  Result := True;
  while not UninstallSilent and AppAperta do
    if MsgBox(FmtMessage(SetupMessage(msgUninstallAppRunningError), ['{#NomeApp}']), mbError, MB_OKCANCEL) <> IDOK then
    begin
      Result := False;
      exit;
    end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Parametro: String;
  EliminaDati: Boolean;
begin
  if CurUninstallStep = usUninstall then
  begin
    // Una sola domanda, impostazioni e modelli, predefinito No. In silenzio non si chiede: vale
    // solo /DISINSTALLA_DATI=1 (che da riga di comando vale anche con l'interfaccia).
    Parametro := ExpandConstant('{param:DISINSTALLA_DATI|}');
    if Parametro <> '' then
      EliminaDati := Parametro = '1'
    else if not UninstallSilent then
      EliminaDati := MsgBox(CustomMessage('DomandaDisinstallaDati'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES
    else
      EliminaDati := False;
    Log('DISINSTALLA_DATI=' + Parametro + ', elimino impostazioni e modelli: ' + IntToStr(Ord(EliminaDati)));
    // Prima che si tolgano i file: servono l'exe e l'estensione. Senza exe (per esempio dopo un
    // aggiornamento annullato a meta', che ha gia' tolto app\) il menu non si puo' togliere da qui:
    // si scrive nel log e basta. Le chiavi del menu sono dell'app (lo stesso CLSID puo' servire a
    // un'altra copia), quindi il Setup non le cancella alla cieca.
    if not FileExists(ExpandConstant('{app}\app\{#NomeExe}')) then
      Log('ATTENZIONE: ' + ExpandConstant('{app}\app\{#NomeExe}') + ' non c''e'': il menu del tasto destro ' +
          'resta registrato. Si toglie reinstallando {#NomeApp} e disinstallandolo di nuovo.');
    EseguiApp('--unregister-shell-extension', 60);
    if EliminaDati then
      EseguiApp('--disinstalla-dati --con-modelli', 180);
  end
  else if CurUninstallStep = usPostUninstall then
  begin
    // Quello che il Setup non ha installato: supporto NVIDIA in runtime\gpu, cache di Python e
    // numba, log. Si cancella solo %LOCALAPPDATA%\Programs\<AppId>, senza mai entrare in un link.
    if CartellaGiusta(ExpandConstant('{app}')) then
      CancellaAlbero(RemoveBackslashUnlessRoot(ExpandConstant('{app}')));
  end;
end;
