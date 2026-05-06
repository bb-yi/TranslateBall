# TranslateBall

Windows-only floating offline translator prototype.

## Stack

- `src/DesktopHost`: WPF `net8.0-windows` shell, WebView2 panel host, tray icon, sidecar process manager.
- `src/PanelApp`: React + TypeScript translation panel.
- `src/TranslatorSidecar`: Python stdio JSON sidecar using local Argos-compatible models.

## Development

Build the full app:

```powershell
dotnet build .\TranslateBall.sln -p:Platform=x64
```

Build only the panel:

```powershell
cd .\src\PanelApp
npm install
npm run build
```

Set up the local sidecar Python environment:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\setup-sidecar-dev.ps1
```

The dev environment installs into `src\TranslatorSidecar\.venv`, which is ignored by git.

## Runtime Data

Translation models are installed at:

```text
<app root>\models
```

In development, that means `src\DesktopHost\bin\Debug\net8.0-windows\models`.
In a published build, that means `publish\TranslateBall\models`.

The first version requests these model pairs:

```text
zh-en
en-zh
```

The UI exposes only Chinese and English, but the sidecar protocol accepts language pairs so later languages can be added without changing the desktop bridge.

## Publishing

Prepare an embedded Python runtime for packaging:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\prepare-embedded-python.ps1
```

Publish the desktop app:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\publish.ps1
```

If Inno Setup is installed, build the installer from:

```text
installer\TranslateBall.iss
```
