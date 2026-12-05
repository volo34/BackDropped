# Avvio a freddo del motore: dove vanno i secondi

Misurato il 2026-10-09 su PC A (i7-10750H, **solo CPU**: la P620 non
passa `pick_device()` e il torch installato è `+cpu`) con `startup_profile.py`.
Ogni ripetizione è un processo fresco. Pesi già nella cache di HuggingFace.

## Il risultato

**Con la cache del disco calda, un processo nuovo ha il modello pronto in 10–11,5 s, non
in 56.** Vale per entrambi i modelli: `hr_matting` e `lite` costano quasi uguale,
perché il modello pesa poco sul totale.

Mediana di 3 ripetizioni, `birefnet_hr_matting`:

| passo | online | `HF_HUB_OFFLINE=1` |
|---|---|---|
| interprete Python (`python -c pass`) | 0,1 s | 0,1 s |
| `import numpy, cv2` | 0,12 s | 0,12 s |
| `import torch` | 1,48 s | 1,50 s |
| `import transformers` (`AutoModel…`) | **3,24 s** | **3,24 s** |
| `AutoConfig.from_pretrained` (hub + codice remoto) | 0,76 s | 0,01 s |
| `from_pretrained` del modello (costruzione + pesi) | 2,65 s | 2,51 s |
| `eval().to().float()` | 0,14 s | 0,14 s |
| pymatting: import + JIT di numba | 0,88 s | 0,89 s |
| **processo intero, dal lancio all'uscita** | **11,5 s** | **10,2 s** |
| ricaricare il modello nello stesso processo | 0,96 s | 0,49 s |

`birefnet_lite`: 11,1 s online, 9,5 s offline. Le ripetizioni sono strette (±5%).

## Da dove venivano i 56 s di agosto: due cose che oggi variano

1. **La cache del disco di Windows.** Il primo processo dopo una pausa ha pagato gli
   import così (`python -X importtime`): `torch` **6,7 s**, `pymatting` **6,0 s**,
   `transformers.models.auto` **5,9 s**. Mezz'ora dopo, a cache calda: 1,5 / 1,0 / 1,2 s.
   Circa **15 s in più solo di lettura dal disco**. È anche il caso più frequente per
   l'utente: un click dopo ore che il programma non gira. Non l'ho misurato in modo
   controllato, perché svuotare la cache richiede strumenti da amministratore (RAMMap).
2. **La rete verso HuggingFace.** Online, `from_pretrained` controlla l'hub per ogni
   file. Di solito costa 1–1,5 s, ma nel primo giro della giornata `birefnet_lite` ha
   speso **23,7 s contro 2,8 s offline**: 21 s di attese di rete. Non è riproducibile, ed
   è proprio questo il problema.

Il secondo `registry.load` da 1,3 s di agosto è confermato (0,5–1 s): il costo è nel
processo, non nel modello. Ma il costo del processo è ~10 s a cache calda, non 45.

## Quanto costerebbe un processo residente "vuoto"

RSS dopo aver liberato il modello (`del` + `gc.collect()`):

| | con il modello | dopo averlo liberato |
|---|---|---|
| `birefnet_lite` | 0,40 GB | 0,39 GB |
| `birefnet_hr_matting` | 1,63 GB | **1,22 GB** |
| `birefnet_lite` dopo **un'inferenza** (prova singola) | — | **1,1 GB** |

La memoria non torna al sistema: l'allocatore se la tiene. Un processo residente che
ha lavorato anche una sola volta occupa **più di 1 GB** per sempre. Nel picco durante
il lavoro (12,4 GB su CPU per `hr_matting`, STATO.md §1) non sappiamo quanto
resterebbe trattenuto.

## Perché l'avvio non è il problema su questo PC

L'inferenza di `birefnet_hr_matting` a 2048² su questa CPU costa **138 s** (137,9 e
137,7 s; ad agosto 137,7 s). La prima non è più lenta della seconda: non c'è costo di
riscaldamento. `birefnet_lite`: 17,4 s la prima, 15,2 la seconda.

Quindi sul preset `normale` l'avvio a cache calda è il **7%** del tempo di una foto.
Il costo vero è l'inferenza su CPU, e la risposta è il backend ONNX + DirectML deciso
in `BACKEND-VERDICT.md` ma mai costruito per `hr_matting`. Sul PC con la RTX 2070,
dove l'inferenza costa 0,13 s, l'avvio torna dominante: lì va misurato, CUDA compreso.

## I lotti interi, cronometrati come li vedrà l'app

Misurati il 2026-10-09 con `time_batch.py`: il motore è lanciato come processo figlio
con stdin collegato a una pipe, e i tempi vanno dal lancio all'uscita. Preset `veloce`
(`birefnet_lite`, refine `none`), PC A su CPU, cache del disco calda, foto PPM-100
(da 4 a 24 MP).

