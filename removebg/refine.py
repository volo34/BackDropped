"""Pipeline di raffinamento dell'alpha a risoluzione nativa.

Il problema che risolve: ogni modello di segmentazione lavora a risoluzione fissa
(1024/2048 px). Su una foto da 24 MP l'alpha predetto va riportato alla risoluzione
nativa. Farlo con un resize bilineare produce bordi mollicci, e comunque non tocca
il problema piu' visibile: il colore dello sfondo resta mescolato nei pixel di bordo
del soggetto, cioe' gli aloni.

I cinque passi (vedi README):
  1. alpha grezzo dal modello                       -> chiamante (registry.py)
  2. trimap a banda stretta dall'alpha grezzo       -> build_trimap
  3. upscale del trimap + raffinamento SOLO banda   -> refine_alpha
  4. foreground color estimation (Germer 2020)      -> estimate_foreground
  5. scrittura con alpha, EXIF/ICC preservati       -> save_cutout

Invariante centrale del passo 3: i pixel che il modello considera certi restano
esattamente 0.0 o 1.0. Il raffinamento agisce solo sulla banda incerta. Cosi' un
raffinatore che sbaglia puo' peggiorare il bordo, ma non puo' bucare il soggetto
ne' lasciare macchie di sfondo nelle zone piatte.
"""

from __future__ import annotations

import io
import time
from dataclasses import dataclass, field

import cv2
import numpy as np

# Soglie che definiscono "certo" nell'alpha grezzo del modello. Volutamente
# strette: preferiamo una banda incerta piu' larga (piu' lavoro per il
# raffinatore) che dichiarare certo un pixel che non lo e'.
FG_THRESHOLD = 0.98
BG_THRESHOLD = 0.02

TRIMAP_BG = 0
TRIMAP_UNKNOWN = 128
TRIMAP_FG = 255


@dataclass
class RefineResult:
    """Alpha a risoluzione nativa + il foreground decontaminato."""

    alpha: np.ndarray  # float32 [H, W] in [0, 1], risoluzione nativa
    foreground: np.ndarray | None  # float32 [H, W, 3] in [0, 1], None se fg-estimation disattivata
    band_fraction: float  # frazione di pixel nella banda incerta (diagnostica)
    timings: dict[str, float] = field(default_factory=dict)


# ---------------------------------------------------------------- passo 2


def _protected_core(mask: np.ndarray, band_px: int) -> np.ndarray:
    """I pixel di `mask` che devono restare CERTI, anche dove l'erosione li cancella.

    Il problema che risolve: erodere di `band_px` cancella qualunque struttura piu'
    sottile di 2*band_px. Su un gioiello con fili da 3 px, o su una rete, o su un
    ramo, l'intera struttura diventa "incerta" e il raffinatore deve ricostruirla
    dal nulla — senza nessun pixel certo da cui propagare. In pratica la dissolve
    (closed-form) o la bucherella (guided filter).

    La soluzione e' tenere lo **scheletro** della maschera fra i pixel certi: per
    costruzione ogni componente connessa conserva un asse mediano, quindi ogni
    filo mantiene un ancoraggio, per sottile che sia. Il costo e' che la banda si
    restringe attorno alle strutture sottili — accettabile: meglio un bordo un po'
    meno raffinato che una struttura cancellata.
    """
    kernel = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (2 * band_px + 1, 2 * band_px + 1))
    core = cv2.erode(mask, kernel) > 0

    # Se l'erosione non ha cancellato niente di importante, lo scheletro non serve.
    if core.sum() >= mask.sum() * 0.98:
        return core

    try:
        from skimage.morphology import skeletonize

        skeleton = skeletonize(mask > 0)
    except Exception:  # noqa: BLE001 — senza scikit-image si rinuncia alla protezione
        return core

    # Lo scheletro va tenuto solo dove c'e' un minimo di spessore: sui pixel a
    # distanza < 1 dal bordo il valore vero e' comunque intermedio.
    dist = cv2.distanceTransform(mask, cv2.DIST_L2, 5)
    return core | (skeleton & (dist >= 1.0))


def build_trimap(alpha_coarse: np.ndarray, band_px: int) -> np.ndarray:
    """Trimap a tre livelli dall'alpha grezzo, con banda di `band_px` pixel.

    `alpha_coarse` e' float32 in [0, 1] alla risoluzione a cui ha lavorato il
    modello. `band_px` e' espresso in pixel di QUELLA risoluzione.

    La banda incerta e' l'unione di due contributi:
      - i pixel intrinsecamente incerti del modello (BG_THRESHOLD < a < FG_THRESHOLD),
        che sono i bordi morbidi che il modello ha visto — capelli, sfocature;
      - un anello morfologico attorno al confine, che copre l'errore di
        localizzazione dovuto al fatto che il modello ha lavorato a bassa
        risoluzione.
    Serve l'unione: il primo termine da solo e' troppo sottile sui modelli
    "hard mask" (che sputano alpha quasi binari), il secondo da solo perde i
    ciuffi di capelli che stanno lontani dal confine principale.

    Da questa unione si SOTTRAGGONO i nuclei protetti di foreground e background
    (vedi `_protected_core`), perche' una banda che inghiotte interamente una
    struttura sottile lascia il raffinatore senza vincoli e gli fa cancellare la
    struttura. E' il difetto piu' insidioso di questa pipeline: si vede solo su
    soggetti con topologia complessa, non su un ritratto.
    """
    if band_px < 1:
        band_px = 1

    intrinsically_unknown = (alpha_coarse > BG_THRESHOLD) & (alpha_coarse < FG_THRESHOLD)

    solid = (alpha_coarse >= FG_THRESHOLD).astype(np.uint8)
    empty = (alpha_coarse <= BG_THRESHOLD).astype(np.uint8)

    kernel = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (2 * band_px + 1, 2 * band_px + 1))
    dilated = cv2.dilate(solid, kernel)
    eroded = cv2.erode(solid, kernel)
    boundary_ring = (dilated > 0) & (eroded == 0)

    unknown = intrinsically_unknown | boundary_ring

    # I nuclei protetti restano certi anche se la banda li coprirebbe.
    fg_core = _protected_core(solid, band_px)
    bg_core = _protected_core(empty, band_px)
    unknown &= ~fg_core
    unknown &= ~bg_core

    trimap = np.where(alpha_coarse >= 0.5, TRIMAP_FG, TRIMAP_BG).astype(np.uint8)
    trimap[unknown] = TRIMAP_UNKNOWN
    return trimap


