# Avvisi di terze parti / Third-party notices

Il codice di questo progetto è distribuito con licenza GPL-3.0 (vedi [LICENSE](LICENSE); nella
cartella del programma installato: `app\LICENSE.txt`, accanto a questo file, che lì si chiama
`THIRD-PARTY-NOTICES.txt`), con un permesso aggiuntivo (sezione 7) per collegarlo ai componenti
Microsoft elencati qui sotto: vedi [LICENSE-EXCEPTION.md](LICENSE-EXCEPTION.md) (installato come
`app\LICENSE-EXCEPTION.txt`).
L'installer contiene anche componenti di terze parti, ognuno con la propria licenza, elencati
qui sotto. Dove stanno i testi completi delle licenze:

- componenti dell'app con licenza MIT: in fondo a questo file, sezione «Testi delle licenze MIT»;
- Inno Setup (il Setup e il disinstallatore): nella sezione «Setup e disinstallatore»;
- Windows App SDK (proiezioni .NET e bootstrapper) e Windows SDK: ai link indicati nelle tabelle;
- librerie Python: `runtime\cpu\<nome>-<versione>.dist-info\` (file `LICENSE*`, `COPYING*`, `NOTICE*`)
  e, per torch, numpy, numba e opencv, i file di licenza delle librerie che includono;
- Python: `runtime\python\LICENSE.txt` (con le licenze di OpenSSL, libffi, SQLite, zlib, bzip2, xz
  e degli altri componenti di Python).

*This project's code is licensed under GPL-3.0 (`app\LICENSE.txt` in the installed program), with
an additional permission under section 7 for the Microsoft components listed below (see
LICENSE-EXCEPTION.md, installed as `app\LICENSE-EXCEPTION.txt`). The
installer also ships the third-party components listed below, each under its own license. The
MIT license texts of the app components are at the end of this file; Python libraries carry their
license files in `runtime\cpu\*.dist-info\`. The FFmpeg DLL shipped in the OpenCV wheel is removed
(the engine reads and writes still images only). The Windows App Runtime and the Visual C++
Redistributable are not shipped: the setup downloads them from Microsoft when they are missing
(see «Prerequisiti Microsoft» below).*

Le versioni sono quelle della 0.1.0; per le librerie Python fa fede `build/cpu-requirements.lock`.

## App (`app\`)

| Componente | Licenza | Fonte |
|---|---|---|
| .NET 10 runtime (distribuzione self-contained) | MIT; i componenti di terzi del runtime sono elencati nel suo THIRD-PARTY-NOTICES.TXT | https://github.com/dotnet/runtime (avvisi: https://github.com/dotnet/runtime/blob/main/THIRD-PARTY-NOTICES.TXT) |
| Windows App SDK 2.7.0: solo le proiezioni .NET (`Microsoft.WinUI.dll`, `Microsoft.*.Projection.dll`) e il bootstrapper (`Microsoft.WindowsAppRuntime.Bootstrap.dll`, `Microsoft.WindowsAppRuntime.Bootstrap.Net.dll`), che un'app framework-dependent deve avere accanto all'exe. WinUI 3 e il resto del runtime non sono inclusi: vedi «Prerequisiti Microsoft» | Microsoft Software License Terms – Windows App SDK, «Distributable Code» (sezione 3) | https://github.com/microsoft/WindowsAppSDK |
| Proiezioni .NET del Windows SDK (Microsoft.Windows.SDK.NET.dll) | Windows SDK License Terms, codice distribuibile | https://aka.ms/WinSDKLicenseURL |
| C#/WinRT (WinRT.Runtime.dll) | MIT | https://github.com/microsoft/CsWinRT |
| Windows Community Toolkit (CommunityToolkit.WinUI.*, CommunityToolkit.Common) 8.2 | MIT | https://github.com/CommunityToolkit/Windows |
| SharpShell 2.7.2 (estensione del menu, `app\shell\`) | MIT | https://github.com/dwmkerr/sharpshell |
| Fluent UI System Icons (FluentSystemIcons-Regular.ttf) | MIT | https://github.com/microsoft/fluentui-system-icons |

## Python (`runtime\python\`)

| Componente | Licenza | Fonte |
|---|---|---|
| Python 3.13.17 embeddable x64, senza `vcruntime140.dll` e `vcruntime140_1.dll` (Python usa quelle del Visual C++ Redistributable installato in Windows) | PSF License Agreement (Python Software Foundation License 2.0), più le licenze dei componenti inclusi | https://www.python.org/ e https://docs.python.org/3.13/license.html |

## Librerie Python (`runtime\cpu\`)

Licenze come dichiarate nei metadati dei pacchetti (`License-Expression`, `License` o
classificatori).

| Pacchetto | Versione | Licenza |
|---|---|---|
| annotated-doc | 0.0.5 | MIT |
| anyio | 4.14.2 | MIT |
| certifi | 2026.7.22 | MPL-2.0 |
| click | 8.4.2 | BSD-3-Clause |
| colorama | 0.4.6 | BSD-3-Clause |
| einops | 0.8.2 | MIT |
| filelock | 3.29.0 | MIT |
| flatbuffers | 25.12.19 | Apache-2.0 |
| fsspec | 2026.4.0 | BSD-3-Clause |
| h11 | 0.16.0 | MIT |
| hf-xet | 1.5.2 | Apache-2.0 |
| httpcore | 1.0.9 | BSD-3-Clause |
| httpx | 0.28.1 | BSD-3-Clause |
| huggingface-hub | 1.26.0 | Apache-2.0 |
| idna | 3.18 | BSD-3-Clause |
| imageio | 2.37.4 | BSD-2-Clause |
| jinja2 | 3.1.6 | BSD-3-Clause |
| kornia | 0.8.3 | Apache-2.0 |
| kornia-rs | 0.1.14 | Apache-2.0 |
| lazy-loader | 0.5 | BSD-3-Clause |
| llvmlite | 0.48.0 | BSD-2-Clause AND Apache-2.0 WITH LLVM-exception |
| markdown-it-py | 4.2.0 | MIT |
| markupsafe | 3.0.3 | BSD-3-Clause |
| mdurl | 0.1.2 | MIT |
| mpmath | 1.3.0 | BSD-3-Clause |
| networkx | 3.6.1 | BSD-3-Clause |
| numba | 0.66.0 | BSD-2-Clause (più le licenze in `LICENSES.third-party`) |
| numpy | 2.4.4 | BSD-3-Clause AND 0BSD AND MIT AND Zlib AND CC0-1.0 |
| onnxruntime | 1.24.4 | MIT |
| opencv-contrib-python | 5.0.0.93 | Apache-2.0 (più le licenze in `LICENSE-3RD-PARTY.txt`); senza la DLL di FFmpeg della ruota (`opencv_videoio_ffmpeg*.dll`, solo per i video), che non distribuiamo |
| packaging | 26.2 | Apache-2.0 OR BSD-2-Clause |
| piexif | 1.1.3 | MIT |
| pillow | 12.2.0 | MIT-CMU |
| pip | 26.3 | MIT (più le licenze delle librerie incluse) |
| protobuf | 7.35.1 | BSD-3-Clause |
| psutil | 7.2.2 | BSD-3-Clause |
| pygments | 2.20.0 | BSD-2-Clause |
| pymatting | 1.1.15 | MIT |
| pyyaml | 6.0.3 | MIT |
| regex | 2026.7.19 | Apache-2.0 AND CNRI-Python |
| rich | 15.0.0 | MIT |
| safetensors | 0.8.0 | Apache-2.0 |
| scikit-image | 0.26.0 | BSD-3-Clause (e altre licenze per alcuni file, vedi `LICENSE.txt`) |
| scipy | 1.18.0 | BSD-3-Clause (più le licenze delle librerie incluse, vedi `LICENSE.txt`) |
| setuptools | 78.1.0 | MIT |
| shellingham | 1.5.4 | ISC |
| sympy | 1.14.0 | BSD-3-Clause |
| tifffile | 2026.7.31 | BSD-3-Clause |
| timm | 1.0.28 | Apache-2.0 |
| tokenizers | 0.22.2 | Apache-2.0 |
| torch (build per processore) | 2.13.0+cpu | BSD-3-Clause, con componenti Apache-2.0, Apache-2.0 WITH LLVM-exception, BSD-2-Clause, BSL-1.0, MIT |
| torchvision (build per processore) | 0.28.0+cpu | BSD-3-Clause |
| tqdm | 4.70.0 | MPL-2.0 AND MIT |
| transformers | 5.14.1 | Apache-2.0 |
| typer | 0.27.1 | MIT |
| typing-extensions | 4.15.0 | PSF-2.0 |

Le librerie con licenza MPL-2.0 (certifi, tqdm) sono incluse senza modifiche; il loro
codice sorgente è disponibile ai link dei rispettivi progetti su PyPI.

Le ruote di numpy e llvmlite contengono ciascuna una copia della libreria C++ di Microsoft con il
nome cambiato (`numpy.libs\msvcp140-<hash>.dll`, `llvmlite.libs\msvcp140-<hash>.dll`), messa dai
loro autori con delvewheel e caricata per quel nome dalle loro estensioni: fa parte delle ruote
pubblicate su PyPI, distribuite senza modifiche, e resta soggetta alle condizioni del Visual C++
Redistributable indicate nelle licenze delle due ruote.

## Codice di terze parti nel motore (`engine\removebg\terzi\`)

Parti di due pacchetti Python, copiate dalle ruote pubblicate su PyPI e ridotte ai soli file che
servono a scontornare (i pacchetti interi richiederebbero altre librerie); i file `__init__.py`
sono stati riscritti dal progetto. Accanto al codice ci sono i testi delle licenze (`LICENSE`) e,
per withoutbg, il file `NOTICE` e la licenza DINOv3 (`LICENSE-DINOv3`).

| Componente | Licenza | Fonte |
|---|---|---|
| nobg 0.3.2 (classe BiRefNet usata da FeyNobg: `terzi\nobg\`) | Apache-2.0 | https://pypi.org/project/nobg/ |
| withoutbg 1.6.0 (pipeline locale Open Weights: `terzi\withoutbg\`) | Apache-2.0 | https://pypi.org/project/withoutbg/ |

Il file `NOTICE` di withoutbg, riportato com'è:

```
withoutBG Open Model (WBGNet)
Copyright 2026 Imran Kocabiyik

