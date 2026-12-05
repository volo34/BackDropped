# Dove finiscono davvero i secondi di `cf`

Misurato il **2026-08-04/05** su **PC A** (PC A, i7-10750H 6c/12t, torch CPU, nessuna
CUDA utile). `cf` gira solo su CPU, quindi questi numeri valgono anche per la macchina con
la 2070: lì l'inferenza è 87× più veloce, il raffinamento no.

Strumenti: `profile_cf.py` (scala di risoluzioni, un tile campione, finestra unica),
`cf_geometry.py`, `cf_rtol.py`, `cf_precond.py`. Dati grezzi in `cf_profile_*.json`,
`cf_alltiles_*.json`, `cf_rtol_*.json`, `cf_precond_*.json`, `cf_optimization_verify.json`.

---

## 0. Avvertenza sui tempi: metà delle misure sono contese

I primi giri sono stati fatti mentre un secondo esperimento occupava la CPU. Il confronto
diretto, stesso file stesso modello a piena risoluzione:

| caso | conteso (`cpu%` prima) | pulito (`cpu%` prima) | rapporto |
|---|---|---|---|
| ppm_04 + `hr_matting` | 9,46 s (21,9%) | 9,51 s (0,8%) | 1,01 |
| ppm_08 + `hr_matting` | 15,44 s (11,2%) | 14,74 s (4,3%) | 1,05 |
| ppm_08 + `birefnet_matting` | 32,98 s (26,6%) | 24,77 s (3,2%) | **1,33** |
| ppm_04 + `birefnet_matting` | 49,47 s (37,1%) | 31,63 s (0,5%) | **1,56** |

I giri lunghi si sovrappongono di più all'altro carico e si gonfiano fino al **56%**, ben
oltre la soglia del 25% di `REPRODUCIBILITY.md`. **Valgono solo i `cf_alltiles_*`, tutti
misurati a macchina scarica.** Ogni numero qui sotto viene da quelli, salvo dove indicato.

## 1. Il costo, a piena risoluzione, sul percorso di produzione

Somma di **tutti** i tile misurati uno per uno (non estrapolati), tiling attivo:

| foto | modello | MP | banda | incerti | tile | `cf` reale |
|---|---|---|---|---|---|---|
| ppm_04 | `hr_matting` | 24,0 | 1,97% | 473k | 20 | **9,51 s** |
| ppm_08 | `hr_matting` | 13,5 | 3,78% | 509k | 22 | **14,74 s** |
| ppm_08 | `birefnet_matting` | 13,5 | 6,27% | 844k | 23 | **24,77 s** |
| ppm_04 | `birefnet_matting` | 24,0 | 4,63% | 1.110k | 21 | **31,63 s** |

**Il tempo non segue i megapixel**: la foto da 24 MP con banda stretta è la più veloce.
Segue la banda, cioè gli incerti.

Ripartizione per stadio, sommata su tutti i tile:

| stadio | ppm_04 hr | ppm_08 hr | ppm_08 matting | ppm_04 matting |
|---|---|---|---|---|
| `ichol` | 38% | 42% | 47% | 36% |
| `cg` | 34% | 39% | 40% | **53%** |
| `laplacian` | 20% | 14% | 10% | 7% |
| sottomatrici | 4% | 3% | 2% | 1% |

**`ichol` + `cg` = 76–89%.** Tutto il resto è rumore di fondo.

## 2. Le quattro ipotesi di STATO.md §2

**A — «il tiling moltiplica un costo fisso per finestra»: SMENTITA.**
La finestra unica è più veloce solo del **9–17%** (29,90 vs 32,98 s su ppm_08; 41,29 vs
49,47 s su ppm_04 — entrambe contese, ma il *rapporto* è misurato nello stesso giro).
Eliminare il tiling comprerebbe una frazione, non l'ordine di grandezza. E costerebbe
memoria: **6,1 GB di picco** contro **0,8 GB** del percorso a tile. Il tiling fa
esattamente il mestiere per cui `CF_MAX_UNKNOWN` è stato scritto.

Anzi, il tiling è in parte una *cura*: spezzando il dominio riduce il condizionamento di
ogni sottosistema. Su ppm_08 + `matting` la finestra unica fa **45** iterazioni di `cg`,
i 23 tile ne fanno **13–44 ciascuno**. È per questo che pareggia quasi, pur pagando
**1,18–1,41×** di area in più e risolvendo ogni pixel incerto **1,44–1,48 volte** per via
dei 96 px di contesto.

**B — «il fancy indexing su sparse»: SMENTITA.** `L_U` + `R` insieme sono **1–4%**.

