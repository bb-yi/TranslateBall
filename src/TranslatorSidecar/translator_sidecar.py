from __future__ import annotations

import json
import hashlib
import html
import os
import re
import time
import sys
import tempfile
import traceback
import urllib.error
import urllib.parse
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
MICROSOFT_TRANSLATOR_PAGE = "https://www.bing.com/translator"
MICROSOFT_TRANSLATE_URL = "https://www.bing.com/ttranslatev3"

os.environ.setdefault("ARGOS_PACKAGES_DIR", str(MODELS_DIR))
os.environ.setdefault("ARGOS_DEVICE_TYPE", "cpu")
os.environ.setdefault("ARGOS_INTER_THREADS", "1")
os.environ.setdefault("ARGOS_INTRA_THREADS", "2")
os.environ.setdefault("ARGOS_BATCH_SIZE", "16")
os.environ.setdefault("ARGOS_COMPUTE_TYPE", "int8")

MODELS_DIR.mkdir(parents=True, exist_ok=True)
CACHE_DIR.mkdir(parents=True, exist_ok=True)

DEPENDENCY_ERROR: str | None = None
MICROSOFT_WEB_STATE: dict[str, Any] | None = None
INSTALLED_PAIR_CODES_CACHE: list[str] | None = None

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
            return translate_segments(payload)
        case "testProvider":
            return test_provider(payload)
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
        clear_installed_pair_codes_cache()
        emit_event("installProgress", {"pair": pair_code, "status": "installed", "progress": 1.0})

    return {
        "installedPairs": installed_pair_codes(),
        "languages": list_languages()["languages"],
    }


def translate_segments(payload: dict[str, Any]) -> dict[str, Any]:
    source_lang = payload.get("sourceLang")
    target_lang = payload.get("targetLang")
    segments = payload.get("segments") or []
    mode = normalize_translation_mode(payload.get("translationMode"))
    online_provider = normalize_online_provider(payload.get("onlineProvider"))
    provider_configs = payload.get("providerConfigs") or {}

    if not source_lang or not target_lang:
        raise SidecarError("invalid_request", "sourceLang and targetLang are required.", True)

    if mode != "offline":
        try:
            return translate_online_segments(
                online_provider,
                source_lang,
                target_lang,
                segments,
                provider_configs.get(online_provider) or {},
            )
        except SidecarError as exc:
            fallback_reason = exc.message

            try:
                result = translate_argos_segments(source_lang, target_lang, segments)
                result["provider"] = provider_metadata(
                    "argos",
                    fallback_used=True,
                    fallback_reason=fallback_reason,
                )
                return result
            except SidecarError:
                raise exc

    return translate_argos_segments(source_lang, target_lang, segments)


def test_provider(payload: dict[str, Any]) -> dict[str, Any]:
    provider = normalize_online_provider(payload.get("onlineProvider") or payload.get("provider"))
    provider_configs = payload.get("providerConfigs") or {}
    result = translate_online_segments(
        provider,
        "zh",
        "en",
        [{"id": "test", "text": "你好"}],
        provider_configs.get(provider) or {},
    )
    translated_text = result["segments"][0]["text"] if result.get("segments") else ""
    if not translated_text.strip():
        raise SidecarError("provider_response_invalid", "The provider returned an empty test translation.", True)

    return {
        "ok": True,
        "provider": result["provider"],
        "sample": translated_text,
    }


def translate_argos_segments(source_lang: str, target_lang: str, segments: list[dict[str, Any]]) -> dict[str, Any]:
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

    return {
        "segments": translated_segments,
        "provider": provider_metadata("argos"),
    }


def translate_online_segments(
    provider: str,
    source_lang: str,
    target_lang: str,
    segments: list[dict[str, Any]],
    config: dict[str, Any],
) -> dict[str, Any]:
    if provider == "google":
        translated_segments = translate_google_segments(source_lang, target_lang, segments, config)
    elif provider == "microsoft":
        translated_segments = translate_microsoft_segments(source_lang, target_lang, segments, config)
    else:
        translated_segments = translate_baidu_segments(source_lang, target_lang, segments, config)

    return {
        "segments": translated_segments,
        "provider": provider_metadata(provider),
    }


def translate_google_segments(
    source_lang: str,
    target_lang: str,
    segments: list[dict[str, Any]],
    config: dict[str, Any],
) -> list[dict[str, str]]:
    texts = [str(segment.get("text", "")) for segment in segments]
    translated_texts = [""] * len(texts)
    non_empty = [(index, text) for index, text in enumerate(texts) if text.strip()]
    for index, text in non_empty:
        params = urllib.parse.urlencode(
            {
                "client": "gtx",
                "sl": source_lang,
                "tl": target_lang,
                "dt": "t",
                "q": text,
            }
        )
        response = get_json(
            f"https://translate.googleapis.com/translate_a/single?{params}",
            "google",
        )
        translated_texts[index] = parse_google_web_translation(response)

    return [
        {"id": str(segment.get("id", "")), "text": translated_texts[index] if text.strip() else text}
        for index, (segment, text) in enumerate(zip(segments, texts))
    ]


