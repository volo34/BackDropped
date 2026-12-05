Ripetibilita' della misura, verificata su due giri identici sulla stessa macchina
=================================================================================

Due esecuzioni consecutive del pacchetto su PC B (RTX 2070, CUDA fp16),
stesso codice, stesse foto, stessi pesi. 144 record confrontati su out_final e 18
su out_bigres.

  QUALITA'   differenza massima 0.000000 su bordo-MAE E su Grad
             -> bit-identica, completamente deterministica

  TEMPI      rapporto giro2/giro1 per singolo record:
             out_final   min 0.53x   max 1.25x   media 0.97x
             out_bigres  min 0.98x   max 1.05x   media 1.03x

Due conseguenze pratiche.

La qualita' e' deterministica, quindi una classifica di modelli non va ripetuta:
un solo giro basta, e differenze anche piccole fra modelli sono reali e non rumore.

I tempi NO. Su una singola foto la misura puo' sbagliare del 47%, presumibilmente
per clock della GPU, cache e contesa con altri processi. Quindi:
  - i tempi vanno letti come medie su piu' foto, mai come valore singolo
  - una differenza di tempo sotto il 25% fra due configurazioni non e' conclusiva
  - out_bigres e' molto piu' stabile (+-5%): le foto grandi durano abbastanza da
    ammortizzare il rumore, mentre su un'inferenza da 0.4s il rumore domina

Le conclusioni tratte finora restano valide perche' i divari in gioco sono grossi
(87x fra CPU e GPU, 1.7x fra birefnet_hr_matting e birefnet_matting su 8 foto), ma
questo file esiste per non citare mai piu' un tempo singolo come se fosse un fatto.