**C — «i retry di `ichol`»: SMENTITA.** Lo shift `1e-3` è accettato al **primo tentativo**
su ogni finestra: la mitigazione `_ICHOL_SHIFTS` già scritta funziona e non c'è costo
nascosto di riprova. `ichol` resta comunque lo stadio più grosso, ma per il lavoro utile.

**D — «le iterazioni del `cg`»: CONFERMATA**, ma non nella forma che suggeriva.
Le iterazioni crescono con la dimensione del problema — **13 → 22 → 45 → 80** sulla scala
2 / 4 / 13,5 / 24 MP — *e* ogni iterazione costa di più perché `L_U` cresce
(0,023 → 0,071 → 0,321 → 0,337 s/iterazione). Non serve però tagliare `maxiter`: il
residuo finale è ~1e-8 contro un `maxiter` di 10000, cioè converge da sé molto prima. Il
problema è che il sistema è mal condizionato e il precondizionatore si indebolisce con la
scala. Vedi §4.

## 3. Due cose confermate, e una lezione di metodo

**`nnz == 25·n`, esattamente.** `cf_laplacian` alloca 25 entry per pixel della finestra
(`n*(4r+1)**2`), riempie gli indici su *tutti* i pixel senza guardare `is_known`, e la CSR
risultante ha `nnz/(25n) = 1,000000` su ogni finestra misurata, da 0,18 a 11,8 Mpx,
indipendente dalla frazione di incerti. **Ma governa la memoria, non i secondi**: lo
stadio `laplacian` è il 7% del tempo sulla foto da 24 MP. Era la mia ipotesi principale e
indicava la voce sbagliata.

**Il warm-up della JIT serve.** Prima passata / seconda = **1,13–1,25×**, e **1,64×** sul
solo `laplacian`. Misurare una volta sola avrebbe gonfiato il Laplaciano del 60%.

**La lezione: non estrapolare da un tile.** La prima versione stimava il costo come
`tempo_di_un_tile × n_tiles`. Contro il tempo reale quella stima sbaglia di
**0,71× e 2,05×** — in entrambe le direzioni, quindi non è nemmeno un limite superiore.
Misurando *tutti* i tile il conto torna: rapporto stima/realtà **0,96 / 0,97 / 1,00 /
1,04** sui quattro casi. Il modello del tiling era giusto, il campionamento no.

## 4. Cosa si può guadagnare, misurato

### La tolleranza del `cg`: poco, e da sola non basta

pymatting usa `rtol=1e-7` e `refine.py` non passava nessun `cg_kwargs`: quella tolleranza
era ereditata, non scelta. Un alpha a 16 bit ha quantizzazione 1/65535 = 1,5e-5, quindi si
risolveva ~150× più fine del passo rappresentabile. Sweep su ppm_08 + `matting`:

| `rtol` | `cf` | × | iterazioni | max&#124;Δ&#124; | px oltre 1/255 | bordo-MAE |
|---|---|---|---|---|---|---|
| 1e-7 | 25,33 s | 1,00 | 476 | — | 0 | 0,154102 |
| 1e-6 | 23,48 s | 0,93 | 403 | 2,9e-3 | **0** | 0,154094 |
| 1e-5 | 22,37 s | 0,88 | 310 | 2,4e-2 | 34.268 | 0,153930 |
| 1e-4 | 19,20 s | 0,76 | 200 | 4,5e-1 | 238.895 | 0,153411 |
| 1e-3 | 17,21 s | 0,68 | 78 | 1,0 | 580.607 | 0,197949 |

Tagliando il 58% delle iterazioni il tempo scende solo del 24%, **perché `ichol` è un
costo fisso che non dipende dalla tolleranza**: il pavimento è ~15,6 s su 25,3 s. E oltre
1e-5 l'alpha si rompe davvero (`max|Δ| = 1,0`: pixel che ribaltano).

### Il precondizionatore: qui c'è l'ottimo

`ichol` ha `discard_threshold` (default 1e-4), mai toccato. Più alto = fattorizzazione più
rada, più veloce da costruire, più debole, quindi più iterazioni. I due costi si scambiano
il lavoro:

| configurazione | ppm_08+`matting` | × | ppm_04+`hr_matting` | × | iterazioni (ppm_08) |
|---|---|---|---|---|---|
| `ichol` dt=1e-4 *(era il default)* | 25,94 s | 1,00 | 10,44 s | 1,00 | 476 |
| **`ichol` dt=1e-3** | **18,70 s** | **0,72** | **9,39 s** | **0,90** | 689 |
| `ichol` dt=1e-2 | 37,30 s | 1,44 | 19,20 s | 1,84 | 3.629 |
| `ichol` dt=1e-1 | 54,71 s | 2,11 | 29,86 s | 2,86 | 10.452 |
| `jacobi` | 100,80 s | 3,89 | 53,99 s | 5,17 | 44.879 |