# Larghezza della banda incerta del trimap, in pixel della griglia DEL MODELLO.
#
# Era una regola adattiva, `clip(2 + 2*log2(scale), 2, 12)`, che allargava la banda
# al crescere del downscale. Il ragionamento: un pixel del modello copre piu'
# struttura reale quando il downscale e' aggressivo, quindi serve piu' spazio per
# non perdere i capelli sottili. Non era mai stato verificato, ed e' SBAGLIATO.
#
# Sweep di band_px da 2 a 12 su quattro combinazioni a piena risoluzione
# (results/CF-PROFILE.md §5, dati in results/cf_band_*.json).
#
#   caso                        legacy   @legacy       @4    x tempo   d Grad
#   ppm_04 + hr_matting              5    8,76 s    7,78 s     0,89     +0,3%
#   ppm_04 + birefnet_matting        7   34,70 s   14,03 s     0,40    -11,5%
#   ppm_08 + hr_matting              4   13,48 s   13,48 s     1,00      0,0%
#   ppm_08 + birefnet_matting        6   17,49 s   12,49 s     0,71    -10,3%
#                                       -----------------------------
#                                       74,43 s   47,78 s     0,64
#
# `Conn` -- la metrica che misura proprio le strutture che si spezzano -- cresce in
# modo monotono con la banda in tutti e quattro i casi: allargare non protegge i
# capelli sottili, li degrada. Nel caso peggiore la banda 7 non solo costa 34,70 s
# ma peggiora tutto, e a banda 10 il Grad supera perfino il baseline `none`.
#
# ATTENZIONE, e' il punto che ha fatto scartare il 3. Sulle foto vere l'ottimo e' 2-3,
# ma la scena sintetica di `test_refine.py` ha un bordo vero morbido su **12 px
# nativi** (3 px alla griglia del modello) e li' c'e' una soglia netta:
#
#   banda        2        3        4        5        6
#   errore  0,00241  0,00244  0,00000  0,00000  0,00000   (downsample perfetto)
#   errore  0,00351  0,00359  0,00278  0,00086  0,00000   (con errore di modello)
#
# Sotto la 4 la banda non copre la transizione vera, il trimap dichiara CERTI dei
# pixel genuinamente semitrasparenti, e `cf` li inchioda a 0 o 1. Da 4 in su
# ricostruisce l'alpha **esattamente**. Le foto di PPM-100 hanno bordi molto piu'
# netti di quella scena e quindi non se ne accorgono — ma un soggetto fuori fuoco o
# mosso si', ed e' proprio il caso in cui `cf` serve di piu'.
#
# 4 e' quindi la banda **piu' stretta che soddisfa entrambe le evidenze**: prende gran
# parte del guadagno di tempo (0,64x) senza cadere sotto la soglia del sintetico.
#
# La regola giusta non e' comunque un numero fisso: dovrebbe derivare dalla morbidezza
# gia' presente in `alpha_coarse` (la larghezza della zona 0,05 < a < 0,95 misurata sul
# posto), non dal fattore di downscale e nemmeno da una costante. Vedi CF-PROFILE.md §8.
#
# Limite noto: tre foto, tutte ritratti PPM-100. Tulle, reti e pelo animale non sono
# mai stati provati. Se un giorno `bakeoff/input/` si popola, rifare lo sweep con
# `cf_band.py` prima di fidarsi di questo 4 su quelle categorie.
BAND_PX = 4


def _band_px(coarse_shape: tuple[int, int], native_shape: tuple[int, int]) -> int:
    """Larghezza di banda alla risoluzione del modello. Vedi `BAND_PX`.

    Prende ancora le due forme perche' la scelta *potrebbe* tornare a dipendere
    dalla risoluzione se il test set non-ritratto dicesse il contrario; oggi non
    dipende da niente, e i numeri per cui non dipende sono qui sopra.
    """
    return BAND_PX


def _legacy_adaptive_band_px(
    coarse_shape: tuple[int, int], native_shape: tuple[int, int]
) -> int:
    """La vecchia regola adattiva. Tenuta per poterla rimisurare, non per usarla."""
    scale = max(
        native_shape[0] / max(coarse_shape[0], 1),
        native_shape[1] / max(coarse_shape[1], 1),
    )
    band = 2 + int(round(2 * np.log2(max(scale, 1.0))))
    return int(np.clip(band, 2, 12))


# Gli strumenti di misura (profile_cf, cf_geometry, cf_rtol, probe_guided) chiamano
# questo nome per riprodurre quello che fa la pipeline: deve seguire il default.
_adaptive_band_px = _band_px


