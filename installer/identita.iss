; Identita' del pacchetto: l'UNICO posto del lato installer. La include installer\BackDropped.iss
; (#include) e la leggono come testo build\costruisci-setup.ps1 e build\controlla-identita.ps1 (una
; riga #define Nome "valore" per voce, niente altro: niente espressioni del preprocessore).
; controlla-identita.ps1 la confronta con AppIdentity (app\BackDropped.Core\AppIdentity.cs), con il
; .csproj e con l'exe pubblicato. Cambiare nome all'app, lato pacchetto = cambiare qui (piu'
; AppIdentity e il .csproj sul lato app).
;   AppId       cartella %LOCALAPPDATA%\Programs\<AppId> e chiave HKCU\Software\<AppId> (= AppIdentity.Id)
;   NomeApp     nome visibile: menu Start, App installate, titoli del Setup (= AppIdentity.DisplayName)
;   NomeExe     file dell'exe dell'app (= AssemblyName del .csproj + .exe)
;   Produttore  editore in App installate
;   GuidSetup   AppId di Inno Setup: lega fra loro le versioni (aggiornamenti sopra la versione
;               installata, una sola voce in App installate). Non cambiarlo mai, nemmeno col nome.
#define AppId "BackDropped"
#define NomeApp "BackDropped"
#define NomeExe "BackDropped.exe"
#define Produttore "volo34"
#define GuidSetup "25CFB79C-6750-469E-A052-C2B51763FD87"