Oltre 1e-3 il `cg` esplode e mangia tutto ciò che la fattorizzazione risparmia. `jacobi`,
il precondizionatore più economico possibile, è **4–5× peggiore**: costruire `ichol` è
lavoro che si ripaga.

### Applicato

`refine.py` ora usa `_ICHOL_DISCARD_THRESHOLD = 1e-3` e `_CG_RTOL = 1e-6`. Verifica
vecchio-contro-nuovo su tutte e quattro le combinazioni con alpha in cache:

| foto | modello | prima | dopo | × | max&#124;Δ&#124; | px oltre 1/255 | bordo-MAE prima → dopo |
|---|---|---|---|---|---|---|---|
| ppm_08 | `birefnet_matting` | 25,37 s | 18,05 s | **0,71** | 1,8e-3 | 0 | 0,154102 → 0,154098 |
| ppm_08 | `hr_matting` | 15,88 s | 13,19 s | **0,83** | 2,0e-3 | 0 | 0,119806 → 0,119812 |
| ppm_04 | `hr_matting` | 10,89 s | 8,90 s | **0,82** | 1,0e-3 | 0 | 0,083977 → 0,083975 |
| ppm_04 | `birefnet_matting` | 35,45 s | 34,42 s | **0,97** | 7,2e-3 | 23 | 0,114418 → 0,114418 |

**Il guadagno non è uniforme**: 17–29% su tre casi, **quasi nulla sul quarto** — che è
anche il più pesante. Su ppm_04 + `matting` (1,11 M incerti, i tile più carichi) dt=1e-3
indebolisce già abbastanza da annullare il risparmio: è lo stesso incrocio che gli altri
casi incontrano a 1e-2, solo anticipato. Non peggiora mai, ma non è una vittoria da citare
come "−29%": è **da −29% a −3%**.

La qualità non cambia: al massimo **23 pixel su 24 M** si muovono di più di 1/255, e il
bordo-MAE è stabile fino alla quinta cifra. `test_refine.py` passa tutti gli 8 gruppi.

**Avvertenza per i confronti futuri**: i numeri di `cf` in `MODEL-BAKEOFF.md` e
`BIGRES-BAKEOFF.md` sono stati prodotti con dt=1e-4 / rtol=1e-7. Le differenze sono nella
quinta cifra del bordo-MAE, ma non sono zero: un confronto bit-per-bit contro quei file
non tornerà più.

## 5. La larghezza della banda: la regola attuale è al contrario

`_adaptive_band_px` allarga la banda al crescere del downscale:

```python
band = clip(2 + 2*log2(scale), 2, 12)
```

Il ragionamento scritto nel codice è che un pixel del modello copre più struttura reale
quando il downscale è aggressivo, quindi conviene una banda più larga per non perdere i
capelli sottili. **Non era mai stato verificato. La misura dice il contrario.**

Sweep di `band_px` da 2 a 12 sulle quattro combinazioni con alpha in cache
(`cf_band_*.json`). La qualità è deterministica, quindi questi ordinamenti sono fatti,
non misure rumorose. Estratto ai due estremi utili:

| caso | scale | auto | `cf` @auto | Grad @auto | `cf` @3 | Grad @3 | × tempo | Δ Grad |
|---|---|---|---|---|---|---|---|---|
| ppm_04 + `hr_matting` | 2,93× | 5 | 8,76 s | 35,84 | 8,15 s | 33,94 | 0,93 | **−5,3%** |
| ppm_04 + `birefnet_matting` | 5,86× | 7 | **34,70 s** | 42,95 | **10,57 s** | 37,24 | **0,30** | **−13,3%** |
| ppm_08 + `hr_matting` | 1,79× | 4 | 13,48 s | 65,27 | 11,71 s | 66,13 | 0,87 | +1,3% |
| ppm_08 + `birefnet_matting` | 3,58× | 6 | 17,49 s | 80,69 | 11,04 s | 65,52 | 0,63 | **−18,8%** |

Una **banda fissa a 3** batte la regola adattiva su:

- **bordo-MAE: 4 casi su 4**
- **Conn: 4 su 4** — e questa risponde all'obiezione ovvia. `Conn` misura proprio le
  strutture che si spezzano, ed è **monotona crescente con la banda** in tutti e quattro
  i casi. Allargare la banda non protegge i capelli sottili: li degrada.
