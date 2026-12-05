# Benchmark del backend — misurazioni, non stime

> ⚠️ **Questa conclusione vale solo per le macchine SENZA CUDA.** La questione è
> chiusa in **[`BACKEND-VERDICT.md`](BACKEND-VERDICT.md)**: su RTX 2070 PyTorch CUDA
> fp16 fa **0,13 s** contro i 7,42 s del miglior ONNX, cioè **57×**. Su una macchina
> con CUDA il backend è PyTorch; ONNX + DirectML fp16 resta la scelta giusta solo
> dove CUDA non c'è.

Riproducibile con `python bench_onnx.py --repeat 3`.

## PC A — i7-10750H 6c/12t, Quadro P620 4 GB, 32 GB RAM, Windows 11 build 26200

Modello: **BiRefNet_lite** (Swin-T, il più leggero del registro) @ 1024², foto 1800×1200.
`steady` = minimo delle esecuzioni successive al warmup — è quello che conta, perché il
prodotto userà un worker persistente che tiene il modello caldo.

| Backend | Provider | Precisione | steady | vs PyTorch CPU |
|---|---|---|---|---|
| PyTorch | CPU | fp32 | **16,6 s** | 1,0× (baseline) |
| ONNX Runtime | CPU | fp32 | **8,5 s** | 1,9× |
| ONNX Runtime | CPU | fp16 | 8,9 s | 1,9× |
| ONNX Runtime | DirectML (P620) | fp32 | ❌ out of memory | — |
| ONNX Runtime | **DirectML (P620)** | **fp16** | **5,6 s** | **2,9×** |

Tutte le configurazioni riuscite producono lo stesso alpha (copertura FG 13,8% identica),
quindi la scelta del backend è una questione di velocità, non di qualità.

## Cosa ci dicono questi numeri

**1. Il backend di produzione deve essere ONNX Runtime, non PyTorch.** 1,9× a parità di
output solo cambiando runtime, su CPU. Non è un'ottimizzazione da rimandare: è la differenza
fra un'azione da menu contestuale usabile e una che non lo è.

**2. La Quadro P620 NON è peso morto — mi ero sbagliato.** La previsione iniziale era che
4 GB di VRAM e FP16 castrato su Pascal l'avrebbero resa più lenta della CPU. È vera per il
percorso PyTorch/CUDA (dove FP16 gira a 1/64 del rate), ma **falsa per DirectML**: il modello
fp16 dimezza la memoria e ci sta nei 4 GB, e DirectML non paga la penalità di compute di
Pascal. Risultato: è la configurazione più veloce della macchina.

Conseguenza diretta: l'euristica in `registry.pick_device()` ("VRAM < 6 GB → usa CPU") è
corretta per il percorso PyTorch per cui è stata scritta, ma **non va riusata per il percorso
ONNX/DirectML**, dove la soglia è diversa e la precisione è la variabile che decide.

**3. fp32 su DirectML va in OOM, fp16 no.** Su una GPU da 4 GB la precisione non è una
scelta di qualità, è una precondizione per l'esecuzione. Il selettore del backend deve
provare fp16 su DirectML e ricadere su CPU, non il contrario.

**4. Non c'è effetto warmup su CPU.** warmup 17,5 s vs steady 16,6 s: la prima inferenza non
è significativamente più costosa. Quindi il worker persistente serve a evitare il **caricamento
del modello** (5,5–6,6 s), non il warmup dell'inferenza.

## Estrapolazione a Swin-L — da verificare, non da assumere

BiRefNet_lite è Swin-T. Le varianti che interessano per la qualità (`birefnet_hr_matting`,
`birefnet_hr`, `birefnet_matting`, `rmbg2`) sono Swin-L, circa 4–5× il costo, e due di esse
girano a 2048² invece che 1024² (altri 4× di pixel).

Stima su PC A con ONNX + DirectML fp16, **da confermare misurando**:

| Modello | Risoluzione | Stima steady |
|---|---|---|
| `birefnet_lite` | 1024² | 5,6 s *(misurato)* |
| `birefnet_matting` (Swin-L) | 1024² | ~20–30 s |
| `birefnet_hr_matting` (Swin-L) | 2048² | ~80–120 s |

A questi va aggiunta la pipeline di raffinamento, misurata a **1,8 s** su una foto da 2 MP
(`guided` + foreground estimation). Su 24 MP crescerà proporzionalmente ai pixel.

## Vincolo sugli export ONNX

`onnx-community` pubblica export pronti solo per alcune varianti:
`BiRefNet`, `BiRefNet_lite`, `BiRefNet_512x512`, `BiRefNet-COD`, `BiRefNet-HRSOD_DHU`.

**Non** esistono export pronti per `BiRefNet_HR`, `BiRefNet-matting`, `BiRefNet_HR-matting` —
cioè proprio le varianti più promettenti per la qualità. Vanno esportate con
`torch.onnx.export`, che è un lavoro reale (il codice remoto di BiRefNet usa `kornia` e
operazioni che possono non tracciarsi).

Per questo il bake-off della qualità gira in **PyTorch**: i pesi sono gli stessi e l'alpha è
identico (verificato: FG 13,8% in tutti i backend), quindi la **classifica di qualità è
indipendente dal backend**. Si esporta in ONNX solo il vincitore, non tutti e sei.
