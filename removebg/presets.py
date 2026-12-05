"""I tre preset del menu contestuale: quale modello e quale raffinamento.

Scelte della Fase 0 e 1 (bakeoff/results/STATO.md §1):

- `birefnet_hr_matting` vince su ogni metrica e su ogni foto: e' il modello di `massima`
  (Alta), con la rifinitura `cf`.
- `birefnet_matting` e' `normale` (Media, dal 2026-12-04): circa 3-4 volte piu'
  veloce su CPU, con un bordo un po' meno preciso (AIM-500, bordo-MAE 0,047 contro
  0,036 di `birefnet_hr_matting`).
- `birefnet_lite` e' il piu' leggero fra quelli MIT con qualita' accettabile: e'
  `veloce`.
- `cf` e' una scelta percettiva, non metrica (bordo piu' nitido, bordo-MAE +12%), e
  su foto vere costa da 1,2 a 213 s. Per questo sta solo in `massima`.
- La foreground estimation non e' negoziabile e non e' un'opzione di preset: e' il
  passo che toglie gli aloni.
"""

from __future__ import annotations

from dataclasses import dataclass


@dataclass(frozen=True)
class Preset:
    key: str
    model: str
    refine: str
    label: str


PRESETS: dict[str, Preset] = {
    "veloce": Preset("veloce", "birefnet_lite", "none", "Veloce"),
    "normale": Preset("normale", "birefnet_matting", "none", "Normale"),
    "massima": Preset("massima", "birefnet_hr_matting", "cf", "Massima qualita'"),
}
