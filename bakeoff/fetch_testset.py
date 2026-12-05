"""Scarica test set pubblici con alpha ground-truth.

Perche' vale la pena: con il ground-truth si passa dal "guarda e giudica" a
metriche misurabili (SAD, MSE, Grad, Conn), e un giudizio a occhio su 20 foto puo'
sbagliare la classifica mentre 500 immagini con GT no.

## Il problema della contaminazione, che decide quali dataset usare

I modelli che stiamo confrontando dichiarano questi dati di addestramento:

  BiRefNet (general/HR)  DIS5K-TR, DUTS, HRSOD, UHRSD, P3M-10k
  BiRefNet-matting       P3M-10k, dati "humans", AM-2k
  RMBG-2.0               15k immagini licenziate proprietarie (composizione ignota)
  BEN2                   ignoto

Quindi:

  - **DIS-TE4** e' lo split di test di DIS5K, ma DIS5K-TR e' NEI dati di training
    di BiRefNet. Non e' lo stesso dato, ma e' la stessa distribuzione e lo stesso
    processo di annotazione: BiRefNet gioca in casa. Usarlo va bene per stressare
    le strutture minuziose (reti, rami, topologie complesse ad alta risoluzione),
    NON per dichiarare un vincitore.
  - **P3M-500-NP** e **AM-2k** sono contaminati allo stesso modo (P3M-10k e AM-2k
    sono in training). Esclusi.
  - **AIM-500** e' un benchmark nato come test-only e non compare in nessuna delle
    liste di training sopra. E' il piu' equo per la classifica quantitativa, ma sta
    su Google Drive dietro un accordo di rilascio che **deve accettare l'utente**,
    non questo script.

Conclusione operativa: DIS-TE4 come stress test automatico, AIM-500 come giudice
quantitativo se accetti l'accordo, piu' foto reali ad alta risoluzione per il
giudizio onesto e per i tempi veri.

    python fetch_testset.py --source dis-te4 --limit 20
    python fetch_testset.py --source dis-vd --limit 10 --out input_dis
    python fetch_testset.py --source aim500 --aim500-zip C:\\percorso\\AIM-500.zip
"""

from __future__ import annotations

import argparse
import io
import sys
from pathlib import Path

import numpy as np

# Mirror HF di DIS5K (porting da github.com/xuebinqin/DIS). Ha i propri
# "Terms of Use" nel repo: e' un dataset accademico, uso di ricerca.
DIS_REPO = "nobg/DIS5K"

# DIS-TE4 e' lo split a complessita' strutturale massima dei quattro (TE1->TE4
# crescono in difficolta'): reti, rami, oggetti traforati ad alta risoluzione.
DIS_SPLITS = {
    "dis-te4": "DIS_TE4",
    "dis-te3": "DIS_TE3",
    "dis-vd": "DIS_VD",
}

# Dimensioni note degli split, per calcolare il passo di campionamento. I file
# parquet sono ordinati per tassonomia (1#Accessories#1#Bag#..., poi Clothes,
# poi Jewelry...): prendere i primi N da' sei borse e quattro gioielli, non un
# campione del dataset. Serve attraversarlo a passi.
DIS_SPLIT_SIZES = {"DIS_TE4": 500, "DIS_TE3": 500, "DIS_VD": 470}

# PPM-100 (Photographic Portrait Matting), benchmark di MODNet.
# E' il pezzo che mancava: alpha MORBIDO su ritratti da 1080p a 4K, cioe' capelli
# veri a risoluzione vera. E non e' nelle liste di training di BiRefNet (che cita
# DIS5K-TR, DUTS, HRSOD, UHRSD, P3M-10k, AM-2k), quindi il confronto e' equo.
# Immagini: Flickr Creative Commons (uso commerciale e modifiche permesse).
# Alpha annotati: CC BY-NC-SA 4.0 -> uso NON commerciale.
PPM100_GDRIVE_ID = "1JUx-EPoV9QAhQgmW0AyOen-xKQUzZia-"