| lotto | processo intero | avvio fino a `model_ready` | quota dell'avvio |
|---|---|---|---|
| 1 foto (ppm_00, 3 ripetizioni) | **35,4 s** (35,2–35,8) | 7,4 s | **21%** |
| 10 foto (ppm_00…09) | **248,0 s** | 7,6 s | **3%** |

Chiusura del processo: 0,8 s. Per le 10 foto, il tempo per foto è stato:

| stadio | totale su 10 foto | quota | da… a… |
|---|---|---|---|
| inferenza | 166,3 s | 69% | 15,1–17,4 s, quasi costante |
| **salvataggio PNG 16 bit** | **43,1 s** | **18%** | 1,4–**10,7 s** (la foto da 24 MP) |
| foreground estimation | 21,8 s | 9% | 0,7–5,3 s |
| raffinamento `none` + caricamento | 8,1 s | 3% | |

Due cose che non si sapevano:

- **Un processo residente avrebbe risparmiato il 21% su una foto sola e il 3% su dieci**,
  con il preset più veloce. Su `normale` (138 s di inferenza) la quota scende ancora.
- **Il salvataggio costa più della foreground estimation**: 10,7 s su 24 MP.
  `save_cutout` comprime con `IMWRITE_PNG_COMPRESSION = 6` un RGBA a 16 bit. È la
  leva più economica rimasta su CPU: un livello più basso dovrebbe costare meno tempo
  in cambio di file più grandi. Da misurare prima di cambiarlo.

## Sulla RTX 3060 (PC C (RTX 3060)), con CUDA

Misurato il 2026-10-09 con `RUN.ps1 -Fase2`: PyTorch CUDA fp16, stesse 10 foto. File in
`incoming/PC_C/`.

**Avvio**: un processo nuovo arriva al modello pronto in **5,5–6,7 s** (mediana, offline
e online). `import torch` 1,0 s, `import transformers` 1,6 s, costruzione del modello
1,0–1,4 s. Nei lotti, dal lancio a `model_ready`: **3,9–4,1 s**. Processo "vuoto" dopo lo
scaricamento del modello: 0,83 GB.

| lotto | processo intero | avvio | foto | stadio più caro |
|---|---|---|---|---|
| `veloce`, 1 foto (3 ripetizioni) | **12,1 s** | 3,9 s (33%) | 7,2 s | salvataggio 60% |
| `veloce`, 10 foto | **49,6 s** | 3,9 s (8%) | 44,8 s | salvataggio 62% |
| `normale`, 10 foto | **61,2 s** | 4,1 s (7%) | 56,2 s | salvataggio 49% |
| `massima`, 10 foto | **98,9 s** | 4,1 s (4%) | 93,8 s | `cf` 46% |

Ripartizione del lotto `normale` da 10 foto: salvataggio PNG 27,5 s (49%), inferenza
11,9 s (21%), foreground estimation 9,5 s (17%), raffinamento 5,6 s (10%), caricamento
1,7 s (3%).

Quello che cambia rispetto a PC A:

- **Con la GPU l'inferenza smette di essere il problema** (21% del lotto `normale`, 1,2 s
  per foto con `hr_matting`) e **il salvataggio del PNG a 16 bit diventa lo stadio più
  caro**: metà del tempo. La leva della compressione PNG passa dal 18% di PC A al 49%.
- **L'avvio pesa di più, ma resta piccolo in assoluto**: il 33% di un lotto da una foto
  `veloce`, cioè 3,9 s. Un processo residente risparmierebbe quei 4 s per click al costo di
  0,83 GB fissi. Non cambia la decisione di non tenerlo.

## Cosa ne segue

- **Offline quando i pesi sono in cache** (`HF_HUB_OFFLINE=1`): toglie 1,4 s di
  mediana e, soprattutto, le attese di rete imprevedibili. Non costa niente e non
  tocca la RAM.
- **Processo residente: non giustificato su questo PC.** Risparmierebbe ~10 s per
  lotto a cache calda (fino a ~25 s a cache fredda) contro foto da 140+ s, e terrebbe
  più di 1 GB occupato in modo permanente. È contrario al vincolo dell'utente sulla
  RAM. Da rivalutare con i numeri del PC con GPU.
- `import transformers` (3,2 s) è il passo singolo più caro. Si potrebbe evitare
  caricando BiRefNet senza `AutoModel`, ma vale la pena solo se l'avvio torna
  dominante (GPU).

File: `startup_profile.py`, `startup_profile.json` (giro completo senza inferenza),
`startup_profile_parziale_con_inferenza.log` (giro con inferenza, interrotto),
`startup_profile_smoke_lite.json` (prima prova, cache fredda).