# ---------------------------------------------------------------- passo 3


def _refine_band_guided(
    image: np.ndarray, alpha_up: np.ndarray, unknown: np.ndarray, radius: int
) -> np.ndarray:
    """Guided filter con l'immagine nativa come guida, applicato alla sola banda.

    Il guided filter e' edge-aware: riporta l'alpha sfocato dall'upscale sui bordi
    veri dell'immagine a piena risoluzione. E' il raffinatore piu' economico e da
    gia' la maggior parte del guadagno sui bordi netti.
    """
    # La guida DEVE essere float32 nella stessa scala di `src`, cioe' [0, 1].
    # Con una guida uint8 (0..255) il parametro eps e' interpretato nella scala
    # della guida: eps=1e-4 su valori fino a 255 equivale a zero, il filtro divide
    # per varianze quasi nulle e l'uscita diventa caotica — massa del soggetto che
    # oscilla fra il 97% e il 205% al variare del raggio, in modo non monotono.
    guide = np.ascontiguousarray(np.clip(image, 0.0, 1.0).astype(np.float32))
    filtered = cv2.ximgproc.guidedFilter(
        guide=guide, src=alpha_up.astype(np.float32), radius=radius, eps=1e-4
    )
    out = alpha_up.copy()
    out[unknown] = filtered[unknown]
    return np.clip(out, 0.0, 1.0)


# Closed-form matting risolve un sistema lineare sparso con un'incognita per pixel
# incerto. Oltre questa soglia si passa al tiling: su una foto da 24 MP con capelli
# mossi la banda puo' contenere milioni di pixel e il solver esaurirebbe la RAM.
CF_MAX_UNKNOWN = 400_000
CF_TILE = 640
CF_TILE_CONTEXT = 96

# Dopo quanti tile la stima del tempo totale e' attendibile. Misurato su 16 foto
# (CF-PROFILE.md §10): con 3 tile su ~30 il rapporto stima/reale sta fra 0,85x e
# 1,28x, con tendenza a sovrastimare -- che per un preavviso all'utente e' il verso
# giusto. Non e' un costo aggiuntivo: sono soluzioni di tile vere, che servono
# comunque.
_ESTIMATE_AFTER_TILES = 3


# Il precondizionatore di pymatting (ichol) prova una scala di shift che parte da
# 0.0. Sul Laplaciano del matting di una foto vera i primi tentativi falliscono
# quasi sempre — "insufficient positive-definiteness" — e la fattorizzazione viene
# rifatta da zero a ogni scalino. Partire da uno shift che ha qualche speranza
# salta lavoro destinato a fallire; non cambia il risultato, solo il tempo.
_ICHOL_SHIFTS = [1e-3, 1e-2, 1e-1, 0.5, 1.0, 10.0, 100.0, 1000.0, 1e4, 1e5]

# `discard_threshold` regola quanto e' rada la fattorizzazione incompleta: piu' alto
# = piu' veloce da costruire ma piu' debole, quindi piu' iterazioni di cg. I due
# costi si scambiano il lavoro, e il default di pymatting (1e-4) non e' l'ottimo.
# Misurato a piena risoluzione sul percorso reale (results/CF-PROFILE.md):
#
#   dt      ppm_08+matting        ppm_04+hr_matting     iterazioni (ppm_08)
#   1e-4    25,94 s  (1,00x)      10,44 s  (1,00x)        476
#   1e-3    18,70 s  (0,72x)       9,39 s  (0,90x)        689
#   1e-2    37,30 s  (1,44x)      19,20 s  (1,84x)       3629
#   jacobi 100,80 s  (3,89x)      53,99 s  (5,17x)      44879
#
# Oltre 1e-3 il cg esplode e mangia tutto quello che la fattorizzazione risparmia.
_ICHOL_DISCARD_THRESHOLD = 1e-3

# La tolleranza del cg. pymatting usa 1e-7 di default; un alpha a 16 bit ha una
# quantizzazione di 1/65535 = 1,5e-5, quindi 1e-7 risolve ~150 volte piu' fine del
# passo piu' piccolo rappresentabile. Misurato: a 1e-6 nessun pixel cambia di piu'
# di 1/255 (max|delta| 1,9e-3) e il tempo scende ancora. A 1e-5 il bordo-MAE si
# muove alla quarta cifra: e' il punto in cui si comincia a pagare.
_CG_RTOL = 1e-6


def _cf_preconditioner():
    from pymatting import ichol

    return lambda A: ichol(
        A, discard_threshold=_ICHOL_DISCARD_THRESHOLD, shifts=_ICHOL_SHIFTS
    )


def _cf_on_window(
    image: np.ndarray, trimap: np.ndarray, y0: int, y1: int, x0: int, x1: int
) -> np.ndarray:
    """estimate_alpha_cf su una finestra. Restituisce l'alpha della finestra."""
    from pymatting import estimate_alpha_cf

    # Il clip non e' difensivismo inutile: cv2.resize su float32 puo' restituire
    # 1.0000001 per arrotondamento, e pymatting emette un warning e puo' produrre
    # risultati fuori range se l'immagine esce da [0, 1].
    sub_image = np.ascontiguousarray(np.clip(image[y0:y1, x0:x1], 0.0, 1.0).astype(np.float64))
    sub_trimap = np.ascontiguousarray(trimap[y0:y1, x0:x1].astype(np.float64) / 255.0)

    # Se la finestra non contiene ne' FG ne' BG certi il sistema e' indeterminato:
    # il solver divergerebbe. Meglio dichiararlo e lasciare che il chiamante
    # ricada sul valore di partenza.
    has_fg = np.any(sub_trimap >= 1.0)
    has_bg = np.any(sub_trimap <= 0.0)
    if not (has_fg and has_bg):
        raise ValueError("finestra senza vincoli FG/BG")

    return estimate_alpha_cf(
        sub_image,
        sub_trimap,
        preconditioner=_cf_preconditioner(),
        cg_kwargs={"rtol": _CG_RTOL},
    ).astype(np.float32)


