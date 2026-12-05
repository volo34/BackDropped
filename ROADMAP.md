# Roadmap

Known issues and work left for later.

## Bugs

- **Title bar buttons after a theme change.** If the Windows theme changes while the app is open,
  the minimize, maximize and close buttons keep their old colors. In the light theme they are
  almost invisible.

## Planned

- **Model file checks.** Verify the SHA-256 hash of each model file after download.
- **ONNX exports pinned to a model revision.** Tie each ONNX export to the exact revision of the
  model it was made from.
- **Sturdier build scripts.** Tie the runtime marker to the lock file, and restore environment
  variables when a script ends.
- **Code signing.** Sign the installer; today Windows SmartScreen shows a warning.
- **Python 3.14.** If the engine moves to Python 3.14, review the output name rule for files such
  as `a.` (`FileJob.PythonStem`).
