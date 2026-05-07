import hashlib
import json
import unittest
import urllib.parse
from unittest.mock import patch

import translator_sidecar as sidecar


class FakeHttpResponse:
    def __init__(self, payload):
        self.payload = payload

    def __enter__(self):
        return self

    def __exit__(self, exc_type, exc, tb):
        return False

    def read(self):
        return json.dumps(self.payload).encode("utf-8")


class FakeTextResponse:
    def __init__(self, text):
        self.text = text

    def __enter__(self):
        return self

    def __exit__(self, exc_type, exc, tb):
        return False

    def read(self):
        return self.text.encode("utf-8")


class ProviderTests(unittest.TestCase):
    def setUp(self):
        sidecar.MICROSOFT_WEB_STATE = None

    def test_google_web_request_and_response(self):
        captured = {}

        def fake_urlopen(request, timeout):
            captured["url"] = request.full_url
            return FakeHttpResponse([[["Hello", "sample", None, None], [" world", "text", None, None]]])

        with patch("urllib.request.urlopen", fake_urlopen):
            result = sidecar.translate_segments(
                {
                    "sourceLang": "zh",
                    "targetLang": "en",
                    "segments": [
                        {"id": "a", "text": "sample text"},
                        {"id": "b", "text": " "},
                    ],
                    "translationMode": "online",
                    "onlineProvider": "google",
                    "providerConfigs": {"google": {}},
                }
            )

        query = urllib.parse.parse_qs(urllib.parse.urlparse(captured["url"]).query)
        self.assertEqual(query["client"], ["gtx"])
        self.assertEqual(query["sl"], ["zh"])
        self.assertEqual(query["tl"], ["en"])
        self.assertEqual(query["dt"], ["t"])
        self.assertEqual(query["q"], ["sample text"])
        self.assertEqual(result["segments"][0]["text"], "Hello world")
        self.assertEqual(result["segments"][1]["text"], " ")
        self.assertEqual(result["provider"]["id"], "google")

    def test_baidu_sign_and_response(self):
        captured = {}

        def fake_urlopen(request, timeout):
            body = urllib.parse.parse_qs(request.data.decode("utf-8"))
            captured.update({key: values[0] for key, values in body.items()})
            return FakeHttpResponse({"trans_result": [{"dst": "Hello"}]})

        with patch("time.time", return_value=123.456), patch("urllib.request.urlopen", fake_urlopen):
            result = sidecar.translate_segments(
                {
                    "sourceLang": "zh",
                    "targetLang": "en",
                    "segments": [{"id": "a", "text": "sample"}],
                    "translationMode": "online",
                    "onlineProvider": "baidu",
                    "providerConfigs": {"baidu": {"appId": "app", "secret": "secret"}},
                }
            )

        expected_sign = hashlib.md5("appsample123456secret".encode("utf-8")).hexdigest()
        self.assertEqual(captured["appid"], "app")
        self.assertEqual(captured["salt"], "123456")
        self.assertEqual(captured["sign"], expected_sign)
        self.assertEqual(result["segments"][0]["text"], "Hello")
        self.assertEqual(result["provider"]["id"], "baidu")

    def test_auto_falls_back_to_argos_when_online_unconfigured(self):
        def fake_argos(source_lang, target_lang, segments):
            return {
                "segments": [{"id": segment["id"], "text": "offline"} for segment in segments],
                "provider": sidecar.provider_metadata("argos"),
            }

        with patch.object(sidecar, "translate_argos_segments", fake_argos):
            result = sidecar.translate_segments(
                {
                    "sourceLang": "zh",
                    "targetLang": "en",
                    "segments": [{"id": "a", "text": "sample"}],
                    "translationMode": "auto",
                    "onlineProvider": "baidu",
                    "providerConfigs": {},
                }
            )

        self.assertEqual(result["segments"][0]["text"], "offline")
        self.assertEqual(result["provider"]["id"], "argos")
        self.assertTrue(result["provider"]["fallbackUsed"])
        self.assertIn("not configured", result["provider"]["fallbackReason"])

    def test_online_mode_also_falls_back_to_argos_when_provider_fails(self):
        def fake_urlopen(request, timeout):
            return FakeHttpResponse({})

        def fake_argos(source_lang, target_lang, segments):
            return {
                "segments": [{"id": segment["id"], "text": "offline"} for segment in segments],
                "provider": sidecar.provider_metadata("argos"),
            }

        with patch("urllib.request.urlopen", fake_urlopen), patch.object(sidecar, "translate_argos_segments", fake_argos):
            result = sidecar.translate_segments(
                {
                    "sourceLang": "zh",
                    "targetLang": "en",
                    "segments": [{"id": "a", "text": "sample"}],
                    "translationMode": "online",
                    "onlineProvider": "google",
                    "providerConfigs": {"google": {}},
                }
            )

        self.assertEqual(result["segments"][0]["text"], "offline")
        self.assertEqual(result["provider"]["id"], "argos")
        self.assertTrue(result["provider"]["fallbackUsed"])

    def test_google_web_empty_response_falls_back_to_argos(self):
        def fake_urlopen(request, timeout):
            return FakeHttpResponse([[["", "sample", None, None]]])

        def fake_argos(source_lang, target_lang, segments):
            return {
                "segments": [{"id": segment["id"], "text": "offline"} for segment in segments],
                "provider": sidecar.provider_metadata("argos"),
            }

        with patch("urllib.request.urlopen", fake_urlopen), patch.object(sidecar, "translate_argos_segments", fake_argos):
            result = sidecar.translate_segments(
                {
                    "sourceLang": "zh",
                    "targetLang": "en",
                    "segments": [{"id": "a", "text": "sample"}],
                    "translationMode": "online",
                    "onlineProvider": "google",
                    "providerConfigs": {"google": {}},
                }
            )

        self.assertEqual(result["segments"][0]["text"], "offline")
        self.assertEqual(result["provider"]["id"], "argos")
        self.assertTrue(result["provider"]["fallbackUsed"])
        self.assertIn("empty", result["provider"]["fallbackReason"])

    def test_test_provider_uses_online_provider_without_fallback(self):
        def fake_online(provider, source_lang, target_lang, segments, config):
            self.assertEqual(provider, "baidu")
            self.assertEqual(source_lang, "zh")
            self.assertEqual(target_lang, "en")
            self.assertEqual(config["appId"], "app")
            return {
                "segments": [{"id": "test", "text": "Hello"}],
                "provider": sidecar.provider_metadata(provider),
            }

        with patch.object(sidecar, "translate_online_segments", fake_online):
            result = sidecar.test_provider(
                {
                    "onlineProvider": "baidu",
                    "providerConfigs": {"baidu": {"appId": "app", "secret": "secret"}},
                }
            )

        self.assertTrue(result["ok"])
        self.assertEqual(result["sample"], "Hello")
        self.assertEqual(result["provider"]["id"], "baidu")

    def test_test_provider_does_not_require_google_key(self):
        def fake_urlopen(request, timeout):
            return FakeHttpResponse([[["Hello", "sample", None, None]]])

        with patch("urllib.request.urlopen", fake_urlopen):
            result = sidecar.test_provider(
                {
                    "onlineProvider": "google",
                    "providerConfigs": {"google": {}},
                }
            )

        self.assertTrue(result["ok"])
        self.assertEqual(result["sample"], "Hello")
        self.assertEqual(result["provider"]["id"], "google")

    def test_microsoft_web_state_parses_bing_tokens(self):
        page = 'x IG:"ABC123" y params_AbusePreventionHelper = [1778141020436,"tok-value",3600000];'
        state = sidecar.parse_microsoft_web_state(page)
        self.assertEqual(state["ig"], "ABC123")
        self.assertEqual(state["key"], "1778141020436")
        self.assertEqual(state["token"], "tok-value")
        self.assertEqual(state["intervalMs"], 3600000)

    def test_microsoft_web_request_and_response(self):
        captured = {}
        page = 'IG:"IGVALUE"; var params_AbusePreventionHelper = [12345,"TOKEN",3600000];'

        def fake_urlopen(request, timeout):
            if "bing.com/translator" in request.full_url:
                return FakeTextResponse(page)

            captured["url"] = request.full_url
            captured["body"] = urllib.parse.parse_qs(request.data.decode("utf-8"))
            return FakeHttpResponse([{"translations": [{"text": "Hello"}]}])

        with patch("urllib.request.urlopen", fake_urlopen):
            result = sidecar.translate_segments(
                {
                    "sourceLang": "zh",
                    "targetLang": "en",
                    "segments": [{"id": "a", "text": "sample"}],
                    "translationMode": "online",
                    "onlineProvider": "microsoft",
                    "providerConfigs": {"microsoft": {}},
                }
            )

        self.assertIn("ttranslatev3", captured["url"])
        self.assertIn("IG=IGVALUE", captured["url"])
        self.assertEqual(captured["body"]["fromLang"], ["zh-Hans"])
        self.assertEqual(captured["body"]["to"], ["en"])
        self.assertEqual(captured["body"]["text"], ["sample"])
        self.assertEqual(captured["body"]["token"], ["TOKEN"])
        self.assertEqual(captured["body"]["key"], ["12345"])
        self.assertEqual(result["segments"][0]["text"], "Hello")
        self.assertEqual(result["provider"]["id"], "microsoft")

    def test_microsoft_web_refreshes_token_after_invalid_response(self):
        calls = {"page": 0, "translate": 0}

        def fake_urlopen(request, timeout):
            if "bing.com/translator" in request.full_url:
                calls["page"] += 1
                return FakeTextResponse(
                    f'IG:"IG{calls["page"]}"; var params_AbusePreventionHelper = [{100 + calls["page"]},"TOKEN{calls["page"]}",3600000];'
                )

            calls["translate"] += 1
            if calls["translate"] == 1:
                return FakeHttpResponse({})
            return FakeHttpResponse([{"translations": [{"text": "Hello again"}]}])

        with patch("urllib.request.urlopen", fake_urlopen):
            result = sidecar.translate_segments(
                {
                    "sourceLang": "zh",
                    "targetLang": "en",
                    "segments": [{"id": "a", "text": "sample"}],
                    "translationMode": "online",
                    "onlineProvider": "microsoft",
                    "providerConfigs": {"microsoft": {}},
                }
            )

        self.assertEqual(calls["page"], 2)
        self.assertEqual(calls["translate"], 2)
        self.assertEqual(result["segments"][0]["text"], "Hello again")

    def test_microsoft_web_failure_falls_back_to_argos(self):
        def fake_urlopen(request, timeout):
            return FakeHttpResponse({})

        def fake_argos(source_lang, target_lang, segments):
            return {
                "segments": [{"id": segment["id"], "text": "offline"} for segment in segments],
                "provider": sidecar.provider_metadata("argos"),
            }

        with patch("urllib.request.urlopen", fake_urlopen), patch.object(sidecar, "translate_argos_segments", fake_argos):
            result = sidecar.translate_segments(
                {
                    "sourceLang": "zh",
                    "targetLang": "en",
                    "segments": [{"id": "a", "text": "sample"}],
                    "translationMode": "online",
                    "onlineProvider": "microsoft",
                    "providerConfigs": {"microsoft": {}},
                }
            )

        self.assertEqual(result["segments"][0]["text"], "offline")
        self.assertEqual(result["provider"]["id"], "argos")
        self.assertTrue(result["provider"]["fallbackUsed"])

    def test_test_provider_does_not_require_microsoft_key(self):
        page = 'IG:"IGVALUE"; var params_AbusePreventionHelper = [12345,"TOKEN",3600000];'

        def fake_urlopen(request, timeout):
            if "bing.com/translator" in request.full_url:
                return FakeTextResponse(page)
            return FakeHttpResponse([{"translations": [{"text": "Hello"}]}])

        with patch("urllib.request.urlopen", fake_urlopen):
            result = sidecar.test_provider(
                {
                    "onlineProvider": "microsoft",
                    "providerConfigs": {"microsoft": {}},
                }
            )

        self.assertTrue(result["ok"])
        self.assertEqual(result["sample"], "Hello")
        self.assertEqual(result["provider"]["id"], "microsoft")


if __name__ == "__main__":
    unittest.main()
