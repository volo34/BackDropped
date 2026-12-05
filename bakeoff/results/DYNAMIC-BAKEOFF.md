# `birefnet_dynamic` a risoluzione variabile — l'ipotesi non regge

Esperimento mai eseguito prima, ora eseguito. **Esito: ipotesi falsificata sulla
qualita', confermata sul meccanismo.** `cf` non esce dal percorso critico.

Macchina: PC A (PC A), i7-10750H 6c/12t, CPU fp32, `OMP_NUM_THREADS=4`.
Test set: `input_bigres`, 3 foto (13,5 / 15,6 / 24,0 MP), alpha GT morbido PPM-100.

---

## ⚠️ I TEMPI DI QUESTO DOCUMENTO SONO MISURATI SOTTO CONTESA

Questi run sono girati con `OMP_NUM_THREADS=4` su 6 core **mentre un secondo agente
profilava il closed-form matting** sulla stessa macchina. **Nessun tempo qui e'
confrontabile con i tempi in `results/`**, che sono stati misurati a macchina libera.
Li riporto perche' gli ordini di grandezza e i *rapporti interni allo stesso run*
restano informativi, non perche' siano numeri di riferimento.

**La qualita' invece e' valida**: e' deterministica, e l'ho verificato due volte in
questo stesso giro (vedi sotto). E' la qualita' che decide la domanda.

---

## 1. La verifica anti-regressione, richiesta e passata

La modifica a `run_bakeoff.py` non deve cambiare nulla su un modello a risoluzione
fissa. Controllo: `birefnet_matting` (1024 fisso) con `--res 0`, `--refine none`,
contro il record gia' presente in `results-PC_A-out_bigres.json`.

| foto | bordo-MAE baseline | bordo-MAE con `--res 0` | differenza |
|---|---|---|---|
| ppm_00 | `0.12675000` | `0.12675000` | **`0.00000000`** |
| ppm_04 | `0.08658000` | `0.08658000` | **`0.00000000`** |
| ppm_08 | `0.12416000` | `0.12416000` | **`0.00000000`** |

Esteso a tutte le metriche (`band_mae`, `grad`, `sad`, `mse`, `conn`, `iou`) e a
`band_fraction`: **divergenza massima `0.0`**. `model_res` continua a registrare
`1024`. La modifica non ha rotto niente.

**Secondo controllo, gratis**: `dynamic` @2304 `none` e' stato misurato due volte in
run separati (`out_dyn2304` e `out_dyn2304cf`). Divergenza massima su tutte le
metriche: **`0`**. Il determinismo della qualita' regge anche a 2304.

---

## 2. La tabella del confronto

`refine none` = alpha grezzo upscalato, nessuna correzione. `upscale` = lato nativo
piu' lungo / risoluzione del modello. `banda%` = frazione di pixel incerti nel trimap
a risoluzione nativa (`band_fraction` dal JSON, non ricalcolata).