- **SAD: 4 su 4**
- **Grad: 3 su 4** (l'eccezione è ppm_08 + `hr_matting`, dove l'ottimo è 4–5 e la banda 3
  perde l'1,3%)
- **tempo: 4 su 4**, con un totale di 39,73 s → 30,90 s (**0,78×**) sui tre casi in cui
  l'automatico è stato misurato direttamente, e **0,30×** sul peggiore.

Il caso peggiore è il più istruttivo: `birefnet_matting` su 24 MP fa `scale = 5,86`, la
regola porta la banda a 7, e a quel punto **`cf` non solo costa 34,70 s ma peggiora
tutto** — il Grad passa da 37,24 (banda 3) a 42,95, e a banda 10 supera anche il baseline
`none` (45,44). Più la banda è larga, più `cf` ha spazio per allontanare l'alpha dal vero.

Nota per la §4 del `STATO.md`: **la banda larga era una precauzione contro un problema che
non si verifica**, ed è la stessa famiglia di errore della trappola #8 — tarare su un
ragionamento invece che su una misura.

### Correzione a quanto avevo scritto sopra

Nella prima stesura avevo scritto che «il costo va come ~incerti^1,7». **Quell'esponente
non vale per la banda.** Viene dalla scala di risoluzioni, dove crescono insieme gli
incerti *e* l'area delle finestre. Cambiando solo la banda a risoluzione fissa la
geometria del tiling resta quasi la stessa e l'esponente misurato è **0,53–1,49**, cioè
grosso modo lineare e molto variabile. La banda resta la leva più redditizia, ma perché
migliora *anche la qualità*, non perché il costo esploda.

## 6. Cosa resta

`cf` costava **8,8–34,7 s** con la vecchia regola e costa **7,8–14,0 s** a banda 4
(§8 spiega perché 4 e non 3). Restano due leve, non più tre:

1. **La geometria del tiling.** `CF_TILE=640` e `CF_TILE_CONTEXT=96` non sono mai stati
   misurati. Il contesto fa risolvere ogni incerto **1,44–1,48 volte**; tile più grandi
   riducono la sovrapposizione ma peggiorano il condizionamento. C'è un ottimo e non è
   stato cercato. Con la banda a 3 il margine però si è ristretto parecchio.
2. **Un precondizionatore che regga la scala.** È il vero limite di fondo: `ichol` si
   indebolisce al crescere del dominio. Un multigrid algebrico (pyamg) lavora su matrici
   sparse SPD qualunque e sarebbe il candidato giusto per `L_U`.

## 7. E l'occhio? Le metriche sono unanimi, la vista molto meno

`STATO.md` §1 dice che includere `cf` è **una scelta percettiva, non metrica**. Vale
anche per quanto larga farla, quindi le metriche di §5 non bastano a decidere.
`cf_band_crops.py` genera ritagli 1:1 sulle finestre più difficili (scelte **una volta
sola** con `find_critical_crops`, così tutte le varianti vengono giudicate sullo stesso
pezzo di foto), composti su magenta più la striscia dell'alpha in grigio. Output in
`cf_band_crops/`.

Guardati, dicono una cosa più sfumata dei numeri:

- **Capelli controluce (ppm_00, due ritagli).** Fra banda 2, 3 e 6 la differenza è
  **marginale**: tutte e tre recuperano le ciocche che il baseline `none` perde in una
  sbavatura. Sul primo ritaglio la banda 6 tiene semmai la massa dei capelli un filo più
  densa; sul secondo sono praticamente indistinguibili. **Qui il vantaggio metrico della
  banda stretta non si vede.**
- **Vetro (ppm_08, primo ritaglio).** La finestra più difficile di questa foto non sono i
  capelli ma il **bicchiere** in mano al soggetto — `find_critical_crops` va dove ci sono
  più pixel semitrasparenti, e il vetro ne ha più di tutto. Lì la banda stretta è
  visibilmente più pulita: a banda 6 l'alpha del vetro si impasta, a 2–3 il bordo e la
  spirale restano leggibili.

Quindi: le metriche dicono stretta, l'occhio dice «stretta o uguale, mai peggio», e il
tempo dice stretta. Ma la differenza percettiva sui capelli è abbastanza piccola da
non giustificare da sola il cambio: **il motivo per farlo è il tempo** (0,30× nel caso
peggiore) **a parità di resa visibile**.

**Il limite di questo studio**: quattro combinazioni, tre foto, tutte e tre ritratti
PPM-100 — verificato guardandole, non assunto. Un colpo di fortuna: il ritaglio critico
di ppm_08 è vetro, quindi un punto dato su una delle categorie difficili c'è, e depone a
favore della banda stretta. Restano non provati tulle, reti e pelo animale:
**`bakeoff/input/` è ancora vuota.**

## 8. La soglia che ha fatto scartare il 3 — e come è saltata fuori

La banda 3 era stata decisa e applicata. **`test_refine.py` l'ha bocciata**: il gruppo
degli invarianti del raffinamento è passato da verde a rosso su una sola asserzione,
«`cf` batte il baseline `none`» — 0,0024 contro 0,0005.

La scena sintetica di quel test ha un bordo vero morbido su **12 px nativi**, cioè 3 px
alla griglia del modello (`scale` 4). Sweep della banda su quella scena:

| banda | 2 | 3 | 4 | 5 | 6 |
|---|---|---|---|---|---|
| errore, downsample perfetto | 0,00241 | 0,00244 | **0,00000** | **0,00000** | **0,00000** |
| errore, con errore di modello | 0,00351 | 0,00359 | 0,00278 | 0,00086 | **0,00000** |

Non è una degradazione graduale, è una **soglia**. Sotto la 4 la banda non copre la
transizione vera: il trimap dichiara CERTI dei pixel genuinamente semitrasparenti, e
`cf` li inchioda a 0 o 1. Da 4 in su ricostruisce l'alpha **esattamente**.

Perché le foto vere non lo mostrano: i bordi di PPM-100 sono molto più netti di quella
scena costruita. Ma un soggetto **fuori fuoco o mosso** ha esattamente bordi così — ed è
il caso in cui `cf` serve di più (il bake-off aveva misurato Grad −44% proprio sulla foto
con i capelli mossi). Lo sweep su tre ritratti a fuoco non poteva vederlo.

**Decisione: banda 4**, la più stretta che soddisfa entrambe le evidenze. Prende gran
parte del guadagno di tempo (**0,64×** in totale, da 74,43 s a 47,78 s sulle quattro
combinazioni) senza cadere sotto la soglia. `test_refine.py` torna verde su tutti gli
8 gruppi.

| caso | legacy | @legacy | @4 | × tempo | Δ Grad |
|---|---|---|---|---|---|
| ppm_04 + `hr_matting` | 5 | 8,76 s | 7,78 s | 0,89 | +0,3% |
| ppm_04 + `birefnet_matting` | 7 | 34,70 s | 14,03 s | **0,40** | −11,5% |
| ppm_08 + `hr_matting` | 4 | 13,48 s | 13,48 s | 1,00 | 0,0% |
| ppm_08 + `birefnet_matting` | 6 | 17,49 s | 12,49 s | 0,71 | −10,3% |

**La regola giusta non è comunque un numero fisso.** Entrambe le regole provate — la
vecchia (dal fattore di downscale) e la nuova (una costante) — ignorano l'unica cosa che
conta: **quanto è già morbido il bordo nell'alpha grezzo**. La banda deve coprire la
transizione che c'è, e quella si può misurare sul posto (larghezza della zona
0,05 < a < 0,95, cioè area della zona morbida diviso perimetro del contorno a 0,5).
È il seguito naturale, e non è stato fatto.

