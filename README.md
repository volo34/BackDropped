<p align="center">
  <img src="design/readme/header.png" alt="BackDropped" width="100%">
</p>

<p align="center"><b>Local, offline background removal for Windows</b></p>

> [!NOTE]
> BackDropped started as a tool for my own use, to fill a need I had. It's vibe coded: built with
> the help of an AI coding assistant ([Claude Code](https://claude.com/claude-code)). I tried to make
> it as clean and reliable as I could, but I can't guarantee its polish. Expect some rough edges,
> make sure you know what you're installing, and don't take it too seriously.

The interface is in English and Italian: it follows the language of Windows.

## Why

I liked how easy it is to remove a background in [Canva](https://www.canva.com/), but I wanted
something local: offline, on my own hardware, with no upload. The right-click workflow is inspired
by [File Converter](https://github.com/Tichau/FileConverter), with the same goal of feeling as
native to Windows as possible.

## Features

- **Right-click menu** in File Explorer: **Remove background**, with three quality levels (Low,
  Medium, High). Works on a single photo or on a whole selection.
- **Runs offline.** Your photos never leave your PC: no account, no upload, no subscription.
- **Keeps your photo intact:** 16-bit PNG with transparency, EXIF and color profile preserved.
- **Processing window** with a queue, per-photo cancel and stop.
- **Ten models to choose from**, with a recommended one for each quality level.
- **Optional NVIDIA support** for much faster processing.
- **Settings** that follow the Windows look: light and dark theme, your accent color.

## How it works

1. Right-click one or more photos in File Explorer and choose **Remove background**, then a
   quality level: Low, Medium or High.
2. BackDropped processes them in a queue and saves `<name>_cutout.png` next to each original
   (an existing cutout with the same name is overwritten).
3. Settings let you pick the model used by each quality level, and the processor or the NVIDIA
   graphics card.

Everything runs on your PC. The internet is only used to:

- download each model from [Hugging Face](https://huggingface.co/) the first time you use it, at
  a revision pinned by a signed model catalog (the app checks the catalog's signature before
  using it);
- download the optional NVIDIA support, if you ask for it;
- check this repository for a newer model catalog and a new version of the app (the version
  check can be turned off in Settings).

Under the hood: the app is WinUI 3 (Windows App SDK) on .NET 10, the right-click menu is a File
Explorer shell extension built with [SharpShell](https://github.com/dwmkerr/sharpshell), and the
engine is Python (`removebg/`) with PyTorch, Transformers, ONNX Runtime, OpenCV and PyMatting,
shipped in the installer as an embedded Python. The design notes (in Italian) are in
[`docs/`](docs/).

## Models

| Model | Size | License | Notes |
|---|---|---|---|
| [BiRefNet Lite](https://huggingface.co/ZhengPeng7/BiRefNet_lite) | 178 MB | MIT | Recommended. The fastest. For previews and low-end PCs. Default for **Low**. |
| [BiRefNet Matting](https://huggingface.co/ZhengPeng7/BiRefNet-matting) | 885 MB | MIT | Recommended. Almost as good as BiRefNet HR Matting, faster. Default for **Medium**. |
| [BiRefNet HR Matting](https://huggingface.co/ZhengPeng7/BiRefNet_HR-matting) | 445 MB | MIT | Recommended. The most accurate, the slowest. Default for **High**. |
| [BiRefNet Lite Matting](https://huggingface.co/ZhengPeng7/BiRefNet_lite-matting) | 89 MB | MIT | Fast, soft alpha. |
| [BiRefNet Dynamic Matting](https://huggingface.co/ZhengPeng7/BiRefNet_dynamic-matting) | 444 MB | MIT | More accurate than BiRefNet Matting, slower. |
| [Lucida](https://huggingface.co/egeorcun/lucida) | 885 MB | MIT | Graphics, logos and stickers. |
| [FeyNobg](https://huggingface.co/feyninc/FeyNobg) | 1,051 MB | Apache-2.0 | Objects. |
| [BEN3](https://huggingface.co/PramaLLC/BEN3) | 465 MB | MIT, DINOv3 License | Objects with thin parts. Built with DINOv3. |
| [withoutBG](https://huggingface.co/withoutbg/withoutbg-openweights-onnx) | 1,496 MB | Apache-2.0, DINOv3 License | Objects. Processor only. Built with DINOv3. |
| [BEN2](https://huggingface.co/PramaLLC/BEN2) | 1,135 MB | MIT | Full-resolution edges. |

Sizes are download sizes. On **High**, BackDropped also refines the edges (hair, fur) with
closed-form alpha matting ([PyMatting](https://github.com/pymatting/pymatting)): better results,
noticeably slower on large photos.

## Requirements

- Windows 10 (version 1809 or later) or Windows 11, 64-bit (x64).
- Disk space for the models you use (89 MB to 1.5 GB each).
- Optional: an NVIDIA graphics card. The NVIDIA support (about 2.5 GB) is not in the installer:
  the app offers to download it at first start, or later from Settings.
- Two Microsoft components, the Windows App Runtime and the Visual C++ Redistributable. They are
  not bundled: if they are missing, the setup downloads them from Microsoft and installs them.

## Tested on

- Processor only: a laptop with an Intel Core i7 (10th gen), 32 GB RAM, Windows 11.
- NVIDIA graphics card: a desktop with an NVIDIA GeForce RTX 2070 8 GB, Windows 10.

## Install

1. Download `BackDropped-Setup-0.1.0.exe` from [Releases](../../releases).
2. Run it. Windows SmartScreen will warn you because the installer is not code-signed: click
   **More info → Run anyway**.
3. The setup installs for your user only, no administrator needed. The one exception is the
   Visual C++ Redistributable: if it is missing, Windows asks for administrator permission to
   install it.

A new version installs over the old one, keeping settings, models and NVIDIA support.

## Screenshots

<p align="center">
  <img src="design/readme/menu.png" alt="Right-click menu in File Explorer" width="720"><br>
  <sub>Right-click menu</sub>
</p>

<p align="center">
  <img src="design/readme/queue.png" alt="Processing queue" width="720"><br>
  <sub>Processing queue</sub>
</p>

<p align="center">
  <img src="design/readme/settings-light.png" alt="Settings, light theme" width="49%">
  <img src="design/readme/settings-dark.png" alt="Settings, dark theme" width="49%"><br>
  <sub>Settings (light and dark theme)</sub>
</p>

## Building from source

You need Windows x64 and the .NET 10 SDK. Build the app (with the right-click menu extension) and
run the tests:

```powershell
dotnet build app/BackDropped/BackDropped.csproj -c Release -p:Platform=x64
dotnet test app/BackDropped.Core.Tests/BackDropped.Core.Tests.csproj -c Release
dotnet test app/BackDropped.ShellExtension.Tests/BackDropped.ShellExtension.Tests.csproj -c Release
```

The Core tests use a fake engine written in Python (standard library only): set
`REMOVEBG_TEST_PYTHON` to the path of a Python 3.13 interpreter.

To build the installer: prepare the runtime (embedded Python and the CPU libraries, pinned by hash
in `build/cpu-requirements.lock`), install Inno Setup, then build the setup:

```powershell
.\build\prepara-runtime.ps1
.\build\installa-inno-setup.ps1
.\build\costruisci-setup.ps1 -Versione 0.1.0
```

The setup ends up in `build\out\setup\`. The same steps run in CI
([`.github/workflows/ci.yml`](.github/workflows/ci.yml)), and pushing a `vX.Y.Z` tag builds a draft
release ([`release.yml`](.github/workflows/release.yml)). More details (in Italian) in
[`docs/FASE-5-INSTALLER.md`](docs/FASE-5-INSTALLER.md).

## License

[GPL-3.0](LICENSE), with an additional permission (section 7) to link BackDropped with Microsoft
components such as the Windows App SDK and the Visual C++ Runtime: see
[LICENSE-EXCEPTION.md](LICENSE-EXCEPTION.md).

The models are not part of BackDropped: each one has its own license (see the table above). All
third-party components shipped in the installer, and their licenses, are listed in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

Known issues and planned work: [ROADMAP.md](ROADMAP.md).

## Credits

Models:
[BiRefNet](https://github.com/ZhengPeng7/BiRefNet) ·
[BEN2 and BEN3](https://huggingface.co/PramaLLC) ·
[withoutBG](https://withoutbg.com/) ·
[FeyNobg](https://huggingface.co/feyninc/FeyNobg) and [nobg](https://pypi.org/project/nobg/) ·
[Lucida](https://huggingface.co/egeorcun/lucida) ·
[DINOv3](https://github.com/facebookresearch/dinov3)

Libraries and tools:
[PyMatting](https://github.com/pymatting/pymatting) ·
[Hugging Face](https://huggingface.co/) ·
[PyTorch](https://pytorch.org/) ·
[ONNX Runtime](https://onnxruntime.ai/) ·
[OpenCV](https://opencv.org/) ·
[WinUI 3 / Windows App SDK](https://github.com/microsoft/WindowsAppSDK) ·
[Windows Community Toolkit](https://github.com/CommunityToolkit/Windows) ·
[Fluent UI System Icons](https://github.com/microsoft/fluentui-system-icons) ·
[SharpShell](https://github.com/dwmkerr/sharpshell) ·
[Inno Setup](https://jrsoftware.org/isinfo.php)

Inspiration: [Canva](https://www.canva.com/) and [File Converter](https://github.com/Tichau/FileConverter).

Written with [Claude Code](https://claude.com/claude-code).

Made by [volo34](https://github.com/volo34).