| foto | MP | modello | res | upscale | refine | banda% | **bordo-MAE** | Grad | SAD | infer s ᶜ | refine s ᶜ | RSS GB |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| ppm_00 | 15,6 | dynamic | 1024 | 4,73x | none | 5,07 | 0,1496 | 34,7 | 130,0 | 34,0 | 0,82 | 4,8 |
| ppm_00 | 15,6 | dynamic | 1536 | 3,15x | none | 4,15 | 0,1512 | 35,0 | 125,3 | 74,2 | 2,49 | 8,1 |
| ppm_00 | 15,6 | dynamic | 2304 | 2,10x | none | 2,95 | 0,1688 | 37,5 | 143,2 | 166,0 | 0,22 | 15,9 |
| ppm_00 | 15,6 | dynamic | 2304 | 2,10x | cf | 2,95 | 0,1372 | 20,8 | 111,9 | 156,3 | 21,42 | 16,3 |
| ppm_00 | 15,6 | **hr_matting** | 2048 | 2,36x | **none** | 4,90 | **0,0864** | 23,7 | 70,4 | 133,0 ᵃ | 0,30 ᵃ | 12,3 |
| ppm_00 | 15,6 | hr_matting | 2048 | 2,36x | cf | 4,90 | 0,1148 | 14,8 | 90,0 | 133,0 ᵃ | 32,05 ᵃ | 12,3 |
| ppm_04 | 24,0 | dynamic | 1024 | 5,86x | none | 4,61 | 0,0933 | 47,9 | 47,0 | 30,3 | 0,71 | 5,8 |
| ppm_04 | 24,0 | dynamic | 1536 | 3,91x | none | 2,66 | 0,0827 | 43,4 | 41,7 | 73,3 | 1,37 | 8,6 |
| ppm_04 | 24,0 | dynamic | 2304 | 2,60x | none | 1,55 | 0,0735 | 41,7 | 35,9 | 144,0 | 1,82 | 16,3 |
| ppm_04 | 24,0 | dynamic | 2304 | 2,60x | cf | 1,55 | 0,0737 | 31,7 | 36,0 | 151,2 | 7,50 | 16,3 |
| ppm_04 | 24,0 | **hr_matting** | 2048 | 2,93x | **none** | 1,97 | **0,0695** | 32,7 | 34,7 | 139,3 ᵃ | 1,21 ᵃ | 12,5 |
| ppm_04 | 24,0 | hr_matting | 2048 | 2,93x | cf | 1,97 | 0,0840 | 35,8 | 42,3 | 139,3 ᵃ | 12,03 ᵃ | 12,5 |
| ppm_08 | 13,5 | dynamic | 1024 | 3,58x | none | 6,02 | 0,1581 | 100,7 | 93,1 | 31,6 | 0,69 | 5,8 |
| ppm_08 | 13,5 | dynamic | 1536 | 2,39x | none | 3,67 | 0,1710 | 108,9 | 97,1 | 71,2 | 3,23 | 8,6 |
| ppm_08 | 13,5 | dynamic | 2304 | 1,59x | none | 1,85 | 0,1766 | 122,9 | 100,4 | 163,5 | 0,22 | 16,3 |
| ppm_08 | 13,5 | dynamic | 2304 | 1,59x | cf | 1,85 | 0,1519 | 68,7 | 87,1 | 159,8 | 5,24 | 16,3 |
| ppm_08 | 13,5 | **hr_matting** | 2048 | 1,79x | **none** | 3,78 | **0,1128** | 73,9 | 65,9 | 139,8 ᵃ | 0,17 ᵃ | 12,5 |
| ppm_08 | 13,5 | hr_matting | 2048 | 1,79x | cf | 3,78 | 0,1198 | 65,3 | 70,3 | 139,8 ᵃ | 18,03 ᵃ | 12,5 |

ᵃ da `results-PC_A-out_bigres.json`, **macchina libera** — riusato, non
ricalcolato. ᶜ misurato **sotto contesa**: non confrontabile con ᵃ.

Fonti: `results-PC_A-out_dyn{1024,1536,2304,2304cf}.json` (nuovi),
`results-PC_A-out_bigres.json` (preesistente).

---

## 3. La risposta alla domanda

> **`dynamic` @2304 + `none` batte `hr_matting` @2048 + `cf`?**

**No. Perde su 2 foto su 3 sul bordo-MAE, e su 3 su 3 sul Grad.**

| foto | dyn@2304 `none` | hr@2048 `cf` | delta bordo-MAE | | Grad dyn | Grad hr | |
|---|---|---|---|---|---|---|---|
| ppm_00 | 0,1688 | 0,1148 | **+0,0539** | perde | 37,5 | 14,8 | perde |
| ppm_04 | 0,0735 | 0,0840 | **−0,0104** | vince | 41,7 | 35,8 | perde |
| ppm_08 | 0,1766 | 0,1198 | **+0,0568** | perde | 122,9 | 65,3 | perde |