**Nota di metodo.** Questo è il secondo caso in questa sessione in cui un test ha
smentito una conclusione tratta da una misura su foto vere. Il primo era la stima da un
tile solo. Vale la pena dirlo: le tre foto di `input_bigres` sono un campione stretto, e
la scena sintetica — proprio perché artificiale e con alpha noto esatto — copre un regime
che loro non contengono.

## 9. Fuori dal test set: 8 foto da Pexels, e il costo esplode

Tutto sopra viene da tre ritratti PPM-100 a fuoco. Otto foto scaricate da Pexels
(licenza Pexels, uso libero; in `bakeoff/input/`, che è in `.gitignore`) coprono le
categorie mai provate. **Niente ground-truth**, quindi niente bordo-MAE, Grad, SAD o
Conn: si misura solo ciò che si può misurare senza un riferimento. Strumento:
`probe_wild.py`, dati in `wild_bands_*.json` e `wild_cf_*.json`, modello
`birefnet_matting` su CPU, macchina scarica.

Set finale: **16 foto**, incluse le due categorie che mancavano (reti, soggetti multipli
sovrapposti). Tutti i tempi a banda 4, macchina scarica.

| foto | MP | alpha morbido | banda @4 | incerti | finestre | area finestre | **`cf`** |
|---|---|---|---|---|---|---|---|
| capelli_controluce | 24,0 | 8,74% | 12,76% | 3,06 M | 38 | 23,6 Mpx | **213,5 s** |
| tulle_closeup | 10,7 | **40,71%** | **55,94%** | 5,97 M | 29 | 16,8 Mpx | **93,1 s** |
| capelli_ricci | 24,0 | 5,39% | 8,05% | 1,93 M | 32 | 20,6 Mpx | 44,5 s |
| tulle_donna | 24,0 | 2,11% | 3,88% | 0,93 M | 19 | 10,6 Mpx | 38,9 s |
| capelli_afro | 24,0 | 3,83% | 6,34% | 1,52 M | 37 | 22,8 Mpx | 36,8 s |
| vetro_calice | 11,3 | 8,21% | 10,02% | 1,13 M | 7 | 3,8 Mpx | 29,8 s |
| rete_dettaglio | 10,0 | 6,13% | 15,01% | 1,51 M | 28 | 15,9 Mpx | 17,3 s |
| rete_bokeh | 9,0 | 10,99% | **29,15%** | 2,62 M | 28 | 14,6 Mpx | **16,5 s** |
| rete_recinto | 9,0 | 2,38% | 9,56% | 0,86 M | 24 | 14,1 Mpx | 12,0 s |
| pelo_fluffy | 9,3 | 4,09% | 5,89% | 0,55 M | 13 | 6,9 Mpx | 11,7 s |
| multi_donne | 10,7 | 2,44% | 4,09% | 0,44 M | 11 | 6,9 Mpx | 10,7 s |
| mosso_studio | 24,0 | 1,18% | 2,66% | 0,64 M | 17 | 11,0 Mpx | 10,6 s |
| multi_amici | 10,7 | 1,89% | 5,00% | 0,53 M | 25 | 13,0 Mpx | 10,2 s |
| mosso_capelli | 10,7 | 2,86% | 4,98% | 0,53 M | 9 | 5,6 Mpx | 8,9 s |
| multi_abbraccio | 13,5 | 1,41% | 2,91% | 0,39 M | 1 | 10,0 Mpx | 8,2 s |
| pelo_retriever | 10,7 | 0,51% | 1,17% | 0,12 M | 1 | 0,8 Mpx | 1,2 s |

