# Il raffinamento a piena risoluzione — la domanda chiusa

Il bake-off principale (`MODEL-BAKEOFF.md`) aveva un cap a 8 MP che limitava il
fattore di upscale a 1,7×, cioè il regime in cui il raffinamento ha meno da
offrire. Questo run lo rimuove.

**Condizioni:** 3 foto PPM-100 senza cap — 24,0 MP (4000×6000), 15,6 MP
(4843×3229), 13,5 MP (3669×3669). Fattore di upscale: **3,8–5,9×** per il modello
a 1024², **1,8–2,9×** per quello a 2048². PyTorch CPU su PC A.

```powershell
python run_bakeoff.py --input input_bigres --gt input_bigres\_gt --out out_bigres \
  --models birefnet_matting,birefnet_hr_matting --refine none,guided,cf --max-pixels 0
```

## Medie sulle 3 foto

| configurazione | bordo-MAE | Grad | tempo totale |
|---|---|---|---|
| `birefnet_matting` + `none` | 0,1125 | 52,0 | 35–39 s |
| `birefnet_matting` + `cf` | 0,1260 | 47,3 | 61–83 s |
| **`birefnet_hr_matting` + `none`** | **0,0896** | 43,4 | 137–146 s |
| **`birefnet_hr_matting` + `cf`** | 0,1062 | **38,6** | 157–168 s |

## Il risultato: `cf` scambia accuratezza media per nitidezza del bordo

Il comportamento è **identico su entrambi i modelli**, e questo lo rende credibile:

- `cf` **migliora Grad** (52,0 → 47,3 e 43,4 → 38,6)
- `cf` **peggiora bordo-MAE** (0,1125 → 0,1260 e 0,0896 → 0,1062)

Closed-form matting produce bordi più contrastati e nitidi — cosa che l'errore di
gradiente premia — ma sposta i valori medi dell'alpha, cosa che il MAE punisce.
Non è un difetto: è un compromesso reale fra due nozioni diverse di "giusto".

Sulla foto più difficile (ppm_00, banda 4,90–6,34%, capelli mossi) il guadagno è
grande e non ambiguo:

| | none | cf |
|---|---|---|
| `birefnet_matting` Grad | 32,6 | **18,2** (−44%) |
| `birefnet_matting` bordo-MAE | 0,1268 | **0,1096** |
| `birefnet_hr_matting` Grad | 23,7 | **14,8** (−38%) |

Ispezione a 1:1 su quella foto: con `none` il magenta di diagnostica **filtra
attraverso la massa dei capelli** (alpha troppo basso); con `cf` i capelli sono
densi e le ciocche si leggono. Su capelli veri `cf` è visibilmente meglio.

## `guided` è definitivamente morto

Non vince mai, su nessuna foto, con nessun modello. E sulla foto da 24 MP fa danni
seri: bordo-MAE da 0,0866 a **0,1515** e Grad da 45,4 a **76,8** — quasi il doppio
dell'errore. Va rimosso dal prodotto, non tenuto come opzione economica.

Coerente con la misura diretta in `PIPELINE-FINDINGS.md`: il guided filter non
corregge l'errore di localizzazione perché fa un fit lineare locale di `src` sulla
guida, quindi riproduce l'alpha spostato. Il closed-form usa i colori di foreground
e background e lo corregge.

## Il costo di `cf` a piena risoluzione: il sospetto era fondato

| foto | banda | tempo di `cf` |
|---|---|---|
| 15,6 MP | 6,34% | **45,9 s** |
| 24,0 MP | 4,63% | **39,9 s** |
| 13,5 MP | 6,27% | 27,4 s |
| 15,6 MP (2048²) | 4,90% | 32,1 s |
| 24,0 MP (2048²) | 1,97% | 12,0 s |

Sul modello a 1024² questo **più che raddoppia** il tempo totale (38 s → 83 s).

> ⚠️ **CORREZIONE — la spiegazione che segue era sbagliata.** Avevo scritto che
> `estimate_alpha_cf` costruisse il sistema su tutti i pixel della finestra invece
> che sui soli incerti. **È falso**: leggendo il sorgente di pymatting, la riduzione
> `L_U = L[is_unknown, :][:, is_unknown]` c'è già, e `cf_laplacian` accetta
> `is_known` proprio per limitare il lavoro. La causa dei 14–23 s è quindi **ancora
> da determinare**, e va profilata stadio per stadio (`profile_cf.py`). Le ipotesi
> aperte sono in [`STATO.md`](STATO.md). Il *costo* misurato resta valido; è la
> spiegazione che non regge.

~~La causa è identificabile e correggibile: `_refine_band_closed_form` fa tiling con
finestre di 832×832 e `estimate_alpha_cf` costruisce il Laplaciano su tutti i
pixel della finestra, non solo sugli incerti — circa 692k incognite per tile, per
decine di tile, mentre gli incerti sono il 2–6%.~~

Per confronto, la foreground estimation costa 3–6,7 s a 24 MP: trascurabile.

## Conclusioni operative

**Il modello è `birefnet_hr_matting`.** Vince su entrambe le metriche e su ogni
foto, sia con cap sia a piena risoluzione. MIT.

**Spendere in risoluzione del modello batte spendere in raffinamento.**
`hr_matting` + `none` (bordo-MAE 0,0896) batte `matting` + `cf` (0,1260) su tutte
e tre le foto. Se c'è budget di tempo, va nel modello più grande, non nel
raffinatore.

**Se `cf` va incluso è una scelta percettiva, non una questione di metriche.**
+11% di nitidezza del bordo, −19% di accuratezza media, +20 s. Sui capelli
l'ispezione visiva dice `cf`; su soggetti a bordo netto dice `none`. Proposta:
`none` come default, `cf` come preset "massima qualità" — e la decisione finale
guardando le tue foto, non queste.

**Non tarare mai la larghezza della banda su un ground-truth binario** (vedi
`PIPELINE-FINDINGS.md`): premia sempre "nessun raffinamento".