L'unica vittoria e' su ppm_04, la foto da 24 MP — cioe' proprio quella con l'upscale
piu' aggressivo, dove l'ipotesi prevedeva il guadagno maggiore. Il meccanismo esiste.
Ma e' un margine di 0,0104 su una foto, contro due sconfitte da 0,054 e 0,057.

**E con `cf` sopra?** Misurato, perche' la risposta era "no, e di quanto". Non basta:

| foto | dyn@2304 + `cf` | hr@2048 + `none` (il migliore assoluto) | delta |
|---|---|---|---|
| ppm_00 | 0,1372 | 0,0864 | +0,0507 |
| ppm_04 | 0,0737 | 0,0695 | +0,0043 |
| ppm_08 | 0,1519 | 0,1128 | +0,0391 |

**`birefnet_hr_matting` @2048 + `none` resta il miglior bordo-MAE su tutte e tre le
foto, contro ogni configurazione di `dynamic`.** Nessuna risoluzione lo ribalta.

---

## 4. Perche' l'ipotesi era sbagliata: `dynamic` non e' un modello di matting

Il confronto era viziato da un confondimento che non avevo notato prima di misurare.
Da `registry.py`:

```
birefnet_dynamic       res= 1536 soft_alpha=False
birefnet_hr_matting    res= 2048 soft_alpha=True
birefnet_hr            res= 2048 soft_alpha=False
birefnet_matting       res= 1024 soft_alpha=True
```

`birefnet_dynamic` **non e' addestrato per il matting**. Sta nella stessa classe di
`birefnet_hr`, che in `MODEL-BAKEOFF.md` **pareggiava un modello a 1024 costando 5x**.
Quindi il confronto `dynamic` vs `hr_matting` mette insieme due variabili: la
risoluzione *e* l'addestramento al matting. E vince l'addestramento, come gia'
misurato due volte.

**La misura pulita della risoluzione da sola** e' `dynamic` contro se stesso, stessi
pesi, tre risoluzioni. Ed e' questa:

| foto | @1024 | @1536 | @2304 | andamento bordo-MAE |
|---|---|---|---|---|
| ppm_00 | 0,1496 | 0,1512 | 0,1688 | **peggiora** monotonicamente |
| ppm_04 | 0,0933 | 0,0827 | 0,0735 | migliora monotonicamente |
| ppm_08 | 0,1581 | 0,1710 | 0,1766 | **peggiora** monotonicamente |

Grad: peggiora monotonicamente su ppm_00 (34,7 → 37,5) e su ppm_08 (100,7 → 122,9),
migliora su ppm_04 (47,9 → 41,7).

Alzare la risoluzione, a pesi invariati, **peggiora il bordo su 2 foto su 3**. E' la
**terza conferma indipendente** del fatto gia' scritto in `STATO.md` §1: *la
risoluzione da sola non paga.* Prima era stata misurata fra modelli diversi
(`birefnet_hr` 2048 vs `birefnet_matting` 1024); ora e' misurata **dentro lo stesso
modello**, che e' l'esperimento controllato che mancava.

---

## 5. Il meccanismo invece funziona, e serve all'altro esperimento

La meta' "meccanica" dell'ipotesi e' **confermata**: alzare la risoluzione restringe
la banda incerta, e il costo di `cf` scende con essa.

Banda incerta di `dynamic`, stessi pesi:

| foto | @1024 | @1536 | @2304 | riduzione |
|---|---|---|---|---|
| ppm_00 | 5,07% | 4,15% | 2,95% | 1,72x |
| ppm_04 | 4,61% | 2,66% | 1,55% | 2,97x |
| ppm_08 | 6,02% | 3,67% | 1,85% | 3,25x |

E il costo di `cf`, **entrambi a piena risoluzione sulla stessa foto**:

| foto | banda hr@2048 | `cf` s | banda dyn@2304 | `cf` s | rapporto banda | rapporto `cf` |
|---|---|---|---|---|---|---|
| ppm_00 | 4,90% | 32,05 ᵃ | 2,95% | 21,42 ᶜ | 0,60x | 0,67x |
| ppm_04 | 1,97% | 12,03 ᵃ | 1,55% | 7,50 ᶜ | 0,78x | 0,62x |
| ppm_08 | 3,78% | 18,03 ᵃ | 1,85% | 5,24 ᶜ | 0,49x | **0,29x** |

⚠️ Questo confronto incrocia una misura libera (ᵃ) e una sotto contesa (ᶜ), quindi il
rapporto **non e' un numero pulito** — la contesa lavora contro `dynamic`, cioe' i
rapporti veri sono probabilmente ancora piu' favorevoli. Preso come ordine di
grandezza: **il costo di `cf` scende almeno quanto la banda, su ppm_08 piu' che
proporzionalmente** (banda 0,49x → `cf` 0,29x).

Su ppm_08 la banda si dimezza e `cf` costa un terzo. Questo e' un indizio diretto per
l'indagine su `cf` in corso: **e' coerente con l'ipotesi A di `STATO.md` §2** (il
tiling moltiplica un costo per finestra), perche' una banda piu' stretta copre meno
tile e il numero di finestre cala piu' che linearmente rispetto alla frazione di
pixel. **Non e' una prova** — solo il profiler puo' distinguere A da B/C/D.

**Il punto**: questa leva appartiene alla *risoluzione*, non a `dynamic`. Vale per
qualunque modello. Ma su `hr_matting` non e' azionabile: e' fisso a 2048.

---

## 6. RAM: il vero costo di 2304, ed e' un vincolo di prodotto

Nessun fallimento di RAM. Ma il picco cresce ripidamente:

| res | picco RSS | note |
|---|---|---|
| 1024 | 5,8 GB | |
| 1536 | 8,6 GB | |
| 2304 | **16,3 GB** | 2,8x quello di 1024 |

Per confronto, `hr_matting` @2048 ne usa **12,45 GB** sulla stessa macchina.

**`dynamic` @2304 su CPU richiede 16,3 GB di picco: una macchina da 16 GB non lo
regge.** `STATO.md` §1 dice che un PC da 16 GB non regge nemmeno `hr_matting` a 12,4
GB sul percorso CPU; 2304 peggiora il problema del 31%, per una qualita' inferiore.

Costo temporale, **sotto contesa**: 144–166 s di inferenza per foto a 2304, contro
30–34 s a 1024. Circa 5x per 5,06x i pixel — coerente, ma non citabile come
benchmark.

---

## 7. Cosa implica per la riga `birefnet_dynamic` di `MODELLI.md`

Oggi `MODELLI.md` dice, in due punti:

> `birefnet_dynamic` (256–2304, MIT) — accetta la risoluzione che gli dai, quindi
> **potrebbe ridurre l'errore di localizzazione alla radice** invece di correggerlo
> dopo. [...] **È l'esperimento più promettente fra quelli mai fatti.**

> | *(da verificare)* | `birefnet_dynamic` | potrebbe eliminare il problema alla radice |

**Da verificare → verificato, e scartato.** La riga va sostituita con:

> **`birefnet_dynamic` — misurato, fuori dal selettore.** Accetta 256–2304 e a 2304
> restringe la banda incerta fino a 3,25x (utile: `cf` scende fino a 0,29x). Ma
> **non e' addestrato per il matting** (`soft_alpha=False`) e perde contro
> `birefnet_hr_matting` @2048 + `none` su tutte e tre le foto, in ogni
> configurazione, incluso `+cf`. Alzando la risoluzione a pesi invariati il bordo-MAE
> **peggiora** su 2 foto su 3. Costa 16,3 GB di RAM su CPU, piu' dei 12,45 GB di
> `hr_matting`. Vedi `DYNAMIC-BAKEOFF.md`.

E la riga di sintesi diventa:

> | ~~*(da verificare)*~~ **scartato** | `birefnet_dynamic` | misurato: perde su tutte le foto, e costa piu' RAM |

**Non tocco `MODELLI.md`**: la modifica la riporta il coordinatore insieme al resto.

---

## 8. Cosa questo cambia per il problema aperto

1. **`cf` resta nel percorso critico.** Non c'e' la scorciatoia "un alpha grezzo
   migliore rende `cf` inutile". L'ottimizzazione di `cf` va fatta, e il profiler
   resta il prossimo passo — questo esperimento non lo sostituisce.
2. **La risoluzione e' una leva sul *costo* di `cf`, non sulla *qualita'* dell'alpha.**
   Se un giorno esistesse un `hr_matting` a risoluzione variabile, alzarla ridurrebbe
   la banda e quindi il conto di `cf`. Oggi non esiste.
3. **`hr_matting` @2048 + `none` si rafforza come default.** Ha ora battuto anche un
   modello che girava a risoluzione piu' alta della sua.
4. **`cf` peggiora il bordo-MAE e migliora il Grad anche su `dynamic`**: ppm_00
   0,1688 → 0,1372 e Grad 37,5 → 20,8; ppm_08 0,1766 → 0,1519 e Grad 122,9 → 68,7.
   Su `dynamic` **migliora entrambi**, a differenza di `hr_matting` dove peggiorava
   il bordo. Coerente con l'idea che `cf` corregge l'errore di localizzazione: piu'
   l'alpha grezzo e' scadente, piu' `cf` ha da guadagnare. **Non cambia** la
   conclusione di `BIGRES-BAKEOFF.md` sul modello scelto, dove il compromesso resta.

### Cosa non ho misurato, e che resta aperto

- **`dynamic` contro `birefnet_hr` @2048** (il confronto pulito nella stessa classe
  non-matting): `birefnet_hr` non e' nel run `out_bigres`, quindi non ho un termine di
  paragone a piena risoluzione. Non l'ho eseguito. Direbbe se `dynamic` sia un buon
  modello non-matting, che non e' la domanda del prodotto.
- **`dynamic` a 1024/1536 + `cf`**: non misurato. Inutile — a 2304 `dynamic`+`cf` gia'
  perde, e a risoluzione minore il suo alpha grezzo e' peggiore su 2 foto su 3.
- **`dynamic` su GPU**: mai eseguito. I 16,3 GB sono un picco *CPU*; su GPU il profilo
  di memoria e' diverso (`hr_matting` passa da 12,4 a 4,1 GB). Non lo estrapolo.
- **3 foto, tutte ritratti PPM-100.** Vale la trappola §8/§10 di `STATO.md`: questo
  non dice niente su vetro, pelo animale o soggetti multipli.

---

## 9. La modifica al codice

`bakeoff/run_bakeoff.py`, quattro punti:

1. nuovo argomento `--res` (default `0` = usa `spec.res`);
2. `res_used = args.res or spec.res`, calcolato una volta per modello;
3. `model.predict(image, res=(args.res or None), fit=args.fit)` — prima `res` non
   veniva passato, quindi `--res` non sarebbe servito a niente;
4. **`"model_res": res_used`** invece di `spec.res` nel record JSON.

Il punto 4 e' quello che conta per l'archivio: registrare `spec.res` avrebbe
archiviato questi run come `model_res: 1536` pur essendo girati a 1024/1536/2304 —
esattamente la trappola "verifiche che non verificano" di `STATO.md` §4. Ho cambiato
anche la riga di intestazione stampata a schermo (`=== ... 2304px ...`) per la stessa
ragione: l'output di questo documento e' incollato verbatim e un'intestazione che
dichiara la risoluzione sbagliata e' una falsa testimonianza.

`refine.py` e `profile_cf.py` **non toccati**. Nessun commit.

---

## 10. Output testuale reale dei run

