# Bake-off dei modelli — risultati

**Condizioni:** PPM-100, 8 foto (alpha ground-truth morbido, 1,26% di pixel
semitrasparenti), cap a 8 MP, PyTorch CPU su PC A (i7-10750H 6c/12t).
Riproducibile con:

```powershell
python fetch_testset.py --source ppm100 --limit 8 --out input_ppm8
python run_bakeoff.py --input input_ppm8 --gt input_ppm8\_gt --out out_final --models default --max-pixels 8000000
python report.py out_final
```

## Classifica (raffinamento `none`, cioè il migliore per ogni modello in queste condizioni)

| modello | bordo-MAE | SAD | Grad | tempo | licenza |
|---|---|---|---|---|---|
| **`birefnet_hr_matting`** (2048²) | **0,0506** | **12,9** | **8,2** | 140,5 s | MIT |
| `birefnet_hr` (2048²) | 0,0648 | 16,6 | 12,7 | 135,7 s | MIT |
| `birefnet_matting` (1024²) | 0,0649 | 18,7 | 11,8 | **26,8 s** | MIT |
| `birefnet_lite` (1024²) | 0,0810 | 26,1 | 15,1 | 16,9 s | MIT |
| `rmbg2` (1024²) | 0,0823 | 29,9 | 15,4 | 27,7 s | CC BY-NC |
| `ben2` (nativa) | 0,1141 | 33,8 | 30,9 | 13,5 s | MIT |

Picco di RAM: **12 GB** con le varianti a 2048² su foto da 8 MP. Un PC da 16 GB non
le regge su foto grandi — vincolo per il profilo hardware.

## Le tre conclusioni che contano

### `birefnet_hr_matting` vince, e non di poco
22% meglio del secondo sul bordo, 35% meglio su Grad. Il prezzo è 140 s per foto in
PyTorch CPU (stimati ~48 s con ONNX + DirectML fp16, da confermare).

### La risoluzione da sola non paga: paga la variante *matting*
`birefnet_hr` a 2048² pareggia `birefnet_matting` a 1024² sul bordo
(0,0648 vs 0,0649) ed è **peggiore** su Grad (12,7 vs 11,8), costando **5×** il
tempo. Quindi quadruplicare i pixel non serve; serve il modello addestrato per il
matting. Il vincitore, `birefnet_hr_matting`, è l'unico che ha entrambe le cose —
ed è lì che sta il suo vantaggio, non nei 2048 px.

Corollario pratico: **`birefnet_matting` a 1024² è il miglior compromesso**, 28%
peggiore del vincitore a 1/5 del costo.

### Il claim di BRIA su RMBG-2.0 non si riproduce
BRIA dichiara 90% contro 85% di BiRefNet. Qui RMBG-2.0 dà 0,0823 contro 0,0649 di
`birefnet_matting`: praticamente pari a `birefnet_lite` (0,0810) ed è più lento.

Va detto che PPM-100 sono **ritratti**, mentre il vantaggio rivendicato da BRIA era
su "scene complesse": questo test non falsifica il loro claim in generale. Ma per il
nostro caso d'uso non c'è motivo di preferire un modello CC BY-NC che perde contro
un MIT.

### BEN2 è il più veloce e il peggiore
0,1141, più del doppio del vincitore. Nota tecnica: BEN2 produce l'alpha già alla
risoluzione nativa, quindi la sua banda incerta è la più stretta (1,72%) e la
pipeline di raffinamento ha poco su cui lavorare.

## Il caveat metodologico, importante

**In questo run il raffinamento (`guided`, `cf`) peggiora tutti i modelli.** Non
va letto come "il raffinamento non serve", perché il cap a 8 MP limita il fattore
di upscale: un modello a 2048² su un'immagine da 3456×2314 fa solo 1,7× di upscale,
e BEN2 fa 1,0×. Le bande incerte misurate sono strette (1,7–3,7%).

Quando non c'è errore di localizzazione da correggere, l'upscale bicubico è
ottimale per costruzione e ogni raffinamento aggiunge solo errore — è il meccanismo
isolato nei test sintetici (vedi PIPELINE-FINDINGS.md). Il regime in cui il
raffinamento conta è un modello a 1024² su una foto da 24 MP, cioè 5,9× di upscale,
che questo run **non** ha esplorato.

Segnali che il raffinamento serva nel regime giusto:
- in un run precedente su 5 foto PPM-100 con bande più larghe (fino al 6,29%), `cf`
  vinceva su Grad in 7 casi su 10, con miglioramenti grossi (18,5 → 10,0);
- anche qui, su `birefnet_lite` e `rmbg2`, `cf` migliora Grad (15,1 → 14,4 e
  15,4 → 14,8) pur peggiorando bordo-MAE.

La verifica a piena risoluzione (24 MP, nessun cap) è in **[`BIGRES-BAKEOFF.md`](BIGRES-BAKEOFF.md)**,
ed è quella che chiude la questione. In sintesi: a 3,8–5,9× di upscale `cf`
**migliora la nitidezza del bordo** (Grad −9% in media, −44% sulla foto con i
capelli mossi) ma **peggiora l'accuratezza media** (bordo-MAE +12%), in modo
identico su entrambi i modelli. `guided` non vince mai e su una foto da 24 MP
raddoppia l'errore: va rimosso dal prodotto.

## Ordine di preferenza fra i raffinatori, quando serve

`cf` batte `guided` in modo consistente su Grad per ogni modello. Coerente con la
misura diretta in PIPELINE-FINDINGS.md: il guided filter non corregge l'errore di
localizzazione, il closed-form sì.