class CfCancelled(Exception):
    """`should_cancel` ha chiesto di fermarsi. Il chiamante riceve l'alpha di
    partenza, mai un risultato a meta': un cf interrotto lascerebbe una parte della
    banda raffinata e una no, con una cucitura visibile fra le due."""


def _blend_weight(h: int, w: int, margin: int) -> np.ndarray:
    """Peso di una finestra: 1 al centro, che sfuma verso il bordo su `margin` px.

    Serve a fondere le sovrapposizioni fra tile invece di tagliarle nette. Non
    arriva mai a 0 (il minimo e' 1/(margin+1)): un peso nullo su un pixel coperto
    da una finestra sola lo lascerebbe senza contributo.
    """
    def ramp(n: int) -> np.ndarray:
        i = np.arange(n, dtype=np.float32)
        d = np.minimum(i, n - 1 - i) + 1.0
        return np.clip(d / (margin + 1.0), 0.0, 1.0)

    return ramp(h)[:, None] * ramp(w)[None, :]


def _refine_band_closed_form(
    image: np.ndarray,
    trimap_up: np.ndarray,
    alpha_up: np.ndarray,
    unknown: np.ndarray,
    progress=None,
    should_cancel=None,
) -> np.ndarray:
    """Closed-form matting (Levin) sulla banda, via pymatting.

    Piu' costoso del guided filter ma risolve davvero l'equazione del matting:
    e' quello che recupera i capelli semitrasparenti.

    Due regimi. Se la banda e' piccola si risolve in un colpo sul suo bounding box.
    Se e' grande si procede a tile con contesto di `CF_TILE_CONTEXT` px.

    **Le finestre si fondono, non si tagliano.** La versione precedente risolveva
    ogni tile col suo contesto ma ne riscriveva solo l'interno, contando sul
    contesto per evitare le discontinuita'. Misurato: non basta. Su una foto da
    24 MP con 38 tile i tre salti maggiori dell'alpha cadevano a **1 pixel** dai
    confini di tile e valevano fino a 0,227 contro una mediana di 0,0083 -- 27
    volte il salto tipico, e visibili a occhio (CF-PROFILE.md §11). Ora ogni
    finestra contribuisce per intero con un peso che sfuma sul bordo, e le zone
    sovrapposte sono la media pesata dei tile che le coprono.

    `progress(fatti, totali, secondi_spesi, stima_totale)` viene chiamata dopo ogni
    tile. La stima e' `None` finche' non ci sono almeno `_ESTIMATE_AFTER_TILES` tile
    risolti, poi e' il tempo speso scalato sul carico rimanente: misurata a
    0,85-1,28x del reale su 16 foto. Serve perche' il costo di cf va da 1,2 a 213 s
    e **non e' prevedibile dalla geometria** (sottostima di 3,15x, CF-PROFILE.md §10).

    `should_cancel()` viene interrogata prima di ogni tile; se torna True si solleva
    `CfCancelled`.
    """
    out = alpha_up.copy()
    if not np.any(unknown):
        return out

    ys, xs = np.where(unknown)
    n_unknown = ys.size
    pad = 8
    by0 = max(int(ys.min()) - pad, 0)
    by1 = min(int(ys.max()) + pad + 1, image.shape[0])
    bx0 = max(int(xs.min()) - pad, 0)
    bx1 = min(int(xs.max()) + pad + 1, image.shape[1])

    if n_unknown <= CF_MAX_UNKNOWN:
        if should_cancel is not None and should_cancel():
            raise CfCancelled
        t0 = time.perf_counter()
        try:
            sub_alpha = _cf_on_window(image, trimap_up, by0, by1, bx0, bx1)
        except (ValueError, MemoryError, np.linalg.LinAlgError):
            return out
        window_unknown = unknown[by0:by1, bx0:bx1]
        out[by0:by1, bx0:bx1][window_unknown] = sub_alpha[window_unknown]
        if progress is not None:
            progress(1, 1, time.perf_counter() - t0, time.perf_counter() - t0)
        return np.clip(out, 0.0, 1.0)

    # Le finestre e il loro carico si conoscono dal trimap, senza risolvere niente.
    # Un tile senza NESSUN pixel certo di FG o di BG e' indeterminato e verra'
    # saltato: va escluso dal carico, altrimenti la stima conta lavoro che non si
    # fara' (era il difetto che stimava 0,2 s su 93 s reali).
    windows = []
    for ty in range(by0, by1, CF_TILE):
        for tx in range(bx0, bx1, CF_TILE):
            iy1 = min(ty + CF_TILE, by1)
            ix1 = min(tx + CF_TILE, bx1)
            if not np.any(unknown[ty:iy1, tx:ix1]):
                continue
            cy0 = max(ty - CF_TILE_CONTEXT, 0)
            cx0 = max(tx - CF_TILE_CONTEXT, 0)
            cy1 = min(iy1 + CF_TILE_CONTEXT, image.shape[0])
            cx1 = min(ix1 + CF_TILE_CONTEXT, image.shape[1])
            sub = trimap_up[cy0:cy1, cx0:cx1]
            if not (np.any(sub == TRIMAP_FG) and np.any(sub == TRIMAP_BG)):
                continue
            windows.append((float(unknown[cy0:cy1, cx0:cx1].sum()), cy0, cy1, cx0, cx1))

    if not windows:
        return out

    # Dal piu' carico al meno: i primi tile sono quelli che danno alla stima
    # l'informazione migliore, e sono anche quelli che dominano il totale.
    windows.sort(key=lambda t: -t[0])
    total_load = sum(w[0] for w in windows)

    acc = np.zeros(alpha_up.shape, dtype=np.float32)
    wsum = np.zeros(alpha_up.shape, dtype=np.float32)
    done_load = 0.0
    t0 = time.perf_counter()

    for i, (load, cy0, cy1, cx0, cx1) in enumerate(windows):
        if should_cancel is not None and should_cancel():
            raise CfCancelled
        try:
            win_alpha = _cf_on_window(image, trimap_up, cy0, cy1, cx0, cx1)
        except (ValueError, MemoryError, np.linalg.LinAlgError):
            continue
        w = _blend_weight(cy1 - cy0, cx1 - cx0, CF_TILE_CONTEXT)
        acc[cy0:cy1, cx0:cx1] += win_alpha * w
        wsum[cy0:cy1, cx0:cx1] += w

        done_load += load
        if progress is not None:
            spent = time.perf_counter() - t0
            estimate = (
                spent / done_load * total_load
                if i + 1 >= _ESTIMATE_AFTER_TILES and done_load > 0
                else None
            )
            progress(i + 1, len(windows), spent, estimate)

    covered = wsum > 0
    write = unknown & covered
    out[write] = acc[write] / wsum[write]
    return np.clip(out, 0.0, 1.0)


