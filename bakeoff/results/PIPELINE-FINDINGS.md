# Cosa ha rivelato la verifica della pipeline

Tutto quanto segue è **misurato**, riproducibile con `python test_refine.py`,
`python probe_guided.py` e il bake-off su `input_probe` (DIS-TE4).

## Tre bug reali, tutti della classe "danno invisibile"

### 1. PNG a 16 bit declassato a 8 bit dalla reiniezione dei metadati

Pillow non sa scrivere RGBA a 16 bit. La pipeline scriveva il PNG a 16 bit con
OpenCV (che sa farlo) e poi lo riapriva con Pillow per reinserire EXIF e ICC —
ottenendo un file a 8 bit senza alcun errore né avviso.

**Fix:** i chunk `iCCP` ed `eXIf` si scrivono a mano nel PNG (`_inject_png_metadata`).
Il formato PNG è semplice e questo è esatto. Test: `test_metadata_preserved`
verifica sia la sopravvivenza dei metadati sia che la profondità resti intatta.

### 2. Guided filter con `eps` nella scala sbagliata → uscita caotica

La guida veniva passata come **uint8 (0–255)** mentre `src` era float32 in [0,1].
Il parametro `eps` del guided filter è interpretato nella scala della *guida*:
`eps=1e-4` su valori fino a 255 equivale a zero, quindi il filtro divideva per
varianze quasi nulle.

Sintomo misurato — massa del soggetto al variare del raggio, su una scena di fili
da 3 px:

| raggio | 1 | 2 | 3 | 4 | 6 | 8 | 12 | 16 | 24 |
|---|---|---|---|---|---|---|---|---|---|
| **prima** (guida uint8) | 100% | 149% | 124% | **174%** | 97% | **199%** | 154% | 196% | **205%** |
| **dopo** (guida float32) | 100% | 98% | 92% | 79% | 76% | 76% | 76% | 75% | 74% |

Prima: caotico e non monotono — la firma di un bug numerico, non di una taratura
sbagliata. Dopo: monotono e fisico (il filtro erode le strutture sottili al crescere
del raggio, come deve).

**Fix:** guida in float32 nello stesso range di `src`.

### 3. Il trimap cancellava le strutture sottili

`build_trimap` marcava come incerto un anello morfologico attorno al confine,
ottenuto per erosione. Ma **l'erosione di `band_px` cancella qualunque struttura
più sottile di `2*band_px`**: su un gioiello con fili da 3 px, su una rete o su un
ramo, l'intera struttura finiva nella banda incerta *senza un solo pixel certo da
cui propagare*. Il raffinatore la dissolveva (closed-form) o la bucherellava
(guided filter — macchie di sfondo visibili **dentro** il soggetto).

Il test sintetico non lo vedeva: un disco morbido non ha strutture sottili.

**Fix:** `_protected_core` tiene lo **scheletro** della maschera fra i pixel certi.
Per costruzione ogni componente connessa conserva un asse mediano, quindi ogni filo
mantiene un ancoraggio per sottile che sia. Sul test dei fili: 75% dei pixel solidi
resta certo, e `guided` passa da 174% di massa e 31% di buchi a **98% di massa e
0,16% di buchi**. Verificato anche sulla foto reale del gioiello: le macchie magenta
dentro la perla sono sparite.

Test di regressione: `test_thin_structures_survive`.

## Il finding di progetto: `guided` non fa il lavoro che gli avevo assegnato

Misura su alpha grezzo con **errore di localizzazione** del modello (la maschera è
giusta di forma ma spostata di ~1,6 px della griglia del modello — l'errore che i
modelli fanno davvero):

| refine | MAE vs alpha vero |
|---|---|
| `none` (upscale bicubico) | 0,0112 |
| `guided` | **0,0116** — nessun guadagno |
| `cf` (closed-form) | **0,0000** — azzerato |

Il guided filter **non corregge l'errore di localizzazione**. Il motivo è
strutturale: costruisce un modello lineare locale di `src` in funzione della guida,
quindi in mezzo alla banda riproduce l'alpha spostato invece di riportarlo sul bordo
vero. Non ha nessuna nozione dei colori di foreground e background — che è proprio
l'informazione che il closed-form usa per risolvere `I = a·F + (1−a)·B`.

**Conseguenza sul piano:** `cf` è il raffinatore primario, non l'opzione costosa.
`guided` non è un suo sostituto più economico: è un'altra cosa, utile al massimo
come lisciatore. Il costo di `cf` e il suo tiling diventano quindi centrali, non
accessori.

*Nota metodologica:* su un downsample **perfetto** dell'alpha vero nessun
raffinatore può migliorare l'upscale bicubico, che è ottimale per costruzione. Un
test che glielo chiede misura un'impossibilità. Per questo il test usa un alpha
grezzo con errore di localizzazione realistico (`_coarse_with_model_error`).

## Il limite raggiunto: serve un ground-truth con alpha morbido

`cf` resta impastato sui fili del gioiello reale, dove la banda è il **10,4%**
dell'immagine (415k pixel incerti). Closed-form matting su una banda così larga con
pochi ancoraggi interpola morbido: corretto come matting, sbagliato come risultato.

La cura sarebbe restringere la banda — **ma non si può tarare su un ground-truth
binario.** DIS5K ha maschere binarie (misurato: 0,00% di pixel semitrasparenti):
contro quel riferimento qualunque ammorbidimento è un errore, quindi ottimizzare su
di esso spinge verso "nessun raffinamento", che è esattamente la conclusione
sbagliata per i capelli.

Serve un GT con alpha morbido vero. Le opzioni, con il problema della
contaminazione:

| Dataset | Alpha | Nei dati di training di BiRefNet? | Utilizzabile |
|---|---|---|---|
| DIS-TE4 | binario | DIS5K-TR sì → stessa distribuzione | stress strutturale, non per il verdetto |
| P3M-500-NP | morbido | P3M-10k sì | contaminato |
| AM-2k | morbido | sì (BiRefNet-matting) | contaminato |
| **AIM-500** | **morbido** | **no** | **il più equo** — ma dietro accordo di rilascio |
| foto proprie | assente | no | giudizio visivo, e i tempi veri |

## Numeri di riferimento sulla pipeline (PC A, foto 4 MP)

| stadio | tempo |
|---|---|
| trimap | ~0,5 s |
| `guided` | ~0,2 s |
| `cf` (con tiling) | 3–6 s |
| foreground estimation | ~1,0 s |

Il raffinamento costa **meno del 10%** del tempo totale: l'inferenza del modello
domina. Quindi non c'è ragione di scegliere un raffinatore peggiore per risparmiare
tempo — `cf` costa 3–6 s su un totale di 20–25 s.