Licensed under the Apache License, Version 2.0.
See https://withoutbg.com/open-model/license

This product includes DINOv3 Materials from Meta Platforms,
licensed under the Meta DINOv3 License:
https://ai.meta.com/resources/models-and-libraries/dinov3-license/

Built with DINOv3

This product includes BiRefNet by ZhengPeng7, licensed under the MIT License:
https://github.com/ZhengPeng7/BiRefNet
```

*Parts of the PyPI packages nobg 0.3.2 and withoutbg 1.6.0 (Apache-2.0) are included in the engine,
reduced to the files needed for background removal, with their LICENSE files and withoutbg's
NOTICE (reproduced above). The `__init__.py` files were rewritten by this project.*

## Setup e disinstallatore (Inno Setup)

Il file di installazione `BackDropped-Setup-X.Y.Z.exe` e il disinstallatore che resta nella
cartella del programma (`unins000.exe`, con `unins000.dat`) sono costruiti con **Inno Setup**
6.7.3 (https://jrsoftware.org/isinfo.php) e ne contengono il codice, senza modifiche, con la
traduzione italiana dei messaggi inclusa in Inno Setup. Licenza: la Inno Setup License qui sotto.

*The setup program and the uninstaller left in the program folder are built with Inno Setup and
contain its code, unmodified, under the Inno Setup License below.*

```
Inno Setup License
==================