def refine_alpha(
    image: np.ndarray,
    alpha_coarse: np.ndarray,
    method: str = "none",
    band_px: int | None = None,
    progress=None,
    should_cancel=None,
) -> RefineResult:
    """Porta `alpha_coarse` alla risoluzione di `image`, raffinando solo la banda.

    `image` e' float32 [H, W, 3] in [0, 1] alla risoluzione NATIVA della foto.
    `alpha_coarse` e' float32 in [0, 1] alla risoluzione del modello.
    `method` in {"none", "cf"}, piu' "guided" che resta solo per il banco di prova.

    Nota su "none": non e' un no-op, e' il *baseline da battere*. Fa esattamente
    quello che fanno i tool one-click — upscale bicubico dell'alpha e via. Serve
    per quantificare quanto valgono i passi successivi. **E' il default**: il
    default era "guided", cioe' il raffinatore che la Fase 0 ha deciso di togliere
    dal prodotto perche' non vince mai e su una foto da 24 MP raddoppia l'errore
    (bordo-MAE 0,0866 -> 0,1515). Chi non sceglieva, sceglieva il peggiore.

    `progress` e `should_cancel` valgono solo per "cf" e servono al worker: `cf`
    costa da 1,2 a 213 s su foto vere e il costo non e' prevedibile prima di
    risolvere. Vedi `_refine_band_closed_form`.
    """
    timings: dict[str, float] = {}
    native_h, native_w = image.shape[:2]

    if band_px is None:
        band_px = _band_px(alpha_coarse.shape[:2], (native_h, native_w))

    t = time.perf_counter()
    trimap_coarse = build_trimap(alpha_coarse, band_px)
    timings["trimap"] = time.perf_counter() - t

    t = time.perf_counter()
    alpha_up = cv2.resize(
        alpha_coarse, (native_w, native_h), interpolation=cv2.INTER_CUBIC
    ).astype(np.float32)
    alpha_up = np.clip(alpha_up, 0.0, 1.0)

    # INTER_NEAREST sul trimap: qualunque interpolazione creerebbe valori
    # intermedi fra 0/128/255 e sporcherebbe le maschere di certezza.
    trimap_up = cv2.resize(
        trimap_coarse, (native_w, native_h), interpolation=cv2.INTER_NEAREST
    )
    timings["upscale"] = time.perf_counter() - t

    unknown = trimap_up == TRIMAP_UNKNOWN
    band_fraction = float(unknown.mean())

    t = time.perf_counter()
    if method == "none":
        alpha = alpha_up
    elif method == "guided":
        # Il raggio e' proporzionale al fattore di upscale, NON alla larghezza
        # della banda. Motivo: il compito del guided filter e' riallineare l'alpha
        # ai bordi veri dell'immagine, e il disallineamento e' dell'ordine di un
        # pixel della griglia del modello, cioe' `scale` pixel nativi. Un raggio
        # piu' grande non allinea meglio: erode le strutture sottili, in modo
        # monotono (misurato: massa del soggetto dal 100% al 74% passando da
        # raggio 1 a 12 su una scena di fili da 3 px). Vedi probe_guided.py.
        scale = max(native_h / max(alpha_coarse.shape[0], 1), 1.0)
        radius = int(np.clip(round(scale), 1, 6))
        alpha = _refine_band_guided(image, alpha_up, unknown, radius)
    elif method == "cf":
        alpha = _refine_band_closed_form(
            image, trimap_up, alpha_up, unknown, progress=progress, should_cancel=should_cancel
        )
    else:
        raise ValueError(f"metodo di raffinamento sconosciuto: {method!r}")

    # Invariante: fuori dalla banda l'alpha e' esattamente binario.
    alpha[trimap_up == TRIMAP_FG] = 1.0
    alpha[trimap_up == TRIMAP_BG] = 0.0
    timings["refine"] = time.perf_counter() - t

    return RefineResult(
        alpha=alpha, foreground=None, band_fraction=band_fraction, timings=timings
    )


