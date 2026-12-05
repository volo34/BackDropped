# Changelog

All notable changes, one section per version (format inspired by
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), [semantic](https://semver.org/)
versions). The release build (`.github/workflows/release.yml`) takes the release notes from the
`## [X.Y.Z]` section of this file: a version without a section is not published.

## [0.1.0] - 2026-12-05

First public version.

### Added
- Windows 10 and 11 app that removes the background from photos offline (after installation
  and model download): 16-bit PNG with transparency, EXIF and color profile preserved, saved
  next to the original with the `_cutout` suffix.
- **Remove background** entry in the File Explorer right-click menu, with Low, Medium and High
  quality.
- Processing window with the photo queue, per-photo cancel and stop.
- Interface, engine messages, model descriptions and installer in English and Italian: Italian
  if Windows is in Italian, English otherwise. To try the other language, set the
  `BACKDROPPED_LANG` environment variable (`it` or `en`).
- Settings: the model for each quality (defaults: BiRefNet Lite for Low, BiRefNet Matting for
  Medium, BiRefNet HR Matting for High), edge refinement, graphics card or processor.
- Models: a signed catalog of 10 models with pinned revisions, the three defaults marked
  **Recommended**; download, check and removal from Settings.
- Per-user installer (`BackDropped-Setup-X.Y.Z.exe`, no administrator needed except for the
  Microsoft components, see below) that follows the Windows light or dark theme, with Python and
  the processor libraries included. Optional NVIDIA graphics card support (about 2.5 GB),
  downloaded by the app at first start or later from Settings. A new version installs over the
  old one, keeping settings, models and NVIDIA support.
- Microsoft components as prerequisites, not bundled: if missing, the setup downloads them from
  Microsoft and installs them (Windows App Runtime 2.7 for the user, Visual C++ Redistributable
  for the whole PC, which asks for administrator permission). An internet connection is needed
  only in that case. If the runtime is missing at startup, the app offers to install it and
  repairs it by itself, with the same SHA-256 check as the setup.
- GPL-3.0 license with an additional permission (section 7) to link BackDropped with Microsoft
  components (Windows App SDK and Runtime, Visual C++ Runtime, system libraries):
  `LICENSE-EXCEPTION.md`, installed next to `LICENSE.txt`.
