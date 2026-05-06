from __future__ import annotations

import json
import os
import sys
import tempfile
import traceback
import urllib.request
from pathlib import Path
from typing import Any

try:
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")
except AttributeError:
    pass


APPDATA_ROOT = Path(os.environ.get("TRANSLATEBALL_APPDATA_ROOT", Path.home() / ".translateball"))
MODELS_DIR = Path(os.environ.get("TRANSLATEBALL_MODELS_DIR", APPDATA_ROOT / "models"))
CACHE_DIR = APPDATA_ROOT / "cache"
INDEX_URL = "https://raw.githubusercontent.com/argosopentech/argospm-index/main/index.json"
SUPPORTED_LANGUAGES = {
    "zh": "Chinese",
    "en": "English",
}

os.environ.setdefault("ARGOS_PACKAGES_DIR", str(MODELS_DIR))
os.environ.setdefault("ARGOS_DEVICE_TYPE", "cpu")
os.environ.setdefault("ARGOS_INTER_THREADS", "1")
os.environ.setdefault("ARGOS_INTRA_THREADS", "2")
os.environ.setdefault("ARGOS_BATCH_SIZE", "16")
os.environ.setdefault("ARGOS_COMPUTE_TYPE", "int8")

MODELS_DIR.mkdir(parents=True, exist_ok=True)
CACHE_DIR.mkdir(parents=True, exist_ok=True)

DEPENDENCY_ERROR: str | None = None

try:
    from argostranslate import package, translate
except Exception as exc:  # pragma: no cover - exercised in packaged environments.
    package = None  # type: ignore[assignment]
    translate = None  # type: ignore[assignment]
    DEPENDENCY_ERROR = (
        "argostranslate is not available. Install TranslatorSidecar requirements "
        "or include the bundled Python runtime."
    )
    print(f"TranslateBall dependency error: {exc}", file=sys.stderr, flush=True)


def main() -> None:
    for line in sys.stdin:
        if not line.strip():
            continue

        try:
            message = json.loads(line)
            request_id = message.get("id")
            command = message.get("command")
            payload = message.get("payload") or {}
            result = dispatch(command, payload)
            respond(request_id, True, result)
        except SystemExit:
            raise
        except SidecarError as exc:
            respond(
                request_id if "request_id" in locals() else None,
                False,
                None,
                {"code": exc.code, "message": exc.message, "recoverable": exc.recoverable},
            )
        except Exception as exc:
            traceback.print_exc(file=sys.stderr)
            respond(
                request_id if "request_id" in locals() else None,
                False,
                None,
                {"code": "internal_error", "message": str(exc), "recoverable": True},
            )


def dispatch(command: str | None, payload: dict[str, Any]) -> Any:
    match command:
        case "health":
            return {
                "ok": True,
                "dependenciesReady": DEPENDENCY_ERROR is None,
                "dependencyError": DEPENDENCY_ERROR,
            }
        case "listLanguages":
            return list_languages()
        case "installModels":
            require_dependencies()
            pairs = payload.get("pairs") or []
            return install_models(pairs)
        case "translateSegments":
            require_dependencies()
            return translate_segments(payload)
        case "shutdown":
            return {"ok": True}
        case _:
            raise SidecarError("unknown_command", f"Unknown command: {command}", True)


def list_languages() -> dict[str, Any]:
    installed_pairs = installed_pair_codes() if DEPENDENCY_ERROR is None else []
    installed_codes = sorted({code for pair in installed_pairs for code in pair.split("-")})
    languages = [
        {"code": code, "name": SUPPORTED_LANGUAGES.get(code, code)}
        for code in (installed_codes or ["zh", "en"])
    ]
    return {
        "languages": languages,
        "installedPairs": installed_pairs,
        "dependenciesReady": DEPENDENCY_ERROR is None,
        "dependencyError": DEPENDENCY_ERROR,
        "usingBundledPython": os.environ.get("TRANSLATEBALL_USING_BUNDLED_PYTHON") == "1",
    }


def install_models(pairs: list[dict[str, str]]) -> dict[str, Any]:
    index = fetch_package_index()
    requested_pairs = normalize_pairs(pairs)

    for pair_index, (source_lang, target_lang) in enumerate(requested_pairs):
        pair_code = f"{source_lang}-{target_lang}"
        if pair_code in installed_pair_codes():
            emit_event(
                "installProgress",
                {"pair": pair_code, "status": "alreadyInstalled", "progress": 1.0},
            )
            continue

        metadata = find_package(index, source_lang, target_lang)
        if metadata is None:
            raise SidecarError(
                "model_not_found",
                f"No Argos model is available for {source_lang}->{target_lang}.",
                True,
            )

        emit_event(
            "installProgress",
            {
                "pair": pair_code,
                "status": "downloading",
                "progress": 0.0,
                "pairIndex": pair_index,
                "pairCount": len(requested_pairs),
            },
        )
        model_path = download_model(metadata, pair_code)
        emit_event("installProgress", {"pair": pair_code, "status": "installing", "progress": 0.96})
        package.install_from_path(model_path)
        translate.get_installed_languages.cache_clear()
        emit_event("installProgress", {"pair": pair_code, "status": "installed", "progress": 1.0})

    return {
        "installedPairs": installed_pair_codes(),
        "languages": list_languages()["languages"],
    }