### Il numero che conta: `cf` costa da 1,2 s a 213 s

Su PPM-100, dopo l'ottimizzazione, il range era **7,8–14,0 s**. Nel mondo vero è
**1,2–213,5 s**: quasi **quattro minuti** per una singola foto (capelli controluce che
volano, 24 MP). **Il range derivato da PPM-100 sottostimava il caso peggiore di 15×.**
Per un prodotto che promette «click destro → il cutout compare accanto all'originale»
questo è un problema di premessa, non di taratura.

E il costo **non segue nessuna delle grandezze ovvie**. Due esempi che demoliscono le
spiegazioni facili:

- `rete_bokeh` ha **2,62 M** di incerti e costa **16,5 s**; `capelli_controluce` ne ha
  3,06 M e costa **213,5 s**. Stesso ordine di incerti, **13× di differenza**.
- `tulle_closeup` ha **il doppio** degli incerti di `capelli_controluce` e costa **meno
  della metà**.

La ripetibilità di questi tempi è quella di sempre: fra due giri gli stessi casi hanno
dato 222,3 → 213,5 s e 111,1 → 93,1 s, cioè fino al **16%** di scarto. Le conclusioni qui
sotto poggiano su rapporti di 13×, non su quel margine.

### `band_px` conta molto meno qui, ed è una buona notizia

Escursione della banda incerta fra `band_px` 2 e 6:

- vetro: 9,77% → 10,24%, cioè **+5%**
- tulle_closeup: 54,61% → 57,02%, **+4%**
- pelo_fluffy: 5,46% → 6,31%, **+16%**
- ritratti PPM-100 (per confronto): 3,83% → 10,71%, **+180%**

Il motivo è in `build_trimap`: la banda è l'**unione** dei pixel intrinsecamente incerti
del modello e di un anello morfologico. Quando il modello produce già un alpha molto
morbido — vetro, tulle, pelo — domina il primo termine e `band_px` quasi non tocca nulla.
Quindi **il parametro pesa sui bordi netti, cioè dove sbagliarlo costa meno**, e la
scelta di §8 è a basso rischio proprio sui soggetti difficili. Va anche detto che
`build_trimap` fa già, per costruzione, parte di quell'adattamento alla morbidezza che
in §8 avevo indicato come la regola giusta.

Dove però `band_px` agisce, agisce più che sui ritratti: fra banda 3 e banda 4 cambiano
**0,67%–4,24% dei pixel** di più di 1/255, con `max|Δ|` fino a **0,85**. Senza
ground-truth non si può dire quale sia meglio — serve l'occhio, e i ritagli sono in
`cf_band_crops/`.

### Una categoria dove il problema non è `cf`

`tulle_closeup` è tulle bianco su bianco **senza soggetto saliente**. Il modello produce
un alpha morbido al 40,71% e una banda al 55,94%: non è un cutout, è una mappa di
trasparenza dell'intera immagine. Nessuna taratura di `cf` salva questo caso; serve un
soggetto, cioè la selezione (Fase 4).

## 10. Si può stimare il costo prima di pagarlo? Sì, ma solo risolvendo

La politica di `STATO.md` §7 — guardia di budget, o tempo mostrato prima di partire —
regge solo se il costo è prevedibile. Tre strade provate, in ordine di economicità.

