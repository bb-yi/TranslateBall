# TranslatorSidecar

This directory contains the stdio JSON sidecar used by the WPF host.

Development mode can run with `scripts/setup-sidecar-dev.ps1`, which installs the
lightweight `argos-translate-lt` runtime into `src/TranslatorSidecar/.venv`.
Release builds are expected to place an embedded Python runtime under:

`src/TranslatorSidecar/runtime/python/python.exe`

Model packages are installed into `%LocalAppData%\TranslateBall\models` via the
`ARGOS_PACKAGES_DIR` environment variable.