Except where otherwise noted, all of the documentation and software included in the Inno
Setup package is copyrighted by Jordan Russell.

Copyright (C) 1997-2026 Jordan Russell. All rights reserved.
Portions Copyright (C) 2000-2026 Martijn Laan. All rights reserved.

This software is provided "as-is," without any express or implied warranty. In no event shall
the author be held liable for any damages arising from the use of this software.

Permission is granted to anyone to use this software for any purpose, including commercial
applications, and to alter and redistribute it, provided that the following conditions are met:

1. All redistributions of source code files must retain all copyright notices that are currently
   in place, and this list of conditions without modification.

2. All redistributions in binary form must retain all occurrences of the above copyright notice
   and web site addresses that are currently in place (for example, in the About boxes).

3. The origin of this software must not be misrepresented; you must not claim that you wrote
   the original software. If you use this software to distribute a product, an acknowledgment
   in the product documentation would be appreciated but is not required.

4. Modified versions in source or binary form must be plainly marked as such, and must not
   be misrepresented as being the original software.


Jordan Russell
jr-2020 AT jrsoftware.org
https://jrsoftware.org/
```

## Prerequisiti Microsoft (non inclusi nell'installer)

Non sono distribuiti dal progetto. Il Setup controlla se ci sono e, solo se mancano, li scarica da
Microsoft (URL con versione e sha256 fissati in `build/windows-app-runtime.json` e
`build/vc-redist.json`) e li installa; restano installati in Windows anche dopo la disinstallazione
di BackDropped, come gli altri componenti di sistema.

- **Windows App Runtime 2.7** (WinUI 3 e il resto del Windows App SDK, pacchetti MSIX per l'utente):
  `WindowsAppRuntimeInstall-x64.exe` di Microsoft. Licenza: Microsoft Software License Terms –
  Windows App SDK (https://github.com/microsoft/WindowsAppSDK).
- **Microsoft Visual C++ Redistributable x64** (14.44 o successivo; serve a Python e alle librerie
  del motore): `vc_redist.x64.exe` di Microsoft, installato per tutto il PC con il permesso di
  amministratore. Licenza: Microsoft Software License Terms del Visual C++ Redistributable
  (https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist).

## Non inclusi nell'installer

Questi componenti non sono distribuiti dal progetto: li scarica l'app su richiesta
dell'utente, dalle fonti originali, con versioni e hash fissati.

- **Pesi dei modelli** (sezione Modelli dell'app): scaricati da Hugging Face alle revisioni
  fissate nel catalogo firmato (`removebg/catalogo.json`). Ogni modello resta soggetto alla
  licenza indicata dal suo autore. I modelli del catalogo di oggi:
  - ZhengPeng7/BiRefNet_HR-matting, ZhengPeng7/BiRefNet-matting, ZhengPeng7/BiRefNet_lite,
    ZhengPeng7/BiRefNet_lite-matting, ZhengPeng7/BiRefNet_dynamic-matting: MIT;
  - egeorcun/lucida (BiRefNet addestrato per grafica): MIT;
  - PramaLLC/BEN2, nella versione base: MIT;
  - feyninc/FeyNobg: Apache-2.0;
  - PramaLLC/BEN3: MIT, più la DINOv3 License di Meta per la parte DINOv3
    (https://ai.meta.com/resources/models-and-libraries/dinov3-license/). **Built with DINOv3.**
  - withoutbg/withoutbg-openweights-onnx (withoutBG Open Weights): Apache-2.0
    (https://withoutbg.com/open-model/license), più la DINOv3 License di Meta per la parte
    DINOv3; contiene anche Depth Anything V2 small (Apache-2.0) e BiRefNet (MIT). Il
    repository include i suoi `LICENSE` e `THIRD_PARTY_NOTICES.md`, scaricati con i pesi.
    **Built with DINOv3.**
- **Supporto scheda video NVIDIA**: torch 2.13.0+cu126 e torchvision 0.28.0+cu126 da
  https://download.pytorch.org/whl/cu126 (`build/gpu-requirements.lock`). Le ruote includono
  le librerie CUDA di NVIDIA, soggette al contratto di licenza di NVIDIA per il CUDA Toolkit
  (https://docs.nvidia.com/cuda/eula/).

## Testi delle licenze MIT / MIT license texts

Testi completi delle licenze dei componenti dell'app con licenza MIT, come li pubblicano i
rispettivi progetti.

### .NET runtime (https://github.com/dotnet/runtime)

```
MIT License

Copyright (c) .NET Foundation and Contributors

All rights reserved.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

### C#/WinRT, WinRT.Runtime.dll (https://github.com/microsoft/CsWinRT)

```
MIT License

Copyright (c) Microsoft Corporation.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

### Windows Community Toolkit e .NET Community Toolkit, CommunityToolkit.* (https://github.com/CommunityToolkit/Windows, https://github.com/CommunityToolkit/dotnet)

```
MIT License

Copyright © .NET Foundation and Contributors

All rights reserved.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

### SharpShell (https://github.com/dwmkerr/sharpshell)

```
MIT License

Copyright (c) 2014 Dave Kerr

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

### Fluent UI System Icons (https://github.com/microsoft/fluentui-system-icons)

```
MIT License

Copyright (c) 2020 Microsoft Corporation

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```