**1. Geometria (`cf_cost_model.py`): NO.** Predittori tutti noti dal trimap, cioè in meno
di un secondo. 16 punti, costo da 1,2 a 213,5 s:

| modello | R² (log) | errore mediano | sottostima peggiore |
|---|---|---|---|
| a · incerti^1,10 | 0,779 | 26,5% | 3,21× |
| a · area_finestre^1,03 | 0,552 | 65,9% | 4,74× |
| a · incerti^0,93 · area^0,25 | **0,793** | 24,4% | **3,15×** |
| a · incerti^1,03 · finestre^0,08 | 0,781 | 28,4% | 3,23× |

Il migliore stima **67,8 s** per `capelli_controluce`, che ne costa **213,5**. Sottostima
di 3,15× proprio il caso che la guardia dovrebbe intercettare: inutilizzabile.

**2. Contrasto locale nella banda (`cf_contrast.py`): NO.** L'ipotesi era il
condizionamento — il Laplaciano di Levin inverte la covarianza locale dei colori
regolarizzata con `epsilon`, quindi dove l'immagine è piatta il sistema è mal
condizionato e il `cg` itera di più. Misurato: correlazione col costo per Mpx-incerto
**r = −0,144**, cioè nulla, e aggiungerlo al modello porta l'R² da 0,793 a 0,798 lasciando
la sottostima peggiore a 3,16×. **Ipotesi smentita**, e nel verso opposto a quello atteso:
`rete_bokeh` ha contrasto *più basso* di `capelli_controluce` ed è 13× più veloce.

**3. Risolvere qualche tile e scalare (`cf_probe_estimate.py`): SÌ.** Tre tile su ~30:

| | rapporto stima/reale |
|---|---|
| tutti e 16 i casi | **0,85× – 1,28×** |
| mediano | 1,09× |
| sottostima peggiore | **1,18×** |

Tende a **sovrastimare**, che per una guardia è il verso giusto. Ma ci sono voluti due
tentativi, ed entrambi i difetti erano miei:

- *Tile equispaziati in ordine raster*: cadono su finestre quasi vuote. Stima **0,2 s**
  su un lavoro da 93 s — sbagliata di 512×.
- *Tile con più incerti*: sono proprio quelli **senza pixel certi di FG o BG**, che il
  solver salta perché il sistema è indeterminato. Cronometravano il lavoro che non si
  farà. Stessa stima di 0,2 s.

Corretto: la solvibilità si controlla sul trimap (serve almeno un pixel FG **e** uno BG
nella finestra), i tile non solvibili escono dal conteggio, si scelgono i campioni per
quantili del carico e **si estrapola sugli incerti**, non sul numero di tile.

**La sonda non è un costo aggiuntivo.** Costa il 29% del lavoro totale (mediano), ma sono
soluzioni di tile **vere**: la pipeline le calcolerebbe comunque. `_cf_on_window` legge
solo `image` e `trimap`, mai l'alpha in costruzione, quindi l'ordine dei tile non cambia
il risultato e si possono risolvere in ordine di carico. La forma implementabile è:

1. trimap → tile, carico e solvibilità di ognuno (meno di un secondo, niente solver);
2. si risolvono i tile in ordine di carico decrescente;
3. dopo i primi 3 si estrapola il totale dal lavoro fatto e si mostra la stima;
4. barra di avanzamento e annullamento, sul ciclo dei tile che esiste già.

Nessun lavoro sprecato, e la stima migliora andando avanti.

## 11. Guardando i cutout finiti: le cuciture fra tile si vedono

Generati i 16 cutout completi (`make_cutouts.py`: alpha in cache → `cf` → foreground
estimation → PNG 16 bit con alpha), in `out_cutouts/`. Guardando il ritaglio 1:1 di
`capelli_controluce` — il caso da 211 s — c'è un **gradino verticale perfettamente
dritto** nell'alpha dove nell'immagine non c'è nessun bordo.

Verificato contro la griglia dei tile invece di dedurlo. Salto medio di alpha per
colonna, sulle colonne che stanno nella banda:

| colonna | salto | distanza dal confine di tile |
|---|---|---|
| 3199 | **0,227** | **1 px** |
| 3839 | **0,185** | **1 px** |
| 1279 | **0,084** | **1 px** |
| mediana su tutte le colonne della banda | 0,0083 | — |

I tre salti maggiori cadono **a un pixel** dai confini di tile (1280, 3200, 3840) e
valgono fino a **27× il salto tipico**. `CF_TILE_CONTEXT = 96` li attenua ma **non li
elimina**: il commento in `refine.py` dice che «il contesto è quello che evita le
discontinuità ai confini fra tile», e questa misura lo smentisce.

