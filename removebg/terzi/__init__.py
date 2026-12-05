"""Codice di terze parti incluso nel motore, ridotto alla sola parte che serve per scontornare.

- nobg/      pacchetto `nobg` 0.3.2 (Apache-2.0, LICENSE): la classe BiRefNet di FeyNobg.
             Tolti sam3, comfyui, metrics e auto: il pacchetto intero vuole `datasets`.
- withoutbg/ pacchetto `withoutbg` 1.6.0 (Apache-2.0, LICENSE, NOTICE; pesi DINOv3 sotto
             LICENSE-DINOv3): la pipeline locale OpenWeightsModel. Tolti api, core e cli
             (servizio a pagamento, `requests`): il pacchetto intero vuole opencv-python-headless,
             che va in conflitto con opencv-contrib-python del motore.

I file .py sono copiati senza modifiche dalle ruote di PyPI; cambiano solo gli __init__.py.
"""
