"""Smoke test della pipeline di raffinamento, senza modelli.

Verifica le invarianti di refine.py su immagini sintetiche, cosi' si sa che la
pipeline e' sana PRIMA di scaricare 4 GB di pesi. Se questi test non passano, i
risultati del bake-off non vogliono dire niente.

    python test_refine.py
"""

from __future__ import annotations

import os
import sys
import tempfile
from pathlib import Path

# I messaggi per l'utente attesi sono in italiano: la lingua (removebg/testi.py) si fissa all'import.
os.environ["BACKDROPPED_LANG"] = "it"

import numpy as np  # noqa: E402

from removebg import refine  # noqa: E402


def _synthetic_scene(h: int = 600, w: int = 800) -> tuple[np.ndarray, np.ndarray]:
    """Una scena con alpha noto: disco morbido rosso su sfondo blu saturo.

    Lo sfondo blu saturo e' scelto per rendere misurabile la decontaminazione: se
    la foreground estimation funziona, il rosso del soggetto sui pixel di bordo
    non deve contenere blu.
    """
    yy, xx = np.mgrid[0:h, 0:w]
    cy, cx, radius = h / 2, w / 2, min(h, w) * 0.3
    dist = np.sqrt((yy - cy) ** 2 + (xx - cx) ** 2)
    # Bordo morbido su 12 px: e' l'alpha "vero" contro cui confrontarsi.
    alpha_true = np.clip((radius - dist) / 12.0 + 0.5, 0.0, 1.0).astype(np.float32)

    fg = np.zeros((h, w, 3), dtype=np.float32)
    fg[..., 0] = 0.85  # rosso
    bg = np.zeros((h, w, 3), dtype=np.float32)
    bg[..., 2] = 0.9  # blu

    composite = fg * alpha_true[..., None] + bg * (1.0 - alpha_true[..., None])
    return composite.astype(np.float32), alpha_true