Incollato verbatim (tolte solo le barre di avanzamento `Loading weights` e la riga
finale `Ora lancia:`). **Attenzione se provi a ricostruire queste righe dai JSON**:
non tornano all'ultimo decimale. Il programma stampa dai valori non arrotondati,
mentre il JSON salva `round(t, 3)` sui tempi e `round(band_fraction, 5)`, quindi una
ricostruzione differisce fino a 0,01 s sui totali e 0,01% sulla banda. Le metriche di
qualita' invece coincidono esattamente, ed e' su quelle che poggiano le conclusioni.

### Anti-regressione — `birefnet_matting`, `--res 0`

```
Device: cpu (forzato da --device)

=== birefnet_matting (ZhengPeng7/BiRefNet-matting, 1024px, MIT) ===
  caricato in 8.5s (fp32)
  [ppm_00_13179159164_1a4ae8d085_o] 4843x3229 (15.6 MP) alpha 1024x1024 in 29.64s
    none: refine 1.17s + fg 4.08s = 34.90s totali, banda 6.34%, bordo-MAE 0.1268 SAD 124.5 Grad 32.6
  [ppm_04_27378578609_9fb95e6d18_o] 4000x6000 (24.0 MP) alpha 1024x1024 in 28.05s
    none: refine 0.73s + fg 5.12s = 33.90s totali, banda 4.63%, bordo-MAE 0.0866 SAD 42.8 Grad 45.4
  [ppm_08_49020513826_d8fffe604d_o] 3669x3669 (13.5 MP) alpha 1024x1024 in 30.06s
    none: refine 0.65s + fg 2.68s = 33.39s totali, banda 6.27%, bordo-MAE 0.1242 SAD 73.0 Grad 78.1
  scaricato. RSS di picco finora: 5.4 GB

============================================================
3 combinazioni riuscite, 0 fallite, 0 modelli non disponibili
Tempo totale: 129s
Risultati: results\results-PC_A-out_regress.json
```

Confronto a piena precisione contro `results-PC_A-out_bigres.json`:

```
foto       metrica          baseline        --res 0        delta
ppm_00_13  band_mae       0.12675000     0.12675000   0.00000000
ppm_00_13  grad          32.56200000    32.56200000   0.00000000
ppm_00_13  sad          124.52600000   124.52600000   0.00000000
ppm_00_13  mse            2.30510000     2.30510000   0.00000000
ppm_00_13  conn         124.36200000   124.36200000   0.00000000
ppm_00_13  iou            0.98040000     0.98040000   0.00000000
ppm_00_13  band_frac      0.06343000     0.06343000   0.00000000
ppm_00_13  model_res            1024           1024
ppm_04_27  band_mae       0.08658000     0.08658000   0.00000000
ppm_04_27  grad          45.44000000    45.44000000   0.00000000
ppm_04_27  sad           42.81600000    42.81600000   0.00000000
ppm_04_27  mse            0.52650000     0.52650000   0.00000000
ppm_04_27  conn          38.96700000    38.96700000   0.00000000
ppm_04_27  iou            0.99240000     0.99240000   0.00000000
ppm_04_27  band_frac      0.04626000     0.04626000   0.00000000
ppm_04_27  model_res            1024           1024
ppm_08_49  band_mae       0.12416000     0.12416000   0.00000000
ppm_08_49  grad          78.05800000    78.05800000   0.00000000
ppm_08_49  sad           73.00000000    73.00000000   0.00000000
ppm_08_49  mse            1.84100000     1.84100000   0.00000000
ppm_08_49  conn          68.23200000    68.23200000   0.00000000
ppm_08_49  iou            0.99150000     0.99150000   0.00000000
ppm_08_49  band_frac      0.06268000     0.06268000   0.00000000
ppm_08_49  model_res            1024           1024

divergenza massima su tutte le metriche: 0.0
```

### `dynamic` @1024