# ---------------------------------------------------------------- passo 4


def estimate_foreground(image: np.ndarray, alpha: np.ndarray) -> np.ndarray:
    """Colore del foreground decontaminato — Fast Multi-Level Foreground Estimation.

    Germer et al. 2020 (https://arxiv.org/abs/2006.14970), implementazione pymatting.

    Questo e' il passo che elimina gli aloni. Senza di esso i pixel di bordo
    conservano il colore *mescolato* I = a*F + (1-a)*B: se componi il cutout su
    uno sfondo chiaro e l'originale aveva sfondo scuro, quel colore misto si vede
    come un contorno sporco. Qui si stima F separandolo da B.
    """
    from pymatting import estimate_foreground_ml

    fg = estimate_foreground_ml(
        np.clip(image, 0.0, 1.0).astype(np.float64),
        np.clip(alpha, 0.0, 1.0).astype(np.float64),
        return_background=False,
    )
    return np.clip(fg, 0.0, 1.0).astype(np.float32)


# ---------------------------------------------------------------- passo 5


# Oltre questo numero di pixel la foto non si apre nemmeno: 400 MP sono gia' quasi 5 GB in
# float32 RGB, e la pipeline ne tiene in memoria piu' copie. Si controlla prima di
# decodificare, sulle dimensioni dell'intestazione.
MAX_PIXELS = 400_000_000


class ImageTooLarge(ValueError):
    """La foto supera MAX_PIXELS (controllato prima di decodificarla)."""


_SRGB_ICC: bytes | None = None


def _srgb_icc() -> bytes:
    global _SRGB_ICC
    if _SRGB_ICC is None:
        from PIL import ImageCms

        _SRGB_ICC = ImageCms.ImageCmsProfile(ImageCms.createProfile("sRGB")).tobytes()
    return _SRGB_ICC


def _icc_is_rgb(icc: bytes) -> bool:
    """Spazio colore dell'intestazione ICC (byte 16-19): solo un profilo RGB va in un PNG RGB."""
    return len(icc) >= 20 and icc[16:20] == b"RGB "


def _reset_orientation(exif: bytes) -> bytes:
    """L'EXIF con Orientation=1, toccando solo quei due byte nell'IFD0.

    L'orientamento e' gia' applicato ai pixel (exif_transpose): lasciarlo nel cutout lo
    farebbe ruotare una seconda volta. Si corregge il valore sul posto invece di
    riserializzare con Pillow, che rischia di perdere le sotto-IFD (GPS, MakerNote).
    """
    import struct

    prefix = 6 if exif.startswith(b"Exif\x00\x00") else 0
    tiff = exif[prefix:]
    if tiff[:2] == b"II":
        end = "<"
    elif tiff[:2] == b"MM":
        end = ">"
    else:
        return exif
    try:
        (ifd,) = struct.unpack_from(end + "I", tiff, 4)
        (count,) = struct.unpack_from(end + "H", tiff, ifd)
        for i in range(count):
            entry = ifd + 2 + 12 * i
            tag, typ, n = struct.unpack_from(end + "HHI", tiff, entry)
            # Orientation, SHORT (lo standard) o LONG (qualche programma la scrive cosi'): il
            # valore sta a sinistra nei 4 byte del campo, con l'endianness del file.
            if tag == 0x0112 and typ in (3, 4) and n == 1:
                out = bytearray(exif)
                struct.pack_into(end + ("H" if typ == 3 else "I"), out, prefix + entry + 8, 1)
                return bytes(out)
    except struct.error:
        pass
    return exif


def _to_rgb_float(im) -> np.ndarray:
    """I pixel come float32 RGB in [0,1], scalati per la profondita' vera.

    `convert("RGB")` sulle immagini a 16 bit in scala di grigi (I;16, I) taglia a 255
    invece di scalare: la foto diventerebbe quasi bianca. Le RGB a 16 bit Pillow le apre
    gia' a 8 bit, scalate bene.
    """
    if im.mode.startswith("I;16") or im.mode == "I" or im.mode == "F":
        gray = np.asarray(im).astype(np.float32)
        if im.mode != "F" or gray.max(initial=0.0) > 1.0:
            gray /= 65535.0
        np.clip(gray, 0.0, 1.0, out=gray)
        return np.repeat(gray[..., None], 3, axis=2)
    arr = np.asarray(im.convert("RGB"), dtype=np.float32)
    arr /= 255.0
    return arr


