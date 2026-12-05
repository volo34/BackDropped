"""RemoveBackground: la pipeline di prodotto.

- `registry`  i modelli di segmentazione dietro un'unica `predict()`
- `refine`    trimap, raffinamento della banda, foreground estimation, scrittura PNG
- `metrics`   le metriche del banco di prova (SAD, Grad, bordo-MAE...)
- `presets`   i tre preset del menu contestuale
- `pipeline`  una foto dall'inizio alla fine
- `__main__`  il motore che l'app C# lancia: `python -m removebg`

I primi tre vivevano in `bakeoff/` fino alla Fase 2a; il banco di prova ora li importa
da qui.
"""