```
[transformers] A new version of the following files was downloaded from https://huggingface.co/ZhengPeng7/BiRefNet_dynamic:
- BiRefNet_config.py
- birefnet.py
Device: cpu (forzato da --device)

=== birefnet_dynamic (ZhengPeng7/BiRefNet_dynamic, 1024px, MIT) ===
  caricato in 125.8s (fp32)
  [ppm_00_13179159164_1a4ae8d085_o] 4843x3229 (15.6 MP) alpha 1024x1024 in 33.95s
    none: refine 0.82s + fg 4.24s = 39.01s totali, banda 5.07%, bordo-MAE 0.1496 SAD 130.0 Grad 34.7
  [ppm_04_27378578609_9fb95e6d18_o] 4000x6000 (24.0 MP) alpha 1024x1024 in 30.28s
    none: refine 0.71s + fg 5.40s = 36.39s totali, banda 4.60%, bordo-MAE 0.0933 SAD 47.0 Grad 47.9
  [ppm_08_49020513826_d8fffe604d_o] 3669x3669 (13.5 MP) alpha 1024x1024 in 31.59s
    none: refine 0.69s + fg 3.08s = 35.37s totali, banda 6.02%, bordo-MAE 0.1581 SAD 93.1 Grad 100.7
  scaricato. RSS di picco finora: 5.8 GB

============================================================
3 combinazioni riuscite, 0 fallite, 0 modelli non disponibili
Tempo totale: 255s
Risultati: results\results-PC_A-out_dyn1024.json
```

I 125,8 s di caricamento includono il download di ~1 GB di pesi. Nessun problema con
`trust_remote_code`, nessuna normalizzazione diversa: il modello si carica come gli
altri BiRefNet, con il solo avviso di HuggingFace sui symlink su Windows.

### `dynamic` @1536

```
Device: cpu (forzato da --device)

=== birefnet_dynamic (ZhengPeng7/BiRefNet_dynamic, 1536px, MIT) ===
  caricato in 10.9s (fp32)
  [ppm_00_13179159164_1a4ae8d085_o] 4843x3229 (15.6 MP) alpha 1536x1536 in 74.16s
    none: refine 2.49s + fg 7.57s = 84.23s totali, banda 4.15%, bordo-MAE 0.1512 SAD 125.3 Grad 35.0
  [ppm_04_27378578609_9fb95e6d18_o] 4000x6000 (24.0 MP) alpha 1536x1536 in 73.25s
    none: refine 1.37s + fg 8.13s = 82.76s totali, banda 2.66%, bordo-MAE 0.0827 SAD 41.7 Grad 43.4
  [ppm_08_49020513826_d8fffe604d_o] 3669x3669 (13.5 MP) alpha 1536x1536 in 71.21s
    none: refine 3.23s + fg 3.47s = 77.90s totali, banda 3.67%, bordo-MAE 0.1710 SAD 97.1 Grad 108.9
  scaricato. RSS di picco finora: 8.6 GB

============================================================
3 combinazioni riuscite, 0 fallite, 0 modelli non disponibili
Tempo totale: 282s
Risultati: results\results-PC_A-out_dyn1536.json
```

### `dynamic` @2304

```
Device: cpu (forzato da --device)

=== birefnet_dynamic (ZhengPeng7/BiRefNet_dynamic, 2304px, MIT) ===
  caricato in 10.2s (fp32)
  [ppm_00_13179159164_1a4ae8d085_o] 4843x3229 (15.6 MP) alpha 2304x2304 in 166.02s
    none: refine 0.22s + fg 5.09s = 171.33s totali, banda 2.95%, bordo-MAE 0.1688 SAD 143.2 Grad 37.5
  [ppm_04_27378578609_9fb95e6d18_o] 4000x6000 (24.0 MP) alpha 2304x2304 in 144.03s
    none: refine 1.82s + fg 6.08s = 151.93s totali, banda 1.55%, bordo-MAE 0.0735 SAD 35.9 Grad 41.7
  [ppm_08_49020513826_d8fffe604d_o] 3669x3669 (13.5 MP) alpha 2304x2304 in 163.51s
    none: refine 0.22s + fg 3.49s = 167.22s totali, banda 1.85%, bordo-MAE 0.1766 SAD 100.4 Grad 122.9
  scaricato. RSS di picco finora: 16.3 GB

============================================================
3 combinazioni riuscite, 0 fallite, 0 modelli non disponibili
Tempo totale: 524s
Risultati: results\results-PC_A-out_dyn2304.json
```

