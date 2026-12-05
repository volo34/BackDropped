r"""Rigenera le immagini del Setup (Fase 5) dall'icona dell'app.

    python -I installer\immagini\genera_immagini.py

Scrive, accanto a questo script, i PNG che installer\BackDropped.iss usa al posto della
scatola di Inno Setup:

  grande-<L>x<A>.png   WizardImageFile: pagine Benvenuto e Fine (proporzione 164:314)
  piccola-<L>.png      WizardSmallImageFile: angolo in alto a destra delle altre pagine

Fondo trasparente: lo stesso file va bene con il tema chiaro e con quello scuro (Inno mette
dietro il colore del tema), quindi niente immagini scure a parte. Attenzione: BackDropped.iss
passa gli stessi file anche a WizardImageFileDynamicDark e WizardSmallImageFileDynamicDark;
senza quelle direttive, con il tema scuro torna l'immagine di Inno. Piu' misure per schermo
(100%, 150%, 200% e oltre): Inno sceglie quella piu' vicina all'area da riempire.

Fonte: app\BackDropped\Assets\AppIcon.ico, misura 256x256. Serve Pillow. I PNG sono nel
repo: lo script si rilancia solo se cambia l'icona.
"""
from __future__ import annotations

from pathlib import Path

from PIL import Image

QUI = Path(__file__).resolve().parent
ICONA = QUI.parents[1] / "app" / "BackDropped" / "Assets" / "AppIcon.ico"

# Aree di Inno Setup 6.6+ con il carattere predefinito (documentazione di WizardImageFile e
# WizardSmallImageFile): 100%, 150%, 200%.
GRANDI = [(202, 386), (336, 643), (430, 824)]
PICCOLE = [58, 97, 124]


def icona() -> Image.Image:
    ico = Image.open(ICONA)
    ico.size = max(ico.ico.sizes())
    return ico.convert("RGBA")


def main() -> None:
    base = icona()
    for vecchio in list(QUI.glob("grande-*.png")) + list(QUI.glob("piccola-*.png")):
        vecchio.unlink()
    for larghezza, altezza in GRANDI:
        tela = Image.new("RGBA", (larghezza, altezza), (0, 0, 0, 0))
        lato = round(larghezza * 0.62)
        img = base.resize((lato, lato), Image.LANCZOS)
        # Un po' sopra il centro, dove l'occhio si aspetta il marchio.
        tela.alpha_composite(img, ((larghezza - lato) // 2, round(altezza * 0.42 - lato / 2)))
        tela.save(QUI / f"grande-{larghezza}x{altezza}.png", optimize=True)
    for lato in PICCOLE:
        base.resize((lato, lato), Image.LANCZOS).save(QUI / f"piccola-{lato}.png", optimize=True)
    print("Immagini scritte in", QUI)


if __name__ == "__main__":
    main()