def load_image_with_alpha(
    path: str,
) -> tuple[np.ndarray, bytes | None, bytes | None, np.ndarray | None]:
    """Come `load_image`, piu' l'alpha gia' presente nella foto (float32 [0,1]) o None.

    - l'orientamento EXIF si applica ai pixel, e nell'EXIF restituito Orientation vale 1;
    - un profilo ICC non RGB (CMYK, Gray) si converte verso sRGB con ImageCms e si
      restituisce sRGB; se la conversione non riesce, nessun profilo. Mai un profilo non
      RGB in un PNG RGB;
    - oltre MAX_PIXELS solleva ImageTooLarge prima di decodificare.
    """
    from PIL import Image, ImageCms, ImageOps

    Image.MAX_IMAGE_PIXELS = None  # il limite e' MAX_PIXELS, controllato qui sotto
    with Image.open(path) as im:
        if im.width * im.height > MAX_PIXELS:
            raise ImageTooLarge(f"{im.width}x{im.height} oltre {MAX_PIXELS} pixel")
        exif = im.info.get("exif")
        icc = im.info.get("icc_profile") or None
        has_alpha = im.mode in ("RGBA", "LA", "PA", "RGBa", "La") or (
            "transparency" in im.info and im.mode in ("P", "L", "RGB"))
        im = ImageOps.exif_transpose(im)
        if exif:
            exif = _reset_orientation(exif)

        alpha = None
        if has_alpha:
            rgba = im.convert("RGBA")
            alpha = np.asarray(rgba.getchannel("A"), dtype=np.float32)
            alpha /= 255.0
            # Senza alpha ma nel modo del profilo: una foto in grigio resta L, perche' la
            # conversione ICC qui sotto vuole il modo del profilo (Gray -> L) e in RGB fallirebbe.
            im = im.convert("L") if im.mode in ("LA", "L") else rgba.convert("RGB")

        if icc and not _icc_is_rgb(icc):
            try:
                src = ImageCms.ImageCmsProfile(io.BytesIO(icc))
                im = ImageCms.profileToProfile(im, src, ImageCms.createProfile("sRGB"), outputMode="RGB")
                icc = _srgb_icc()
            except Exception:  # noqa: BLE001 — profilo rotto o modo non gestito: nessun profilo
                icc = None
        arr = _to_rgb_float(im)
    return arr, exif, icc, alpha


def load_image(path: str) -> tuple[np.ndarray, bytes | None, bytes | None]:
    """Carica la foto come float32 RGB in [0,1], restituendo anche EXIF e profilo ICC.

    Non riscala e, se il profilo e' RGB, non converte lo spazio colore: il RGB che finisce
    nel cutout deve essere quello originale. Vedi `load_image_with_alpha`.
    """
    arr, exif, icc, _ = load_image_with_alpha(path)
    return arr, exif, icc


PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"


def _png_chunk(chunk_type: bytes, data: bytes) -> bytes:
    """Un chunk PNG: lunghezza(4, big-endian) + tipo(4) + dati + CRC32(4)."""
    import struct
    import zlib

    return (
        struct.pack(">I", len(data))
        + chunk_type
        + data
        + struct.pack(">I", zlib.crc32(chunk_type + data) & 0xFFFFFFFF)
    )


def _inject_png_metadata(png_bytes: bytes, exif: bytes | None, icc: bytes | None) -> bytes:
    """Inserisce i chunk iCCP ed eXIf in un PNG gia' codificato, subito dopo IHDR.

    Serve perche' Pillow **non sa scrivere RGBA a 16 bit**: passare da Pillow per
    reiniettare i metadati declasserebbe silenziosamente l'immagine a 8 bit, che e'
    esattamente il tipo di danno invisibile che questo progetto esiste per evitare.
    Quindi i chunk si scrivono a mano — il formato PNG e' semplice e questo e'
    esatto.
    """
    import zlib

    if icc and not _icc_is_rgb(icc):
        icc = None  # un profilo CMYK o Gray in un PNG RGB e' invalido: meglio nessuno
    if not exif and not icc:
        return png_bytes
    if not png_bytes.startswith(PNG_SIGNATURE):
        raise ValueError("non e' un PNG: firma assente")

    # IHDR e' obbligatoriamente il primo chunk: 8 (firma) + 4 (len) + 4 (tipo)
    # + 13 (dati IHDR) + 4 (crc) = 33 byte.
    ihdr_end = 8 + 4 + 4 + 13 + 4
    if png_bytes[12:16] != b"IHDR":
        raise ValueError("PNG malformato: IHDR non e' il primo chunk")

    extra = b""
    if icc:
        # iCCP: nome profilo (latin-1, null-terminated) + metodo compressione (0)
        # + profilo compresso con zlib.
        extra += _png_chunk(b"iCCP", b"ICC profile\x00\x00" + zlib.compress(icc, 9))
    if exif:
        # eXIf deve contenere l'EXIF a partire dall'header TIFF (II*\0 / MM\0*).
        # Pillow, per i JPEG, restituisce il blob con il prefisso "Exif\0\0":
        # va rimosso, altrimenti il chunk e' invalido.
        payload = exif[6:] if exif.startswith(b"Exif\x00\x00") else exif
        if payload[:2] in (b"II", b"MM"):
            extra += _png_chunk(b"eXIf", payload)

    return png_bytes[:ihdr_end] + extra + png_bytes[ihdr_end:]


# Il cutout si scrive con zlib livello 1 e filtro PNG fisso UP, e con l'RGB azzerato
# nei pixel trasparenti lontani dal soggetto. Misurato su 6 cutout veri a 16 bit
# (bakeoff/results/PNG-COMPRESS.md): rispetto a livello 6 con filtro adattivo, 0,18x
# il tempo e 0,72x la dimensione, lossless su tutto cio' che e' visibile.
_PNG_PARAMS = [cv2.IMWRITE_PNG_COMPRESSION, 1, cv2.IMWRITE_PNG_FILTER, cv2.IMWRITE_PNG_FILTER_UP]