def parse_google_web_translation(response: Any) -> str:
    if not isinstance(response, list) or not response:
        raise SidecarError("provider_response_invalid", "Google web returned an invalid translation response.", True)

    sentence_parts = response[0]
    if not isinstance(sentence_parts, list):
        raise SidecarError("provider_response_invalid", "Google web returned an invalid translation response.", True)

    translated = "".join(
        str(part[0])
        for part in sentence_parts
        if isinstance(part, list) and part and part[0] is not None
    )
    translated = html.unescape(translated).strip()
    if not translated:
        raise SidecarError("provider_response_invalid", "Google web returned an empty translation response.", True)

    return translated


def translate_microsoft_segments(
    source_lang: str,
    target_lang: str,
    segments: list[dict[str, Any]],
    config: dict[str, Any],
) -> list[dict[str, str]]:
    texts = [str(segment.get("text", "")) for segment in segments]
    translated_texts = [""] * len(texts)
    non_empty = [(index, text) for index, text in enumerate(texts) if text.strip()]
    for index, text in non_empty:
        translated_texts[index] = request_microsoft_web_translation(source_lang, target_lang, text, refresh=False)

    return [
        {"id": str(segment.get("id", "")), "text": translated_texts[index] if text.strip() else text}
        for index, (segment, text) in enumerate(zip(segments, texts))
    ]


def request_microsoft_web_translation(source_lang: str, target_lang: str, text: str, *, refresh: bool) -> str:
    try:
        state = get_microsoft_web_state(refresh=refresh)
        body = urllib.parse.urlencode(
            {
                "fromLang": microsoft_language_code(source_lang),
                "to": microsoft_language_code(target_lang),
                "text": text,
                "token": state["token"],
                "key": str(state["key"]),
            }
        ).encode("utf-8")
        url = f"{MICROSOFT_TRANSLATE_URL}?isVertical=1&IG={urllib.parse.quote(str(state['ig']))}&IID=translator.5028.1"
        response = post_form(url, body, "microsoft")
        translated = parse_microsoft_web_translation(response)
        if not translated:
            raise SidecarError("provider_response_invalid", "Microsoft web returned an empty translation response.", True)
        return translated
    except SidecarError as exc:
        if not refresh and exc.code in {"provider_request_failed", "provider_response_invalid"}:
            return request_microsoft_web_translation(source_lang, target_lang, text, refresh=True)
        raise


def get_microsoft_web_state(*, refresh: bool = False) -> dict[str, Any]:
    global MICROSOFT_WEB_STATE
    now = time.time()
    if not refresh and MICROSOFT_WEB_STATE and MICROSOFT_WEB_STATE.get("expiresAt", 0) > now:
        return MICROSOFT_WEB_STATE

    request = urllib.request.Request(
        MICROSOFT_TRANSLATOR_PAGE,
        headers={"User-Agent": "Mozilla/5.0 TranslateBall/0.1"},
        method="GET",
    )
    try:
        with urllib.request.urlopen(request, timeout=20) as response:
            page = response.read().decode("utf-8", "ignore")
    except urllib.error.HTTPError as exc:
        raise SidecarError("provider_request_failed", f"microsoft returned HTTP {exc.code}.", True) from exc
    except urllib.error.URLError as exc:
        raise SidecarError("provider_request_failed", f"microsoft request failed: {exc.reason}", True) from exc

    state = parse_microsoft_web_state(page)
    interval_ms = int(state.get("intervalMs") or 3600000)
    state["expiresAt"] = now + max(60, (interval_ms / 1000) - 30)
    MICROSOFT_WEB_STATE = state
    return state


def parse_microsoft_web_state(page: str) -> dict[str, Any]:
    ig_match = re.search(r'IG:"([^"]+)"', page)
    token_match = re.search(r"params_AbusePreventionHelper\s*=\s*\[\s*([0-9]+)\s*,\s*\"([^\"]+)\"\s*,\s*([0-9]+)", page)
    if not ig_match or not token_match:
        raise SidecarError("provider_response_invalid", "Microsoft web token could not be found.", True)

    return {
        "ig": ig_match.group(1),
        "key": token_match.group(1),
        "token": token_match.group(2),
        "intervalMs": int(token_match.group(3)),
    }


def parse_microsoft_web_translation(response: Any) -> str:
    if isinstance(response, list) and response:
        first = response[0]
        if isinstance(first, dict):
            text = first.get("translations", [{}])[0].get("text") if isinstance(first.get("translations"), list) else None
            if text is None:
                text = first.get("text")
            return html.unescape(str(text or "")).strip()
    if isinstance(response, dict):
        translations = response.get("translations")
        if isinstance(translations, list) and translations:
            return html.unescape(str(translations[0].get("text") or "")).strip()
        return html.unescape(str(response.get("text") or "")).strip()

    raise SidecarError("provider_response_invalid", "Microsoft web returned an invalid translation response.", True)