def fetch_ppm100(limit: int, out_dir: Path, zip_path: Path | None) -> int:
    """Scarica ed estrae PPM-100. Alpha morbido, 1080p-4K, nessun accordo da firmare."""
    import zipfile

    from PIL import Image

    if zip_path is None:
        cache = Path("cache")
        cache.mkdir(exist_ok=True)
        zip_path = cache / "PPM-100.zip"
        if not zip_path.exists():
            try:
                import gdown
            except ImportError:
                print(
                    "serve gdown: pip install gdown\n"
                    "oppure scarica a mano e passa --zip:\n"
                    f"  https://drive.google.com/file/d/{PPM100_GDRIVE_ID}/view",
                    file=sys.stderr,
                )
                return 0
            print(f"scarico PPM-100 da Google Drive in {zip_path}...")
            try:
                gdown.download(id=PPM100_GDRIVE_ID, output=str(zip_path), quiet=False)
            except Exception as exc:  # noqa: BLE001
                print(
                    f"download fallito: {type(exc).__name__}: {exc}\n"
                    f"scarica a mano e passa --zip:\n"
                    f"  https://drive.google.com/file/d/{PPM100_GDRIVE_ID}/view",
                    file=sys.stderr,
                )
                return 0
        else:
            print(f"uso lo zip gia' in cache: {zip_path}")

    images_dir = out_dir
    gt_dir = out_dir / "_gt"
    images_dir.mkdir(parents=True, exist_ok=True)
    gt_dir.mkdir(parents=True, exist_ok=True)

    with zipfile.ZipFile(zip_path) as zf:
        names = [n for n in zf.namelist() if not n.endswith("/")]
        photos = sorted(
            n for n in names if "/image" in n.lower() and n.lower().endswith((".jpg", ".jpeg", ".png"))
        )
        mattes = {
            Path(n).stem: n
            for n in names
            if ("/matte" in n.lower() or "/alpha" in n.lower() or "/mask" in n.lower())
            and n.lower().endswith((".png", ".jpg"))
        }
        if not photos or not mattes:
            print(
                "struttura dello zip inattesa: non trovo le cartelle image/matte.\n"
                f"primi nomi nello zip: {names[:12]}",
                file=sys.stderr,
            )
            return 0

        # Passo di campionamento anche qui: i benchmark sono spesso ordinati per
        # categoria o per nome, e i primi N non sono un campione.
        stride = max(len(photos) // max(limit, 1), 1)
        written = 0
        for i, name in enumerate(photos):
            if written >= limit:
                break
            if i % stride != 0:
                continue
            stem = Path(name).stem
            if stem not in mattes:
                continue
            with zf.open(name) as fh:
                img = Image.open(io.BytesIO(fh.read())).convert("RGB")
            with zf.open(mattes[stem]) as fh:
                alpha = Image.open(io.BytesIO(fh.read())).convert("L")
            safe = f"ppm_{written:02d}_{stem}"[:60]
            img.save(images_dir / f"{safe}.png")
            alpha.save(gt_dir / f"{safe}.png")
            written += 1
            print(f"  [{written:2d}/{limit}] {safe}  {img.size[0]}x{img.size[1]}")

    print(f"\n{written} immagini in {images_dir.resolve()}")
    print(f"ground-truth in {gt_dir.resolve()}")
    return written


def fetch_dis(split: str, limit: int, out_dir: Path) -> int:
    """Scarica in streaming i primi `limit` campioni di uno split DIS5K.

    Streaming e non download completo: gli shard parquet sono 300-480 MB e ne
    servono venti immagini. `datasets` fa range request sui row group.
    """
    from datasets import load_dataset

    hf_split = DIS_SPLITS[split]
    print(f"streaming {DIS_REPO} split {hf_split} (primi {limit} campioni)...")

    try:
        ds = load_dataset(DIS_REPO, split=hf_split, streaming=True)
    except Exception as exc:  # noqa: BLE001
        print(f"ERRORE: streaming fallito: {type(exc).__name__}: {exc}", file=sys.stderr)
        return 0

    images_dir = out_dir
    gt_dir = out_dir / "_gt"
    images_dir.mkdir(parents=True, exist_ok=True)
    gt_dir.mkdir(parents=True, exist_ok=True)

    total = DIS_SPLIT_SIZES.get(hf_split, limit * 10)
    stride = max(total // max(limit, 1), 1)
    print(f"  passo di campionamento: 1 ogni {stride} (split di {total}) per coprire le categorie")

    written = 0
    for i, sample in enumerate(ds):
        if written >= limit:
            break
        # Salta senza toccare sample["image"]: la decodifica del parquet avviene
        # all'accesso al campo, quindi scartare e' quasi gratis.
        if i % stride != 0:
            continue
        try:
            image = sample["image"]
            label = sample["label"]
            raw_name = sample.get("image_name") or f"{hf_split}_{i:04d}.jpg"
        except Exception as exc:  # noqa: BLE001
            print(f"  campione {i} illeggibile: {exc}")
            continue

        # I nomi DIS5K contengono '#' come separatore di tassonomia
        # (1#Accessories#1#Bag#1347...jpg): illegale/scomodo in molti contesti,
        # e rende i nomi lunghissimi. Si accorcia mantenendo la categoria.
        stem = Path(raw_name).stem
        parts = [p for p in stem.split("#") if p]
        category = parts[3] if len(parts) > 3 else (parts[-1] if parts else "img")
        safe = f"{hf_split.lower()}_{written:02d}_{category}"[:60]

        image.convert("RGB").save(images_dir / f"{safe}.png")
        # Il GT di DIS5K e' binario (maschera), non un alpha morbido: le metriche
        # di matting su questo dataset misurano la forma, non la trasparenza.
        label.convert("L").save(gt_dir / f"{safe}.png")
        written += 1
        print(f"  [{written:2d}/{limit}] {safe}  {image.size[0]}x{image.size[1]}")

    print(f"\n{written} immagini in {images_dir.resolve()}")
    print(f"ground-truth (BINARIO) in {gt_dir.resolve()}")
    return written


def fetch_aim500(zip_path: Path, limit: int, out_dir: Path) -> int:
    """Estrae AIM-500 da uno zip che hai scaricato tu.

    Non scarica: AIM-500 e' su Google Drive dietro un accordo di rilascio che va
    letto e accettato dalla persona che lo usa. Accettarlo per conto tuo non
    sarebbe corretto e non e' compito di uno script.

      accordo:  https://jizhizili.github.io/files/aim_dataset_agreement/AIM-500_Dataset_Release_Agreement.pdf
      download: https://drive.google.com/drive/folders/1IyPiYJUp-KtOoa-Hsm922VU3aCcidjjz
      licenza:  MIT
    """
    import zipfile

    if not zip_path.exists():
        print(f"ERRORE: {zip_path} non trovato.", file=sys.stderr)
        return 0

    images_dir = out_dir
    gt_dir = out_dir / "_gt"
    images_dir.mkdir(parents=True, exist_ok=True)
    gt_dir.mkdir(parents=True, exist_ok=True)

    from PIL import Image

    with zipfile.ZipFile(zip_path) as zf:
        names = zf.namelist()
        # La struttura interna di AIM-500 non e' documentata nel README: si cercano
        # le cartelle per convenzione invece di assumerne una.
        originals = sorted(
            n
            for n in names
            if "/original" in n.lower() and n.lower().endswith((".jpg", ".jpeg", ".png"))
        )
        mattes = {
            Path(n).stem: n
            for n in names
            if ("/mask" in n.lower() or "/alpha" in n.lower() or "/matte" in n.lower())
            and n.lower().endswith(".png")
        }
        if not originals:
            print(
                "ERRORE: nessuna cartella 'original' trovata nello zip. "
                f"Primi nomi: {names[:10]}",
                file=sys.stderr,
            )
            return 0

        written = 0
        for name in originals:
            if written >= limit:
                break
            stem = Path(name).stem
            if stem not in mattes:
                continue
            with zf.open(name) as fh:
                img = Image.open(io.BytesIO(fh.read())).convert("RGB")
            with zf.open(mattes[stem]) as fh:
                alpha = Image.open(io.BytesIO(fh.read())).convert("L")
            safe = f"aim_{written:02d}_{stem}"[:60]
            img.save(images_dir / f"{safe}.png")
            alpha.save(gt_dir / f"{safe}.png")
            written += 1
            print(f"  [{written:2d}/{limit}] {safe}  {img.size[0]}x{img.size[1]}")

    print(f"\n{written} immagini in {images_dir.resolve()}")
    print(f"ground-truth (ALPHA MORBIDO) in {gt_dir.resolve()}")
    return written


def report_gt_nature(gt_dir: Path) -> None:
    """Dice se il ground-truth e' binario o morbido, misurandolo.

    Non e' pedanteria: su un GT binario le metriche di matting (SAD, Grad) non
    misurano la qualita' sui capelli, perche' il riferimento stesso non ha
    trasparenza. Saperlo evita di trarre la conclusione sbagliata dai numeri.
    """
    from PIL import Image

    files = sorted(gt_dir.glob("*.png"))
    if not files:
        return
    soft_fractions = []
    for path in files[:20]:
        with Image.open(path) as im:
            a = np.asarray(im.convert("L"), dtype=np.float32) / 255.0
        soft_fractions.append(float(((a > 0.05) & (a < 0.95)).mean()))
    mean_soft = float(np.mean(soft_fractions)) * 100
    nature = "MORBIDO (alpha vero)" if mean_soft > 1.0 else "quasi BINARIO"
    print(f"\nNatura del ground-truth: {nature} — {mean_soft:.2f}% di pixel semitrasparenti")
    if mean_soft <= 1.0:
        print(
            "  Attenzione: con GT binario le metriche di matting NON misurano la\n"
            "  qualita' su capelli e trasparenze. Servono per la forma e la\n"
            "  topologia (reti, rami), non per il bordo morbido."
        )


def main() -> int:
    ap = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter
    )
    ap.add_argument(
        "--source",
        default="ppm100",
        choices=["ppm100", *DIS_SPLITS, "aim500"],
        help="ppm100 = alpha MORBIDO su ritratti 1080p-4K, scaricabile senza accordo "
        "(default, ed e' quello che serve per giudicare i capelli); "
        "dis-te4 = massima complessita' strutturale (reti, rami) ma GT binario; "
        "aim500 = alpha morbido su categorie diverse, richiede il tuo consenso",
    )
    ap.add_argument("--limit", type=int, default=20)
    ap.add_argument("--out", type=Path, default=None, help="default: input_<source>")
    ap.add_argument(
        "--aim500-zip",
        type=Path,
        default=None,
        help="percorso dello zip AIM-500 che hai scaricato dopo aver accettato l'accordo",
    )
    ap.add_argument(
        "--zip",
        type=Path,
        default=None,
        help="per ppm100: zip scaricato a mano, se il download automatico non va",
    )
    args = ap.parse_args()

    out_dir = args.out or Path(f"input_{args.source.replace('-', '_')}")

    if args.source == "ppm100":
        written = fetch_ppm100(args.limit, out_dir, args.zip)
    elif args.source == "aim500":
        if args.aim500_zip is None:
            print(
                "AIM-500 non si scarica da qui: e' su Google Drive dietro un accordo\n"
                "di rilascio che devi leggere e accettare tu.\n\n"
                "  accordo:  https://jizhizili.github.io/files/aim_dataset_agreement/AIM-500_Dataset_Release_Agreement.pdf\n"
                "  download: https://drive.google.com/drive/folders/1IyPiYJUp-KtOoa-Hsm922VU3aCcidjjz\n"
                "  licenza:  MIT\n\n"
                "Poi rilancia con: --source aim500 --aim500-zip <percorso dello zip>",
                file=sys.stderr,
            )
            return 2
        written = fetch_aim500(args.aim500_zip, args.limit, out_dir)
    else:
        written = fetch_dis(args.source, args.limit, out_dir)

    if written == 0:
        return 1

    report_gt_nature(out_dir / "_gt")
    print(f"\nOra: python run_bakeoff.py --input {out_dir} --gt {out_dir / '_gt'}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