**2304 non e' stato rifiutato.** Nessun errore, nessun ripiego.

### `dynamic` @2304 + `cf`

```
Device: cpu (forzato da --device)

=== birefnet_dynamic (ZhengPeng7/BiRefNet_dynamic, 2304px, MIT) ===
  caricato in 19.0s (fp32)
  [ppm_00_13179159164_1a4ae8d085_o] 4843x3229 (15.6 MP) alpha 2304x2304 in 156.30s
    none: refine 0.19s + fg 4.75s = 161.25s totali, banda 2.95%, bordo-MAE 0.1688 SAD 143.2 Grad 37.5
    cf: refine 21.42s + fg 6.37s = 184.08s totali, banda 2.95%, bordo-MAE 0.1372 SAD 111.9 Grad 20.8
  [ppm_04_27378578609_9fb95e6d18_o] 4000x6000 (24.0 MP) alpha 2304x2304 in 151.15s
    none: refine 1.89s + fg 6.11s = 159.15s totali, banda 1.55%, bordo-MAE 0.0735 SAD 35.9 Grad 41.7
    cf: refine 7.50s + fg 5.72s = 164.37s totali, banda 1.55%, bordo-MAE 0.0737 SAD 36.0 Grad 31.7
  [ppm_08_49020513826_d8fffe604d_o] 3669x3669 (13.5 MP) alpha 2304x2304 in 159.78s
    none: refine 0.33s + fg 4.75s = 164.86s totali, banda 1.85%, bordo-MAE 0.1766 SAD 100.4 Grad 122.9
    cf: refine 5.24s + fg 2.97s = 167.99s totali, banda 1.85%, bordo-MAE 0.1519 SAD 87.1 Grad 68.7
  scaricato. RSS di picco finora: 16.3 GB

============================================================
6 combinazioni riuscite, 0 fallite, 0 modelli non disponibili
Tempo totale: 602s
Risultati: results\results-PC_A-out_dyn2304cf.json
```

Le righe `none` di questo run riproducono **esattamente** quelle di `out_dyn2304`
(0,1688 / 0,0735 / 0,1766, bande 2,95 / 1,55 / 1,85%): il secondo controllo di
determinismo, divergenza `0`.

### Test della pipeline, prima dei bake-off

```
Tutti i 8 gruppi di test passati.
```

---

## 11. Nota metodologica: quale baseline, e perche' non l'altro

In `results/` ci sono **due** bundle `out_bigres` e usano **foto diverse**:

| bundle | foto |
|---|---|
| `results-PC_A-out_bigres.json` | `ppm_00_13179159164` 15,6 MP · `ppm_04_27378578609` 24,0 MP · `ppm_08_49020513826` 13,5 MP |
| `results-PC_B-out_bigres.json` | `ppm_00_13179159164` 15,6 MP · `ppm_01_17012922300` 17,9 MP · `ppm_04_35463429630` 10,0 MP |

Solo `ppm_00` e' in comune. `ppm_04_35463429630` **non e' la stessa foto** di
`ppm_04_27378578609` nonostante il prefisso: il download di PPM-100 ha prodotto un
ordinamento diverso sulle due macchine.

Il bordo-MAE varia da 0,0695 a 0,1198 fra foto sullo stesso modello — piu' di
qualunque effetto qui misurato. Quindi ho usato **solo il bundle PC A**, che e'
misurato sulle stesse tre foto di `input_bigres`, e ho confrontato **per singola
foto**, mai come media. Una media su tre foto in parte diverse non misurerebbe niente.