# I pixel con alpha == 0 non si vedono ma portano il colore che la foreground
# estimation ha esteso verso l'esterno, e zlib lo paga come immagine. Si azzerano
# solo oltre questa distanza dal soggetto: chi allarga o sfuma la maschera in un
# editor trova ancora il colore esteso, non il nero. Scelta dell'utente, 2026-11-30.
_KEEP_FOREGROUND_PX = 16


def _zero_far_transparent(arr: np.ndarray, band: int = _KEEP_FOREGROUND_PX) -> None:
    """Azzera in place l'RGB dei pixel trasparenti a piu' di `band` px dal soggetto."""
    transparent = arr[..., 3] == 0
    if not transparent.any():
        return
    # distanceTransform misura la distanza dal pixel nullo piu' vicino; i nulli sono
    # il soggetto (alpha > 0), quindi e' la distanza dal soggetto. Se il soggetto
    # manca del tutto la distanza e' "infinita" e si azzera ogni pixel, giustamente.
    dist = cv2.distanceTransform(transparent.view(np.uint8), cv2.DIST_L2, 3)
    arr[dist > band, :3] = 0


def save_cutout(
    path: str,
    foreground: np.ndarray,
    alpha: np.ndarray,
    exif: bytes | None = None,
    icc: bytes | None = None,
    bit_depth: int = 8,
) -> None:
    """Scrive un PNG RGBA a 8 o 16 bit preservando EXIF e ICC.

    16 bit non e' vanita': dopo la foreground estimation i valori sono continui, e
    su gradienti morbidi (pelle, cieli) la quantizzazione a 8 bit introduce banding
    proprio nelle zone che il cutout mette in evidenza.
    """
    if bit_depth == 16:
        dtype, scale = np.uint16, 65535.0
    elif bit_depth == 8:
        dtype, scale = np.uint8, 255.0
    else:
        raise ValueError(f"bit_depth non supportata: {bit_depth}")

    # Canale per canale in un buffer float32 riusato, direttamente in ordine BGRA (cv2
    # lo vuole cosi' e, a differenza di Pillow, sa scrivere RGBA a 16 bit). Stesso
    # risultato bit per bit di clip(rgba * scale + 0.5) su tutto l'array, ma senza le
    # quattro copie intere: 0,25 s contro 0,6 a 24 MP.
    h, w = alpha.shape
    bgra = np.empty((h, w, 4), dtype=dtype)
    tmp = np.empty((h, w), dtype=np.float32)
    for dst, src in ((0, foreground[..., 2]), (1, foreground[..., 1]), (2, foreground[..., 0]), (3, alpha)):
        np.multiply(src, scale, out=tmp)
        tmp += 0.5
        np.clip(tmp, 0, scale, out=tmp)
        bgra[..., dst] = tmp

    _zero_far_transparent(bgra)

    ok, buf = cv2.imencode(".png", bgra, _PNG_PARAMS)
    if not ok:
        raise RuntimeError(f"encoding PNG {bit_depth}-bit fallito per {path}")

    png_bytes = _inject_png_metadata(buf.tobytes(), exif, icc)
    with open(path, "wb") as fh:
        fh.write(png_bytes)


# ---------------------------------------------------------------- diagnostica


def composite_over(foreground: np.ndarray, alpha: np.ndarray, bg: tuple[float, float, float]) -> np.ndarray:
    """Componi il cutout su un colore piatto. uint8 RGB, per il report.

    Il magenta puro (1, 0, 1) e' lo sfondo diagnostico: non esiste quasi mai nelle
    foto naturali, quindi qualunque residuo di alone o di colore non decontaminato
    salta all'occhio come una frangia colorata.
    """
    bg_arr = np.array(bg, dtype=np.float32).reshape(1, 1, 3)
    a = alpha[..., None]
    out = foreground * a + bg_arr * (1.0 - a)
    return np.clip(out * 255.0 + 0.5, 0, 255).astype(np.uint8)


def find_critical_crops(
    alpha: np.ndarray, n: int = 3, crop: int = 256
) -> list[tuple[int, int, int, int]]:
    """Le n finestre `crop`x`crop` con piu' pixel semitrasparenti.

    Sono le zone dove il matting e' difficile e dove si vedono le differenze fra
    modelli: capelli, pelo, bordi sfocati. Guardare l'immagine intera a schermo
    non dice niente — bisogna guardare qui.
    """
    soft = ((alpha > 0.05) & (alpha < 0.95)).astype(np.float32)
    h, w = soft.shape
    crop = min(crop, h, w)
    if crop < 8:
        return []

    step = max(crop // 2, 1)
    # Integral image: densita' di pixel morbidi per finestra, in O(1) per finestra.
    integral = cv2.integral(soft)

    candidates: list[tuple[float, tuple[int, int, int, int]]] = []
    for y in range(0, h - crop + 1, step):
        for x in range(0, w - crop + 1, step):
            total = (
                integral[y + crop, x + crop]
                - integral[y, x + crop]
                - integral[y + crop, x]
                + integral[y, x]
            )
            candidates.append((float(total), (x, y, crop, crop)))

    candidates.sort(key=lambda item: item[0], reverse=True)

    # Sopprimi le finestre sovrapposte, altrimenti le n migliori sono tutte lo
    # stesso ciuffo di capelli.
    chosen: list[tuple[int, int, int, int]] = []
    for score, box in candidates:
        if score <= 0:
            break
        x, y, cw, ch = box
        if any(abs(x - cx) < crop and abs(y - cy) < crop for cx, cy, _, _ in chosen):
            continue
        chosen.append(box)
        if len(chosen) >= n:
            break
    return chosen