def translate_segments(payload: dict[str, Any]) -> dict[str, Any]:
    source_lang = payload.get("sourceLang")
    target_lang = payload.get("targetLang")
    segments = payload.get("segments") or []

    if not source_lang or not target_lang:
        raise SidecarError("invalid_request", "sourceLang and targetLang are required.", True)

    pair_code = f"{source_lang}-{target_lang}"
    if pair_code not in installed_pair_codes():
        raise SidecarError(
            "model_missing",
            f"Model {source_lang}->{target_lang} is not installed.",
            True,
        )

    translation = translate.get_translation_from_codes(source_lang, target_lang)
    if translation is None:
        raise SidecarError(
            "model_missing",
            f"Model {source_lang}->{target_lang} could not be loaded.",
            True,
        )

    translated_segments = []
    for segment in segments:
        segment_id = str(segment.get("id", ""))
        text = str(segment.get("text", ""))
        if text.strip():
            translated_text = translation.translate(text)
        else:
            translated_text = text
        translated_segments.append({"id": segment_id, "text": translated_text})

    return {"segments": translated_segments}


def fetch_package_index() -> list[dict[str, Any]]:
    cache_path = CACHE_DIR / "argospm-index.json"
    try:
        with urllib.request.urlopen(INDEX_URL, timeout=30) as response:
            data = response.read()
        cache_path.write_bytes(data)
    except Exception:
        if not cache_path.exists():
            raise SidecarError(
                "index_download_failed",
                "Could not download the Argos package index.",
                True,
            )
        data = cache_path.read_bytes()

    return json.loads(data.decode("utf-8"))


def find_package(index: list[dict[str, Any]], source_lang: str, target_lang: str) -> dict[str, Any] | None:
    for item in index:
        if item.get("from_code") == source_lang and item.get("to_code") == target_lang:
            return item
    return None


def download_model(metadata: dict[str, Any], pair_code: str) -> Path:
    links = metadata.get("links") or []
    if not links:
        raise SidecarError("model_download_failed", f"Model {pair_code} has no download link.", True)

    destination = CACHE_DIR / f"translate-{pair_code}.argosmodel"
    if destination.exists() and destination.stat().st_size > 0:
        return destination

    last_error: Exception | None = None
    for link in links:
        try:
            download_with_progress(link, destination, pair_code)
            return destination
        except Exception as exc:
            last_error = exc
            if destination.exists():
                destination.unlink()

    raise SidecarError(
        "model_download_failed",
        f"Could not download model {pair_code}: {last_error}",
        True,
    )


def download_with_progress(url: str, destination: Path, pair_code: str) -> None:
    temp_handle, temp_name = tempfile.mkstemp(prefix=f"{pair_code}-", suffix=".argosmodel", dir=CACHE_DIR)
    os.close(temp_handle)
    temp_file = Path(temp_name)
    try:
        request = urllib.request.Request(url, headers={"User-Agent": "TranslateBall/0.1"})
        with urllib.request.urlopen(request, timeout=60) as response:
            total_header = response.headers.get("Content-Length")
            total = int(total_header) if total_header else 0
            downloaded = 0
            with temp_file.open("wb") as stream:
                while True:
                    chunk = response.read(1024 * 512)
                    if not chunk:
                        break
                    stream.write(chunk)
                    downloaded += len(chunk)
                    progress = 0.95 * downloaded / total if total else 0.2
                    emit_event(
                        "installProgress",
                        {
                            "pair": pair_code,
                            "status": "downloading",
                            "progress": min(progress, 0.95),
                            "downloadedBytes": downloaded,
                            "totalBytes": total,
                        },
                    )
        temp_file.replace(destination)
    finally:
        if temp_file.exists():
            temp_file.unlink()


def installed_pair_codes() -> list[str]:
    require_dependencies()
    pairs: list[str] = []
    for installed_package in package.get_installed_packages():
        if getattr(installed_package, "type", "translate") != "translate":
            continue
        source_lang = getattr(installed_package, "from_code", None)
        target_lang = getattr(installed_package, "to_code", None)
        if source_lang and target_lang:
            pairs.append(f"{source_lang}-{target_lang}")
    return sorted(set(pairs))


def normalize_pairs(pairs: list[dict[str, str]]) -> list[tuple[str, str]]:
    normalized: list[tuple[str, str]] = []
    for pair in pairs:
        source_lang = pair.get("sourceLang") or pair.get("from")
        target_lang = pair.get("targetLang") or pair.get("to")
        if not source_lang or not target_lang:
            continue
        normalized.append((source_lang, target_lang))
    return normalized


def require_dependencies() -> None:
    if DEPENDENCY_ERROR is not None:
        raise SidecarError("dependency_missing", DEPENDENCY_ERROR, True)


def respond(request_id: str | None, success: bool, payload: Any = None, error: Any = None) -> None:
    write_json({"type": "response", "id": request_id, "success": success, "payload": payload, "error": error})


def emit_event(event: str, payload: Any) -> None:
    write_json({"type": "event", "event": event, "payload": payload})


def write_json(message: dict[str, Any]) -> None:
    print(json.dumps(message, ensure_ascii=False, separators=(",", ":")), flush=True)


class SidecarError(Exception):
    def __init__(self, code: str, message: str, recoverable: bool):
        super().__init__(message)
        self.code = code
        self.message = message
        self.recoverable = recoverable


if __name__ == "__main__":
    main()