Non tutti i confini cuciono male (media su tutti i confini 0,0151, cioè 1,8× la
mediana): dipende da quanto il contesto basta a vincolare quella zona. Ma dove sbaglia,
sbaglia in modo visibile.

Perché non era emerso prima: i casi PPM-100 hanno 20–23 tile su contenuti più uniformi;
questo ne ha 38 su un cielo in gradiente, cioè la situazione peggiore per un solver che
deve accordarsi fra finestre indipendenti.

### Risolto: le finestre si fondono invece di tagliarsi

`_refine_band_closed_form` ora accumula **l'intera finestra** con un peso che sfuma sul
bordo (`_blend_weight`, rampa lineare su `CF_TILE_CONTEXT` px, mai nulla) e divide per la
somma dei pesi. Le zone sovrapposte sono la media pesata dei tile che le coprono.

| colonna | prima | dopo | |
|---|---|---|---|
| 3199 | 0,2271 | **0,0070** | −32× |
| 3839 | 0,1848 | **0,0068** | −27× |
| 1279 | 0,0838 | 0,0834 | invariata |
| mediana sulle colonne della banda | 0,0083 | 0,0081 | — |

Le due cuciture vere scendono **al livello della mediana**, cioè spariscono.

**Correzione alla diagnosi qui sopra: le cuciture erano due, non tre.** La colonna 1279
non si muove, e le colonne 1301, 1305, 1311 hanno salti di 0,10–0,11 stando a 21–31 px da
qualunque confine: lì c'è un bordo vero della foto, e 1279 gli appartiene. Stava a 1 px da
un confine per coincidenza. Se fosse stata una cucitura sarebbe crollata come le altre.

Costo e qualità, a banda 4 sui casi con ground-truth:

| caso | `cf` prima | dopo | bordo-MAE prima | dopo |
|---|---|---|---|---|
| ppm_08 + `birefnet_matting` | 12,49 s | 13,4 s | 0,143200 | 0,143686 |
| ppm_04 + `hr_matting` | 7,78 s | 8,0 s | 0,081510 | 0,081454 |

**+3–7% di tempo, qualità invariata** (±0,3% sul bordo-MAE, in direzioni opposte). La
fusione si paga in scritture, non in soluzioni: il numero di sistemi risolti non cambia.
Il guadagno non è nella metrica — è che non ci sono più righe dritte nell'alpha.

### Stima e annullamento, sullo stesso ciclo

Insieme alla fusione, `_refine_band_closed_form` prende `progress` e `should_cancel`:

- le finestre si enumerano con **carico e solvibilità** noti dal trimap, e quelle senza
  pixel certi di FG o BG si escludono **prima** (su `capelli_controluce` sono 7 su 38);
- si risolvono **dalla più carica alla meno**, e dopo `_ESTIMATE_AFTER_TILES = 3` la
  `progress` riporta la stima del totale;
- `should_cancel()` interrompe con `CfCancelled`, **senza risultato parziale**: un `cf`
  a metà lascerebbe una parte della banda raffinata e una no, cioè esattamente la
  cucitura che abbiamo appena tolto.

Stima dopo 3 tile contro il reale, su 8 casi misurati: **0,80× – 1,34×**. Risolvere
prima i tile più carichi sposta la stima verso l'alto (su `capelli_controluce` 298 s
contro 223 reali) e poi la fa convergere dal basso: 262 s a 10 tile, 235 a 20, 223 a 31.
Per un preavviso è il verso giusto — l'utente vede un tempo che scende, non che sale.

### Un'osservazione sollevata e poi smentita

Guardando i ritagli del pelo, l'alpha di `cf` sembrava **a blocchi** contro un `none`
liscio. Verificato in due modi: la ricerca di un periodo dominante dei gradini non trova
un picco netto (plateau debole a 32–40 px, incompatibile sia con i 2,98 px della griglia
del modello sia con i 640 px del tiling), e un ingrandimento 11× con la griglia del
modello sovrapposta mostra **grana per pixel a risoluzione nativa, non allineata alla
griglia**. È il dettaglio che `cf` aggiunge, non un artefatto. L'impressione era
sbagliata.

**Cosa NON funziona, verificato prima di provarlo**: `pymatting.preconditioner.vcycle`
non è applicabile. Vuole `shape` e fa coarsening su una **griglia rettangolare**, mentre
`L_U` è il sistema ridotto ai soli pixel incerti, che griglia non è. Usarlo obbligherebbe
a passare alla formulazione a penalità sull'intera finestra — un sistema **~16× più
grande** in dimensione, visto che gli incerti sono il 6% dei pixel. Niente in pymatting lo
usa, ed è l'unico riferimento a `vcycle` nel pacchetto.
