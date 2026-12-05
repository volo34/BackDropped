# Sicurezza

*English version below.*

## Versioni supportate

Si correggono solo i problemi dell'ultima versione pubblicata nelle
[Release](../../releases) del repository. Le versioni precedenti non ricevono correzioni:
l'installer aggiorna sopra la versione installata senza perdere impostazioni e modelli.

## Come segnalare una vulnerabilità

Non aprire una issue pubblica. Usa la segnalazione privata di GitHub: scheda
**Security** del repository, poi **Report a vulnerability**. Indica la versione, cosa
serve per riprodurre il problema e che effetto ha.

Il progetto è mantenuto da una persona nel tempo libero: non ci sono tempi di risposta
garantiti, ma ogni segnalazione viene letta. Una correzione confermata esce in una nuova
versione, e la segnalazione viene resa pubblica dopo, con il tuo nome se lo desideri.

## Cosa rientra

- L'app, il menu del tasto destro (estensione di Esplora file) e l'installer.
- Il motore Python (`removebg`) e il catalogo dei modelli: il catalogo è firmato e le
  revisioni dei modelli sono fissate, perché alcuni modelli eseguono codice scaricato da
  Hugging Face (`trust_remote_code`). Un modo per far accettare all'app un catalogo o un
  modello diverso da quello pubblicato è una vulnerabilità.
- La build delle versioni: Python e le librerie sono scaricati con hash verificati
  (`build/`), anche il supporto scheda video NVIDIA scaricato dall'app.

Non rientrano: i problemi delle librerie di terze parti già corretti a monte (segnalali
comunque se la versione inclusa è vulnerabile), e l'avviso di SmartScreen: l'installer
non è firmato.

---

# Security

## Supported versions

Only the latest version published in the repository's [Releases](../../releases) gets
fixes. The installer upgrades in place, keeping settings and downloaded models.

## Reporting a vulnerability

Please do not open a public issue. Use GitHub private vulnerability reporting: the
repository's **Security** tab, then **Report a vulnerability**. Include the version, the
steps to reproduce and the impact.

This is a spare-time, single-maintainer project: there is no guaranteed response time,
but every report is read. A confirmed fix ships in a new version; the report is disclosed
afterwards, crediting you if you wish.

## Scope

- The app, the Explorer context-menu extension and the installer.
- The Python engine (`removebg`) and the model catalog: the catalog is signed and model
  revisions are pinned, because some models run code downloaded from Hugging Face
  (`trust_remote_code`). Any way to make the app accept a catalog or a model other than
  the published one is a vulnerability.
- The release build: Python and its libraries are downloaded with verified hashes
  (`build/`), and so is the optional NVIDIA graphics card support downloaded by the app.

Out of scope: issues in third-party libraries already fixed upstream (do report them if
the bundled version is affected), and the SmartScreen warning: the installer is not
code-signed.