def microsoft_language_code(language: str) -> str:
    return "zh-Hans" if language == "zh" else "en"


def translate_baidu_segments(
    source_lang: str,
    target_lang: str,
    segments: list[dict[str, Any]],
    config: dict[str, Any],
) -> list[dict[str, str]]:
    app_id = str(config.get("appId") or "").strip()
    secret = str(config.get("secret") or "").strip()
    if not app_id or not secret:
        raise SidecarError("provider_not_configured", "Baidu translation is not configured.", True)

    translated_segments: list[dict[str, str]] = []
    for segment in segments:
        segment_id = str(segment.get("id", ""))
        text = str(segment.get("text", ""))
        if not text.strip():
            translated_segments.append({"id": segment_id, "text": text})
            continue

        salt = str(int(time.time() * 1000))
        sign = hashlib.md5(f"{app_id}{text}{salt}{secret}".encode("utf-8")).hexdigest()
        body = urllib.parse.urlencode(
            {
                "q": text,
                "from": source_lang,
                "to": target_lang,
                "appid": app_id,
                "salt": salt,
                "sign": sign,
            }
        ).encode("utf-8")
        response = post_form("https://fanyi-api.baidu.com/api/trans/vip/translate", body, "baidu")
        if "error_code" in response:
            message = response.get("error_msg") or f"Baidu translation failed: {response.get('error_code')}"
            raise SidecarError("provider_request_failed", str(message), True)

        results = response.get("trans_result") or []
        if not results:
            raise SidecarError("provider_response_invalid", "Baidu returned an empty translation response.", True)
        translated_segments.append({"id": segment_id, "text": str(results[0].get("dst", ""))})

    return translated_segments


def post_json(url: str, payload: dict[str, Any], provider: str) -> dict[str, Any]:
    data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
    request = urllib.request.Request(
        url,
        data=data,
        headers={
            "Content-Type": "application/json; charset=utf-8",
            "User-Agent": "TranslateBall/0.1",
        },
        method="POST",
    )
    return read_json_response(request, provider)


def post_form(url: str, body: bytes, provider: str) -> dict[str, Any]:
    request = urllib.request.Request(
        url,
        data=body,
        headers={
            "Content-Type": "application/x-www-form-urlencoded; charset=utf-8",
            "User-Agent": "TranslateBall/0.1",
        },
        method="POST",
    )
    return read_json_response(request, provider)


def get_json(url: str, provider: str) -> Any:
    request = urllib.request.Request(
        url,
        headers={
            "User-Agent": "TranslateBall/0.1",
        },
        method="GET",
    )
    return read_json_response(request, provider)


def read_json_response(request: urllib.request.Request, provider: str) -> Any:
    try:
        with urllib.request.urlopen(request, timeout=20) as response:
            data = response.read()
    except urllib.error.HTTPError as exc:
        raise SidecarError("provider_request_failed", f"{provider} returned HTTP {exc.code}.", True) from exc
    except urllib.error.URLError as exc:
        raise SidecarError("provider_request_failed", f"{provider} request failed: {exc.reason}", True) from exc

    try:
        return json.loads(data.decode("utf-8"))
    except json.JSONDecodeError as exc:
        raise SidecarError("provider_response_invalid", f"{provider} returned invalid JSON.", True) from exc


def provider_metadata(
    provider: str,
    *,
    fallback_used: bool = False,
    fallback_reason: str | None = None,
) -> dict[str, Any]:
    labels = {
        "argos": "Argos 离线",
        "baidu": "百度在线",
        "google": "Google 网页",
        "microsoft": "Microsoft 网页",
    }
    return {
        "id": provider,
        "label": labels.get(provider, provider),
        "kind": "offline" if provider == "argos" else "online",
        "fallbackUsed": fallback_used,
        "fallbackReason": fallback_reason,
    }


def normalize_translation_mode(mode: Any) -> str:
    value = str(mode or "auto").lower()
    return value if value in {"auto", "online", "offline"} else "auto"


def normalize_online_provider(provider: Any) -> str:
    value = str(provider or "baidu").lower()
    return value if value in {"baidu", "google", "microsoft"} else "baidu"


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
    global INSTALLED_PAIR_CODES_CACHE
    require_dependencies()
    if INSTALLED_PAIR_CODES_CACHE is not None:
        return INSTALLED_PAIR_CODES_CACHE

    pairs: list[str] = []
    for installed_package in package.get_installed_packages():
        if getattr(installed_package, "type", "translate") != "translate":
            continue
        source_lang = getattr(installed_package, "from_code", None)
        target_lang = getattr(installed_package, "to_code", None)
        if source_lang and target_lang:
            pairs.append(f"{source_lang}-{target_lang}")
    INSTALLED_PAIR_CODES_CACHE = sorted(set(pairs))
    return INSTALLED_PAIR_CODES_CACHE


def clear_installed_pair_codes_cache() -> None:
    global INSTALLED_PAIR_CODES_CACHE
    INSTALLED_PAIR_CODES_CACHE = None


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