def _coarse(alpha_true: np.ndarray, factor: int) -> np.ndarray:
    """Simula l'alpha di un modello che ha lavorato a risoluzione ridotta."""
    import cv2

    h, w = alpha_true.shape
    return cv2.resize(
        alpha_true, (w // factor, h // factor), interpolation=cv2.INTER_AREA
    ).astype(np.float32)


def _thin_structures_scene(h: int = 600, w: int = 800) -> tuple[np.ndarray, np.ndarray]:
    """Scena con fili sottili: un disco pieno piu' fili da 3 px e una griglia.

    Serve perche' il disco morbido di `_synthetic_scene` non ha strutture sottili,
    e quindi nasconde il difetto piu' insidioso della pipeline: una banda incerta
    che inghiotte interamente un filo lascia il raffinatore senza pixel certi da
    cui propagare, e il filo viene cancellato o bucherellato.
    """
    import cv2

    alpha = np.zeros((h, w), np.float32)
    # Un blocco pieno, per avere una regione FG certa in ogni caso
    cv2.circle(alpha, (int(w * 0.75), int(h * 0.7)), int(min(h, w) * 0.16), 1.0, -1)
    # Fili sottili: 3 px, sotto la larghezza di banda tipica
    for i in range(7):
        x = int(w * (0.06 + i * 0.055))
        cv2.line(alpha, (x, int(h * 0.08)), (x + int(w * 0.05), int(h * 0.92)), 1.0, 3)
    # Una griglia da 2 px
    for i in range(5):
        y = int(h * (0.15 + i * 0.16))
        cv2.line(alpha, (int(w * 0.05), y), (int(w * 0.48), y), 1.0, 2)

    fg = np.zeros((h, w, 3), np.float32)
    fg[..., 0], fg[..., 1] = 0.90, 0.80  # giallo
    bg = np.zeros((h, w, 3), np.float32)
    bg[..., 2] = 0.85  # blu
    a = alpha[..., None]
    return (fg * a + bg * (1 - a)).astype(np.float32), alpha


def _coarse_with_model_error(alpha_true: np.ndarray, factor: int, shift_px: float = 1.6) -> np.ndarray:
    """Alpha grezzo che simula l'errore di un modello vero, non un downsample perfetto.

    Serve perche' un downsample perfetto rende l'upscale bicubico ottimale per
    costruzione: su quello nessun raffinatore puo' migliorare, e un test che glielo
    chiede misura un'impossibilita', non una regressione.

    L'errore che i modelli fanno davvero e' di **localizzazione**: la maschera e'
    giusta di forma ma spostata di uno-due pixel della griglia del modello rispetto
    ai bordi veri dell'immagine. E' esattamente l'errore che il guided filter esiste
    per correggere, perche' la guida (l'immagine a piena risoluzione) sa dove sono i
    bordi veri.
    """
    import cv2

    h, w = alpha_true.shape
    coarse = cv2.resize(
        alpha_true, (w // factor, h // factor), interpolation=cv2.INTER_AREA
    ).astype(np.float32)
    matrix = np.array([[1.0, 0.0, shift_px], [0.0, 1.0, shift_px * 0.6]], dtype=np.float32)
    return cv2.warpAffine(
        coarse,
        matrix,
        (coarse.shape[1], coarse.shape[0]),
        flags=cv2.INTER_LINEAR,
        borderMode=cv2.BORDER_REPLICATE,
    )


def check(name: str, condition: bool, detail: str = "") -> bool:
    mark = "ok  " if condition else "FAIL"
    print(f"  [{mark}] {name}{(' — ' + detail) if detail else ''}")
    return condition


def test_environment() -> bool:
    print("Ambiente")
    ok = True
    import cv2

    ok &= check("cv2 importato", True, cv2.__version__)
    has_ximgproc = hasattr(cv2, "ximgproc") and hasattr(cv2.ximgproc, "guidedFilter")
    ok &= check(
        "cv2.ximgproc.guidedFilter presente",
        has_ximgproc,
        "" if has_ximgproc else "reinstalla: pip install --force-reinstall opencv-contrib-python",
    )
    try:
        import pymatting  # noqa: F401

        ok &= check("pymatting importato", True)
    except Exception as exc:  # noqa: BLE001
        ok &= check("pymatting importato", False, str(exc))
    return bool(ok)


def test_trimap() -> bool:
    print("Trimap (passo 2)")
    image, alpha_true = _synthetic_scene()
    coarse = _coarse(alpha_true, 4)
    trimap = refine.build_trimap(coarse, band_px=3)

    levels = set(np.unique(trimap).tolist())
    ok = check(
        "solo tre livelli 0/128/255",
        levels <= {refine.TRIMAP_BG, refine.TRIMAP_UNKNOWN, refine.TRIMAP_FG},
        str(sorted(levels)),
    )
    ok &= check("esiste una banda incerta", np.any(trimap == refine.TRIMAP_UNKNOWN))
    ok &= check("esiste FG certo", np.any(trimap == refine.TRIMAP_FG))
    ok &= check("esiste BG certo", np.any(trimap == refine.TRIMAP_BG))

    # Il centro del disco deve essere FG certo, gli angoli BG certi.
    h, w = trimap.shape
    ok &= check("centro = FG certo", trimap[h // 2, w // 2] == refine.TRIMAP_FG)
    ok &= check("angolo = BG certo", trimap[0, 0] == refine.TRIMAP_BG)

    band_frac = float((trimap == refine.TRIMAP_UNKNOWN).mean())
    ok &= check(
        "banda ragionevole (1%-40%)", 0.01 < band_frac < 0.40, f"{band_frac * 100:.1f}%"
    )
    return bool(ok)


def test_refine_invariants() -> bool:
    print("Invarianti del raffinamento (passo 3)")
    image, alpha_true = _synthetic_scene()
    coarse = _coarse(alpha_true, 4)
    ok = True

    errors: dict[str, float] = {}
    for method in ("none", "guided", "cf"):
        result = refine.refine_alpha(image, coarse, method=method)

        ok &= check(
            f"{method}: risoluzione nativa",
            result.alpha.shape == alpha_true.shape,
            f"{result.alpha.shape} vs {alpha_true.shape}",
        )
        ok &= check(
            f"{method}: valori in [0,1]",
            float(result.alpha.min()) >= 0.0 and float(result.alpha.max()) <= 1.0,
            f"[{result.alpha.min():.3f}, {result.alpha.max():.3f}]",
        )
        ok &= check(
            f"{method}: nessun NaN",
            bool(np.isfinite(result.alpha).all()),
        )

        # L'invariante centrale: fuori dalla banda l'alpha e' esattamente binario.
        # Il centro del disco e gli angoli sono certi in qualunque metodo.
        h, w = alpha_true.shape
        ok &= check(f"{method}: centro esattamente 1.0", result.alpha[h // 2, w // 2] == 1.0)
        ok &= check(f"{method}: angolo esattamente 0.0", result.alpha[0, 0] == 0.0)

        errors[method] = float(np.abs(result.alpha - alpha_true).mean())

    print(f"    errore medio assoluto vs alpha vero: "
          + ", ".join(f"{m}={e:.4f}" for m, e in errors.items()))

    # Closed-form matting risolve l'equazione del matting, quindi su una scena
    # sintetica con alpha noto DEVE battere l'upscale bicubico. Se non lo fa, il
    # solver non sta convergendo.
    ok &= check(
        "cf batte il baseline 'none'",
        errors["cf"] <= errors["none"],
        f"{errors['cf']:.4f} vs {errors['none']:.4f}",
    )

    # Su un downsample PERFETTO non si chiede a `guided` di battere `none`:
    # l'upscale bicubico e' ottimale per costruzione e non c'e' niente da
    # correggere. Si chiede solo di non fare danni strutturali — verificato dal
    # gruppo "strutture sottili". Il valore del guided filter si misura sotto, con
    # un alpha grezzo che ha un errore di localizzazione come quelli veri.
    print("  (su downsample perfetto non si pretende che 'guided' migliori: vedi sotto)")

    # --- il test che misura davvero il guided filter ---
    coarse_err = _coarse_with_model_error(alpha_true, 4)
    err_none = float(
        np.abs(refine.refine_alpha(image, coarse_err, method="none").alpha - alpha_true).mean()
    )
    err_guided = float(
        np.abs(refine.refine_alpha(image, coarse_err, method="guided").alpha - alpha_true).mean()
    )
    err_cf = float(
        np.abs(refine.refine_alpha(image, coarse_err, method="cf").alpha - alpha_true).mean()
    )
    print(
        f"    con errore di localizzazione del modello: "
        f"none={err_none:.4f}, guided={err_guided:.4f}, cf={err_cf:.4f}"
    )
    # FINDING, misurato e non aggirato: il guided filter NON corregge l'errore di
    # localizzazione (pari al baseline), il closed-form SI' (lo azzera).
    #
    # Il motivo e' strutturale: il guided filter costruisce un modello lineare
    # locale di `src` in funzione della guida, quindi in mezzo alla banda riproduce
    # l'alpha spostato invece di riportarlo sul bordo vero. Non ha nessuna nozione
    # dei colori di foreground e background — che e' proprio l'informazione che il
    # closed-form matting usa per risolvere I = a*F + (1-a)*B.
    #
    # Conseguenza sul progetto: `cf` e' il raffinatore primario, `guided` non e' un
    # sostituto piu' economico ma un'altra cosa (utile al massimo come lisciatore).
    # Qui si asserisce cio' che e' vero, non cio' che si sperava.
    ok &= check(
        "cf corregge l'errore di localizzazione (lo azzera)",
        err_cf < err_none * 0.5,
        f"{err_cf:.4f} vs {err_none:.4f}",
    )
    ok &= check(
        "guided non corregge la localizzazione ma non peggiora (atteso, documentato)",
        err_guided <= err_none * 1.2,
        f"{err_guided:.4f} vs {err_none:.4f} — vedi commento nel test",
    )
    return bool(ok)


def test_thin_structures_survive() -> bool:
    """Il test di regressione per il difetto piu' insidioso: fili cancellati.

    Trovato su una foto reale di gioielleria (DIS-TE4): l'erosione della banda
    cancellava i fili da 3 px, il raffinatore restava senza ancoraggi FG e
    dissolveva la struttura (closed-form) o la bucherellava (guided filter).
    """
    print("Sopravvivenza delle strutture sottili")
    image, alpha_true = _thin_structures_scene()
    coarse = _coarse(alpha_true, 2)
    ok = True

    # Primo controllo: il trimap deve lasciare pixel FG certi DENTRO i fili.
    trimap = refine.build_trimap(coarse, band_px=4)
    fg_certain = trimap == refine.TRIMAP_FG
    solid_coarse = coarse >= 0.98
    coverage = float(fg_certain[solid_coarse].mean()) if solid_coarse.any() else 0.0
    ok &= check(
        "il trimap conserva ancoraggi FG nelle strutture sottili",
        coverage > 0.25,
        f"{coverage * 100:.1f}% dei pixel solidi resta certo",
    )

    # Secondo controllo, quello che conta: il raffinamento non deve distruggere
    # la massa del soggetto ne' bucarlo.
    true_mass = float((alpha_true >= 0.5).sum())
    for method in ("none", "guided", "cf"):
        result = refine.refine_alpha(image, coarse, method=method)
        mass = float((result.alpha >= 0.5).sum())
        ratio = mass / true_mass if true_mass else 0.0
        ok &= check(
            f"{method}: massa del soggetto conservata",
            0.70 <= ratio <= 1.30,
            f"{ratio * 100:.0f}% della massa vera",
        )

        # Buchi: pixel a 0 circondati da soggetto. Sono i puntini di sfondo che si
        # vedono comparire dentro il soggetto nel report.
        import cv2

        solid = (result.alpha >= 0.5).astype(np.uint8)
        filled = cv2.morphologyEx(
            solid, cv2.MORPH_CLOSE, cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (5, 5))
        )
        holes = float(((filled > 0) & (solid == 0)).sum()) / max(true_mass, 1.0)
        ok &= check(
            f"{method}: nessuna bucherellatura del soggetto",
            holes < 0.05,
            f"{holes * 100:.2f}% di buchi rispetto alla massa",
        )
    return bool(ok)


def test_foreground_estimation() -> bool:
    print("Foreground color estimation (passo 4)")
    image, alpha_true = _synthetic_scene()
    coarse = _coarse(alpha_true, 4)
    result = refine.refine_alpha(image, coarse, method="guided")
    fg = refine.estimate_foreground(image, result.alpha)

    ok = check("forma corretta", fg.shape == image.shape, str(fg.shape))
    ok &= check("valori in [0,1]", float(fg.min()) >= 0.0 and float(fg.max()) <= 1.0)
    ok &= check("nessun NaN", bool(np.isfinite(fg).all()))

    # Il test che conta: nella banda semitrasparente, il foreground stimato deve
    # essere piu' rosso e meno blu dell'immagine composita, perche' e' stato
    # separato dallo sfondo blu. Se questo non succede, gli aloni resteranno.
    band = (alpha_true > 0.2) & (alpha_true < 0.8)
    blue_before = float(image[..., 2][band].mean())
    blue_after = float(fg[..., 2][band].mean())
    ok &= check(
        "il blu dello sfondo e' stato rimosso dalla banda",
        blue_after < blue_before * 0.6,
        f"blu {blue_before:.3f} -> {blue_after:.3f}",
    )
    red_after = float(fg[..., 0][band].mean())
    ok &= check(
        "il rosso del soggetto e' stato recuperato",
        red_after > 0.5,
        f"rosso {float(image[..., 0][band].mean()):.3f} -> {red_after:.3f}",
    )
    return bool(ok)


def test_io_roundtrip() -> bool:
    print("Scrittura file (passo 5)")
    import cv2

    image, alpha_true = _synthetic_scene(h=200, w=300)
    result = refine.refine_alpha(image, _coarse(alpha_true, 4), method="guided")
    fg = refine.estimate_foreground(image, result.alpha)

    ok = True
    with tempfile.TemporaryDirectory() as tmp:
        for depth in (8, 16):
            path = Path(tmp) / f"cutout_{depth}.png"
            try:
                refine.save_cutout(str(path), fg, result.alpha, bit_depth=depth)
            except Exception as exc:  # noqa: BLE001
                ok &= check(f"PNG {depth}-bit scritto", False, f"{type(exc).__name__}: {exc}")
                continue

            ok &= check(f"PNG {depth}-bit scritto", path.exists() and path.stat().st_size > 0)

            # Si rilegge con cv2, NON con Pillow: Pillow non supporta RGBA a 16 bit
            # e troncherebbe a 8 bit in lettura, facendo passare per bug del writer
            # un limite del reader.
            arr = cv2.imread(str(path), cv2.IMREAD_UNCHANGED)
            ok &= check(f"PNG {depth}-bit rileggibile", arr is not None)
            if arr is None:
                continue
            ok &= check(f"PNG {depth}-bit ha 4 canali", arr.ndim == 3 and arr.shape[2] == 4, str(arr.shape))
            ok &= check(
                f"PNG {depth}-bit dimensioni corrette",
                arr.shape[:2] == image.shape[:2],
                str(arr.shape),
            )
            expected_dtype = np.uint16 if depth == 16 else np.uint8
            ok &= check(
                f"PNG {depth}-bit profondita' corretta",
                arr.dtype == expected_dtype,
                str(arr.dtype),
            )
            # L'alpha riletto deve corrispondere a quello scritto.
            scale = 65535.0 if depth == 16 else 255.0
            alpha_read = arr[..., 3].astype(np.float32) / scale
            max_err = float(np.abs(alpha_read - result.alpha).max())
            ok &= check(
                f"PNG {depth}-bit alpha fedele",
                max_err < 1.5 / scale,
                f"errore max {max_err:.6f}",
            )
    return bool(ok)


def test_transparent_band() -> bool:
    """L'RGB dei pixel trasparenti si azzera solo lontano dal soggetto.

    Vicino al bordo deve restare il colore esteso dalla foreground estimation, perche'
    chi allarga la maschera in un editor lo ritrova; lontano e' solo peso nel file
    (PNG-COMPRESS.md). Tutto cio' che e' visibile resta fedele.
    """
    print("Pixel trasparenti nel PNG")
    import cv2

    band = refine._KEEP_FOREGROUND_PX
    h, w = 160, 240
    rng = np.random.default_rng(0)
    fg = rng.uniform(0.2, 0.8, (h, w, 3)).astype(np.float32)
    yy, xx = np.mgrid[:h, :w]
    alpha = np.clip(30.0 - np.hypot(yy - h / 2, xx - w / 2), 0.0, 1.0).astype(np.float32)
    dist = cv2.distanceTransform((alpha == 0).astype(np.uint8), cv2.DIST_L2, 3)
    near = (alpha == 0) & (dist <= band)
    far = dist > band

    ok = True
    with tempfile.TemporaryDirectory() as tmp:
        for depth, scale in ((8, 255.0), (16, 65535.0)):
            path = Path(tmp) / f"band_{depth}.png"
            refine.save_cutout(str(path), fg, alpha, bit_depth=depth)
            arr = cv2.imread(str(path), cv2.IMREAD_UNCHANGED)
            rgb = arr[..., 2::-1].astype(np.float32) / scale
            ok &= check(f"{depth}-bit: ci sono pixel vicini e lontani", near.any() and far.any())
            ok &= check(f"{depth}-bit: lontano dal soggetto RGB a zero", not arr[far][:, :3].any())
            err_near = float(np.abs(rgb[near] - fg[near]).max())
            ok &= check(f"{depth}-bit: entro {band} px il colore esteso resta",
                        err_near < 1.5 / scale, f"errore max {err_near:.6f}")
            visible = alpha > 0
            err_vis = float(np.abs(rgb[visible] - fg[visible]).max())
            ok &= check(f"{depth}-bit: RGB visibile fedele", err_vis < 1.5 / scale, f"errore max {err_vis:.6f}")
    return bool(ok)


def test_metadata_preserved() -> bool:
    """EXIF e ICC devono sopravvivere, anche a 16 bit.

    E' il test che protegge dal danno silenzioso: Pillow non sa scrivere RGBA a
    16 bit, quindi qualunque implementazione che passi da Pillow per reiniettare i
    metadati declassa l'immagine a 8 bit senza dire niente.
    """
    print("Preservazione metadati")
    import cv2
    from PIL import Image

    ok = True
    with tempfile.TemporaryDirectory() as tmp:
        # Un JPEG con EXIF e ICC veri da cui prendere i blob.
        src = Path(tmp) / "src.jpg"
        image, alpha_true = _synthetic_scene(h=120, w=160)
        pil = Image.fromarray((image * 255).astype(np.uint8), mode="RGB")
        exif_obj = Image.Exif()
        exif_obj[0x010F] = "RemoveBackground"  # Make
        exif_obj[0x0110] = "BakeoffTest"  # Model
        # Un profilo ICC VERO (sRGB generato da littleCMS), non byte finti: un
        # profilo malformato fa emettere a libpng "iCCP: too short" a ogni
        # scrittura, e quel rumore su stderr aveva fatto fallire il runner
        # PowerShell del pacchetto. Un test non deve produrre warning spuri.
        from PIL import ImageCms

        fake_icc = ImageCms.ImageCmsProfile(ImageCms.createProfile("sRGB")).tobytes()
        pil.save(src, format="JPEG", exif=exif_obj.tobytes(), icc_profile=fake_icc, quality=95)

        loaded, exif, icc = refine.load_image(str(src))
        ok &= check("EXIF letto dal sorgente", bool(exif), f"{len(exif or b'')} byte")
        ok &= check("ICC letto dal sorgente", bool(icc), f"{len(icc or b'')} byte")

        result = refine.refine_alpha(loaded, _coarse(alpha_true, 4), method="guided")
        alpha = cv2.resize(result.alpha, (loaded.shape[1], loaded.shape[0]))

        for depth in (8, 16):
            out = Path(tmp) / f"out_{depth}.png"
            refine.save_cutout(str(out), loaded, alpha, exif=exif, icc=icc, bit_depth=depth)

            raw = out.read_bytes()
            ok &= check(f"{depth}-bit: chunk iCCP presente", b"iCCP" in raw)
            ok &= check(f"{depth}-bit: chunk eXIf presente", b"eXIf" in raw)

            # La profondita' NON deve essere stata declassata dall'iniezione.
            arr = cv2.imread(str(out), cv2.IMREAD_UNCHANGED)
            expected_dtype = np.uint16 if depth == 16 else np.uint8
            ok &= check(
                f"{depth}-bit: profondita' intatta dopo iniezione metadati",
                arr is not None and arr.dtype == expected_dtype,
                str(arr.dtype) if arr is not None else "illeggibile",
            )

            # E Pillow deve saper rileggere i metadati che abbiamo scritto.
            with Image.open(out) as im:
                read_icc = im.info.get("icc_profile")
                ok &= check(
                    f"{depth}-bit: ICC rileggibile e identico",
                    read_icc == icc,
                    f"{len(read_icc or b'')} byte vs {len(icc)}",
                )
                read_exif = im.getexif()
                ok &= check(
                    f"{depth}-bit: EXIF rileggibile",
                    read_exif.get(0x010F) == "RemoveBackground",
                    str(read_exif.get(0x010F)),
                )
    return bool(ok)


def _png_with_size(src: Path, dst: Path, width: int, height: int) -> None:
    """Un PNG vero con l'IHDR riscritto per dichiarare `width`x`height` (CRC corretto): i dati
    non bastano a decodificarlo, quindi il limite deve scattare sull'intestazione."""
    import struct
    import zlib

    raw = bytearray(src.read_bytes())
    ihdr = bytes(raw[12:16]) + struct.pack(">II", width, height) + bytes(raw[24:29])
    raw[16:24] = struct.pack(">II", width, height)
    raw[29:33] = struct.pack(">I", zlib.crc32(ihdr) & 0xFFFFFFFF)
    dst.write_bytes(bytes(raw))


def _gray_icc(gamma: float) -> bytes:
    """Un profilo ICC v2 Gray minimo (desc, wtpt D50, kTRC a gamma fisso, cprt), scritto a mano:
    ImageCms.createProfile non fa profili Gray e Windows non ne installa nessuno. Con gamma 1
    il grigio 128 diventa 188 in sRGB: una conversione mancata si vede."""
    import struct

    def s15(x: float) -> bytes:
        return struct.pack(">i", round(x * 65536))

    d50 = s15(0.9642) + s15(1.0) + s15(0.8249)
    text = b"Gray di prova\x00"
    tags = [
        (b"desc", b"desc" + bytes(4) + struct.pack(">I", len(text)) + text + bytes(4 + 4 + 2 + 1 + 67)),
        (b"wtpt", b"XYZ " + bytes(4) + d50),
        (b"kTRC", b"curv" + bytes(4) + struct.pack(">IH", 1, round(gamma * 256)) + bytes(2)),
        (b"cprt", b"text" + bytes(4) + b"nessuno\x00"),
    ]
    offset = 128 + 4 + 12 * len(tags)
    table = data = b""
    for sig, body in tags:
        body += bytes(-len(body) % 4)
        table += sig + struct.pack(">II", offset + len(data), len(body))
        data += body
    header = (struct.pack(">I", offset + len(data)) + bytes(4) + bytes([2, 0x10, 0, 0])
              + b"mntrGRAYXYZ " + bytes(12) + b"acsp" + bytes(28) + d50 + bytes(48))
    return header + struct.pack(">I", len(tags)) + table + data


def test_foto_particolari() -> bool:
    print("Foto particolari: 16 bit grigio, orientamento EXIF, CMYK, trasparenza, limite")
    import cv2
    from PIL import Image, ImageCms

    from removebg import pipeline

    ok = True
    with tempfile.TemporaryDirectory() as tmp:
        tmp = Path(tmp)

        # 16 bit in scala di grigi (PNG e TIFF): scalato, non tagliato a 255.
        ramp = np.linspace(0, 65535, 48 * 64).reshape(48, 64).astype(np.uint16)
        for name in ("g16.png", "g16.tif"):
            cv2.imwrite(str(tmp / name), ramp)
            arr, _, _ = refine.load_image(str(tmp / name))
            err = float(np.abs(arr[..., 0] - ramp / 65535.0).max())
            ok &= check(f"{name}: grigio 16 bit scalato", arr.shape == (48, 64, 3) and err < 1e-4,
                        f"errore massimo {err:.5f}, media {arr.mean():.3f}")
        cv2.imwrite(str(tmp / "gf.tif"), (ramp / 65535.0).astype(np.float32))
        arr, _, _ = refine.load_image(str(tmp / "gf.tif"))
        ok &= check("TIFF float: valori in [0,1] conservati", abs(float(arr.mean()) - 0.5) < 0.01, f"{arr.mean():.3f}")
        rgb16 = np.dstack([ramp, ramp // 2, ramp // 4])
        cv2.imwrite(str(tmp / "rgb16.png"), rgb16)
        arr, _, _ = refine.load_image(str(tmp / "rgb16.png"))
        err = float(np.abs(arr[..., 2] - ramp / 65535.0).max())  # cv2 scrive BGR: il B e' ramp
        ok &= check("RGB 16 bit: scalato a 8 bit, non tagliato", err < 1 / 255 + 1e-4, f"errore {err:.4f}")

        # Orientamento EXIF 6 (ruotata di 90 gradi): applicato ai pixel, Orientation=1 nel cutout.
        base = np.zeros((40, 60, 3), dtype=np.uint8)
        base[:, :30] = (255, 0, 0)
        exif = Image.Exif()
        exif[0x0112] = 6
        exif[0x010F] = "RemoveBackground"
        Image.fromarray(base).save(tmp / "ruotata.jpg", exif=exif.tobytes(), quality=95)
        arr, exif_out, _ = refine.load_image(str(tmp / "ruotata.jpg"))
        ok &= check("Orientation=6: pixel ruotati", arr.shape == (60, 40, 3), str(arr.shape))
        # Ruotata di 90 gradi in senso orario: la meta' sinistra (rossa) finisce in alto.
        ok &= check("Orientation=6: verso giusto", arr[:30, :, 0].mean() > 0.9 and arr[30:, :, 0].mean() < 0.1)
        read = Image.Exif()
        read.load(exif_out)
        ok &= check("EXIF conservato con Orientation=1", read.get(0x0112) == 1 and read.get(0x010F) == "RemoveBackground",
                    f"{read.get(0x0112)} {read.get(0x010F)}")
        out = tmp / "ruotata_cutout.png"
        refine.save_cutout(str(out), arr, np.ones(arr.shape[:2], np.float32), exif=exif_out)
        with Image.open(out) as im:
            ok &= check("cutout: Orientation=1 nell'eXIf", im.getexif().get(0x0112) == 1, str(im.getexif().get(0x0112)))

        # CMYK: convertito verso sRGB con il suo profilo; nel PNG solo un profilo RGB.
        red = np.zeros((32, 32, 3), dtype=np.uint8)
        red[...] = (200, 30, 30)
        cmyk = Image.fromarray(red).convert("CMYK")
        cmyk.save(tmp / "cmyk_nudo.jpg", quality=95)
        arr, _, icc = refine.load_image(str(tmp / "cmyk_nudo.jpg"))
        ok &= check("CMYK senza profilo: RGB, nessun profilo", icc is None and arr[..., 0].mean() > arr[..., 2].mean(),
                    f"{arr.reshape(-1, 3).mean(0)}")
        swop = Path("C:/Windows/System32/spool/drivers/color/RSWOP.icm")
        if swop.exists():
            cmyk.save(tmp / "cmyk.jpg", quality=95, icc_profile=swop.read_bytes())
            arr, _, icc = refine.load_image(str(tmp / "cmyk.jpg"))
            mean = arr.reshape(-1, 3).mean(0)
            ok &= check("CMYK con profilo: convertito, profilo sRGB",
                        icc is not None and icc[16:20] == b"RGB " and mean[0] > 0.5 and mean[2] < 0.4, f"{mean}")
        else:
            print("  [salto] RSWOP.icm assente: CMYK con profilo non provato")
        fake_gray = bytes(16) + b"GRAY" + bytes(108)
        Image.fromarray(red[..., 0]).save(tmp / "grigio.png", icc_profile=fake_gray)
        _, _, icc = refine.load_image(str(tmp / "grigio.png"))
        ok &= check("profilo Gray (illeggibile): nessun profilo", icc is None, f"{len(icc or b'')} byte")
        # Profilo Gray vero (gamma 1): convertito verso sRGB anche con la trasparenza (LA), non
        # solo in L. Il grigio 128 lineare diventa ~188 in sRGB; senza conversione resterebbe 128.
        gray_icc = _gray_icc(1.0)
        la = np.zeros((16, 16, 2), dtype=np.uint8)
        la[..., 0] = 128
        la[:, 8:, 1] = 255
        Image.fromarray(la, "LA").save(tmp / "grigio_la.png", icc_profile=gray_icc)
        Image.fromarray(la[..., 0], "L").save(tmp / "grigio_l.png", icc_profile=gray_icc)
        for name in ("grigio_l.png", "grigio_la.png"):
            arr, _, icc, alpha = refine.load_image_with_alpha(str(tmp / name))
            got = arr[0, 0] * 255
            ok &= check(f"{name} con profilo Gray: toni convertiti, profilo sRGB",
                        icc is not None and icc[16:20] == b"RGB " and np.all(np.abs(got - 188) <= 2),
                        f"{got} {icc[16:20] if icc else None}")
        ok &= check("grigio_la.png: alpha conservato",
                    alpha is not None and alpha[:, :8].max() == 0 and alpha[:, 8:].min() == 1)
        out = tmp / "cmyk_cutout.png"
        refine.save_cutout(str(out), np.zeros((8, 8, 3), np.float32), np.ones((8, 8), np.float32),
                           icc=bytes(16) + b"CMYK" + bytes(108))
        ok &= check("save_cutout non scrive un profilo CMYK", b"iCCP" not in out.read_bytes())

        # Trasparenza gia' presente: alpha restituito per RGBA, LA e P con trasparenza.
        rgba = np.zeros((20, 30, 4), dtype=np.uint8)
        rgba[..., 0] = 255
        rgba[:, 15:, 3] = 255
        Image.fromarray(rgba, "RGBA").save(tmp / "rgba.png")
        Image.fromarray(rgba, "RGBA").convert("LA").save(tmp / "la.png")
        pal = Image.fromarray((rgba[..., 3] // 255).astype(np.uint8), "P")  # indice 0 a sinistra
        pal.putpalette([255, 0, 0, 255, 0, 0])
        pal.save(tmp / "p.png", transparency=0)
        for name in ("rgba.png", "la.png", "p.png"):
            _, _, _, alpha = refine.load_image_with_alpha(str(tmp / name))
            good = alpha is not None and alpha[:, :15].max() == 0 and alpha[:, 15:].min() == 1
            ok &= check(f"{name}: alpha originale letto", good,
                        "nessuno" if alpha is None else f"{alpha[:, :15].max()} {alpha[:, 15:].min()}")
        _, _, _, alpha = refine.load_image_with_alpha(str(tmp / "cmyk_nudo.jpg"))
        ok &= check("JPEG: nessun alpha", alpha is None)

        # Limite: si controlla sull'intestazione, prima di decodificare.
        big = tmp / "enorme.png"
        _png_with_size(tmp / "rgba.png", big, 30000, 20000)
        try:
            refine.load_image(str(big))
            raised = "nessuna eccezione"
        except refine.ImageTooLarge:
            raised = "ImageTooLarge"
        except Exception as exc:  # noqa: BLE001
            raised = type(exc).__name__
        ok &= check("600 MP: ImageTooLarge prima di decodificare", raised == "ImageTooLarge", raised)
        try:
            pipeline._load(big)
            message = ""
        except pipeline.UserError as exc:
            message = str(exc)
        ok &= check("messaggio per l'utente", message == "Immagine troppo grande.", message)
    return bool(ok)


def test_orientation_long() -> bool:
    print("Orientation EXIF scritta come LONG (tipo 4): portata a 1, endianness del file")
    import struct

    ok = True
    for order, end in ((b"II", "<"), (b"MM", ">")):
        # TIFF minimo: intestazione, IFD0 con Make (ASCII, fuori campo) e Orientation LONG = 6.
        make = b"RemoveBackground\x00"
        ifd_off = 8
        data_off = ifd_off + 2 + 12 * 2 + 4
        tiff = bytearray(order + struct.pack(end + "HI", 42, ifd_off))
        tiff += struct.pack(end + "H", 2)
        tiff += struct.pack(end + "HHII", 0x010F, 2, len(make), data_off)
        tiff += struct.pack(end + "HHII", 0x0112, 4, 1, 6)
        tiff += struct.pack(end + "I", 0) + make
        exif = b"Exif\x00\x00" + bytes(tiff)
        out = refine._reset_orientation(exif)
        value_at = 6 + ifd_off + 2 + 12 + 8
        (value,) = struct.unpack_from(end + "I", out, value_at)
        name = order.decode()
        ok &= check(f"{name}: Orientation LONG portata a 1", value == 1, str(value))
        same = out[:value_at] == exif[:value_at] and out[value_at + 4:] == exif[value_at + 4:]
        ok &= check(f"{name}: nessun altro byte toccato", same and len(out) == len(exif))
    return bool(ok)


def test_critical_crops() -> bool:
    print("Selezione delle finestre critiche")
    image, alpha_true = _synthetic_scene()
    result = refine.refine_alpha(image, _coarse(alpha_true, 4), method="guided")
    boxes = refine.find_critical_crops(result.alpha, n=3, crop=256)

    ok = check("trovate finestre", len(boxes) > 0, f"{len(boxes)} finestre")
    h, w = result.alpha.shape
    for x, y, cw, ch in boxes:
        ok &= check(
            f"finestra ({x},{y}) dentro l'immagine",
            0 <= x and 0 <= y and x + cw <= w and y + ch <= h,
        )
    # Le finestre devono contenere davvero pixel morbidi: se ne restituisse tre
    # finestre di sfondo piatto il report sarebbe inutile.
    for idx, (x, y, cw, ch) in enumerate(boxes):
        patch = result.alpha[y : y + ch, x : x + cw]
        soft = float(((patch > 0.05) & (patch < 0.95)).mean())
        ok &= check(f"finestra {idx} contiene bordo morbido", soft > 0.005, f"{soft * 100:.2f}%")
    return bool(ok)


def main() -> int:
    tests = [
        test_environment,
        test_trimap,
        test_refine_invariants,
        test_thin_structures_survive,
        test_foreground_estimation,
        test_io_roundtrip,
        test_transparent_band,
        test_metadata_preserved,
        test_foto_particolari,
        test_orientation_long,
        test_critical_crops,
    ]
    results = []
    for fn in tests:
        try:
            results.append(fn())
        except Exception:  # noqa: BLE001
            import traceback

            print(f"  [FAIL] eccezione in {fn.__name__}")
            traceback.print_exc()
            results.append(False)
        print()

    passed = sum(results)
    print("=" * 60)
    if all(results):
        print(f"Tutti i {len(results)} gruppi di test passati.")
        return 0
    print(f"{passed}/{len(results)} gruppi passati — NON lanciare il bake-off finche' non passano tutti.")
    return 1


if __name__ == "__main__":
    sys.exit(main())
