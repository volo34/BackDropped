# Il salvataggio del PNG — misurato, e cambiato

2026-11-30, PC A (i7-10750H), OpenCV 5.0.0 (libpng 1.6.57, zlib 1.3.2).
Script: `png_compress.py`. Dati: `png_compress.json` (encoder) e
`png_compress_band.json` (banda).

## Perché

Sulla 3060 il salvataggio del PNG a 16 bit era **il 49% del lotto `normale`** (61,2 s
per 10 foto), più dell'inferenza; su PC A il 18% (STATO.md §7). Lo stadio è tutto CPU
e non dipende dal modello, quindi si misura da solo, sui cutout veri a 16 bit di
`out_cutouts/` scritti da `refine.save_cutout`.

## Il campione

6 cutout su 16, scelti per dimensione e quota di pixel trasparenti:

| foto | MP | alpha = 0 |
|---|---|---|
| `capelli_ricci` | 24,0 | 46% |
| `tulle_donna` | 24,0 | 74% |
| `multi_abbraccio` | 13,5 | 50% |
| `tulle_closeup` | 10,7 | 19% |
| `rete_dettaglio` | 10,0 | 86% |
| `pelo_fluffy` | 9,3 | 28% |

Su tutti e 16 i cutout, **dal 19% al 96% dei pixel ha alpha = 0, e in ognuno di
quei pixel l'RGB è diverso da zero**: è il colore che la foreground estimation estende
verso l'esterno. Non si vede, ma zlib lo comprime come se fosse immagine.

Ogni encoding è stato decodificato e confrontato con l'array di partenza: **tutti
identici** (`ok=True` su 180 righe).

## Risultato: encoder × azzeramento

Somma sulle 6 foto. Riferimento: livello 6 con filtro adattivo, cioè `save_cutout`
fino a oggi, **37,0 s e 187 MB**. "Azzerato" = RGB a zero dove alpha = 0.

| encoder | RGB trasparente | tempo | × | MB | × |
|---|---|---|---|---|---|
| L1 UP | azzerato | 6,5 s | 0,18 | 123 | 0,66 |
| L1 SUB | azzerato | 6,7 s | 0,18 | 130 | 0,70 |
| L1 UP | come oggi | 7,7 s | 0,21 | 211 | 1,13 |
| L3 PAETH | azzerato | 9,5 s | 0,26 | 119 | 0,63 |
| L1 (filtro adattivo) | azzerato | 10,9 s | 0,29 | 124 | 0,66 |
| L1 (filtro adattivo) | come oggi | 12,5 s | 0,34 | 223 | 1,19 |
| L3 PAETH | come oggi | 14,1 s | 0,38 | 210 | 1,13 |
| L6 (oggi) | azzerato | 20,1 s | 0,54 | 110 | 0,59 |
| **L6 (oggi)** | **come oggi** | **37,0 s** | **1,00** | **187** | **1,00** |
| L9 | azzerato | 68,5 s | 1,85 | 108 | 0,58 |
| L9 | come oggi | 223,7 s | 6,05 | 182 | 0,97 |
| L0 (non compresso) | — | 7,2 s | 0,19 | 733 | 3,93 |

Cosa dice:

- **Il filtro adattivo è metà del costo a livello basso.** A L1, fissare il filtro
  UP taglia il tempo da 12,5 a 7,7 s con file più piccoli. libpng prova tutti e
  cinque i filtri per riga; su dati a 16 bit continui UP vince quasi sempre.
- **L1 UP è veloce quanto L0** (non compresso) e scrive un quinto dei byte: il
  collo di bottiglia ormai è il filtraggio, non zlib.
- **Da solo, abbassare il livello fa file più grandi** (+13%). È l'azzeramento a
  renderli più piccoli di oggi: sulla rete passa da 39,7 a 11,5 MB.
- **L9 non serve**: 6× il tempo per il 3% di byte in meno.

## La banda: azzerare solo lontano dal soggetto

Azzerare tutto ha un costo che i numeri non mostrano: se si allarga o si sfuma la
maschera in un editor, oltre il bordo originale compare il nero invece del colore
esteso. **Scelta dell'utente**: azzerare solo i pixel trasparenti a più di N px dal
soggetto (`cv2.distanceTransform`, 0,12 s a 24 MP, compreso nei tempi).

| L1 UP | tempo | × | MB | × |
|---|---|---|---|---|
| azzera tutto | 5,8 s | 0,16 | 123 | 0,66 |
| oltre 4 px | 6,3 s | 0,17 | 127 | 0,68 |
| **oltre 16 px** | **6,5 s** | **0,18** | **135** | **0,72** |
| oltre 64 px | 6,9 s | 0,19 | 153 | 0,82 |
| non azzera | 7,1 s | 0,19 | 211 | 1,13 |

Il tempo quasi non dipende dalla banda; la dimensione sì, soprattutto dove il
soggetto è frastagliato (`rete_dettaglio`: 11,5 MB azzerando tutto, 18,5 a 16 px,
29,9 a 64 px). Le righe "azzera tutto" e "non azzera" ripetono il primo giro con uno
scarto del 10%: i tempi singoli restano rumorosi (STATO.md §1, Ripetibilità).

## Cosa è cambiato in `refine.save_cutout`

- **L1 con filtro UP** (`_PNG_PARAMS`).
- **RGB a zero sui pixel trasparenti oltre 16 px dal soggetto**
  (`_KEEP_FOREGROUND_PX`). Alpha identico, RGB identico in tutto il resto.
- **Conversione float → intero canale per canale** in un buffer riusato: stesso
  array bit per bit, 0,25 s invece di 0,6 a 24 MP.

Lo stadio intero (conversione + encoding + metadati + scrittura), vecchio contro nuovo,
mediana di 3 su PC A:

| foto (24 MP) | prima | ora | × tempo | MB prima → ora |
|---|---|---|---|---|
| `capelli_ricci` | 9,11 s | 1,94 s | 0,21 | 51,2 → 37,7 |
| `tulle_donna` | 8,59 s | 1,64 s | 0,19 | 30,2 → 16,3 |

Sulla 3060 il salvataggio era 6,9 s su `ppm_04`: va rimisurato là con
`time_batch.py`, non dedotto da qui.

Test: `test_refine.py` ha un gruppo nuovo, `test_transparent_band` (lontano azzerato,
vicino conservato, visibile fedele, a 8 e 16 bit): **9/9 verdi**. `test_engine.py`
3/3, compresa l'identità bit per bit fra motore e `run_bakeoff.py`.

## Lasciato fuori

- **Encoding parallelo** (deflate a blocchi, stile pigz): un PNG resta un unico
  stream zlib, ma lo si può comprimere a pezzi con flush completi. Ha senso solo se
  1,7 s a 24 MP risultano ancora troppi.
- **Sovrapporre il salvataggio alla foto successiva** (un thread di scrittura mentre
  la GPU lavora la foto dopo): è una leva diversa, di architettura del motore, utile
  sulle macchine con CUDA dove l'inferenza è breve.
