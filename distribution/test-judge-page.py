"""Offline unit tests for Wave 0 judge-page.py upgrades (zero live LLM calls).

Verifies:
  1. DEFAULT_DEPTH == 30 and RUBRIC_VERSION == 'page-ab-v2'.
  2. Tiered card rendering: ranks 1..15 keep full synopsis, ranks 16..30 use compact synopsis/tags.
  3. Synthetic shelf archetype labels are hidden by default (and opt-in with show_label=True).
  4. Cross-family guard rejects Qwen models by default and accepts Gemma / Claude Opus.
  5. Mandatory position swap produces both (A,B) and (B,A) tasks at depth 30.
"""

from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
import sys
import tempfile
from pathlib import Path


def _load_judge_page():
    path = Path(__file__).with_name("judge-page.py")
    spec = importlib.util.spec_from_file_location("judge_page", path)
    mod = importlib.util.module_from_spec(spec)
    assert spec.loader is not None
    sys.modules["judge_page"] = mod
    spec.loader.exec_module(mod)
    return mod


jp = _load_judge_page()


def test_defaults():
    assert jp.DEFAULT_DEPTH == 30, jp.DEFAULT_DEPTH
    assert jp.RUBRIC_VERSION == "page-ab-v2", jp.RUBRIC_VERSION
    assert jp.DEFAULT_FORBID_FAMILY == "qwen"


def test_cross_family_guard():
    for bad in ("Qwen/Qwen4-35B-A3B-FP8", "qwen3-32b", "QWEN-local"):
        try:
            jp.check_cross_family(bad, jp.DEFAULT_FORBID_FAMILY)
        except ValueError:
            pass
        else:
            raise AssertionError(f"expected ValueError for self-family judge {bad!r}")

    # Cross-family models pass
    jp.check_cross_family("google/gemma-4-31b-it", jp.DEFAULT_FORBID_FAMILY)
    jp.check_cross_family("claude-opus-5-5", jp.DEFAULT_FORBID_FAMILY)
    # Explicit override passes
    jp.check_cross_family("Qwen/Qwen4-35B-A3B-FP8", jp.DEFAULT_FORBID_FAMILY, allow_same_family=True)


def test_label_hiding_and_tiered_depth30():
    long_syn = "A " * 120 + "ending."
    cards = {
        i: {
            "title": f"Series {i}",
            "type": "manga" if i % 2 else "manhwa",
            "origin": "jp" if i % 2 else "kr",
            "year": 2022,
            "rating": "safe",
            "genres": ["Romance", "Action", "Drama", "Fantasy", "Comedy"],
            "central": ["Magic", "School", "Slow Burn", "Found Family", "Adventure", "Mystery", "Tragedy", "Politics"],
            "synopsis": long_syn,
        }
        for i in range(1, 70)
    }
    shelf = {
        "id": "test-shelf",
        "label": "SECRET-ARCHETYPE-LABEL-ROMANCE-MANHWA",
        "seeds": list(range(1, 11)),
        "strands": [
            {"name": "SECRET-STRAND-ONE", "count": 7, "share": 0.7, "seed_ids": list(range(1, 8))},
            {"name": "SECRET-STRAND-TWO", "count": 3, "share": 0.3, "seed_ids": list(range(8, 11))},
        ],
    }
    page_a = list(range(11, 41))
    page_b = list(range(40, 10, -1))
    prompt_hidden = jp.render_prompt(shelf, page_a, page_b, cards, show_label=False)
    assert "SECRET-ARCHETYPE-LABEL" not in prompt_hidden
    assert "SECRET-STRAND-ONE" not in prompt_hidden
    assert "Taste group 1" in prompt_hidden

    prompt_shown = jp.render_prompt(shelf, page_a, page_b, cards, show_label=True)
    assert "SECRET-ARCHETYPE-LABEL" in prompt_shown

    c_head = jp.compact_card(5, cards[11], concise=False)
    c_tail = jp.compact_card(20, cards[11], concise=True)
    assert len(c_tail) < len(c_head), f"expected concise rank-20 card ({len(c_tail)}) < head card ({len(c_head)})"

    tasks = jp.build_tasks([shelf], {"test-shelf": page_a + [65]}, {"test-shelf": page_b + [66]}, depth=30)
    assert len(tasks) == 2
    assert len(tasks[0][1]) == 30 and len(tasks[0][2]) == 30
    assert tasks[0][1] == tasks[1][2] and tasks[0][2] == tasks[1][1]


def test_openai_auth_and_rubric_cache_identity():
    import os

    prev_openai = os.environ.get("OPENAI_API_KEY")
    prev_judge = os.environ.get("JUDGE_OPENAI_API_KEY")
    prev_custom = os.environ.get("TEST_CUSTOM_JUDGE_KEY")
    try:
        os.environ["OPENAI_API_KEY"] = "sk-unrelated-secret"
        os.environ.pop("JUDGE_OPENAI_API_KEY", None)
        os.environ["TEST_CUSTOM_JUDGE_KEY"] = "custom-endpoint-token"

        # 1. Localhost defaults to unauthenticated and NEVER reads OPENAI_API_KEY
        assert jp.resolve_openai_compat_auth("http://localhost:11434/v1") is None
        assert jp.resolve_openai_compat_auth("http://127.0.0.1:8000/v1") is None

        # 2. Remote URL also NEVER reads OPENAI_API_KEY or JUDGE_OPENAI_API_KEY implicitly
        os.environ["JUDGE_OPENAI_API_KEY"] = "local-token"
        assert jp.resolve_openai_compat_auth("http://localhost:11434/v1") == "local-token"
        assert jp.resolve_openai_compat_auth("https://remote.example.com/v1") is None

        # 3. Remote plaintext HTTP with explicit key env is refused
        try:
            jp.resolve_openai_compat_auth("http://remote.example.com/v1", "TEST_CUSTOM_JUDGE_KEY")
        except ValueError:
            pass
        else:
            raise AssertionError("expected ValueError for credentials over remote plaintext HTTP")

        # 4. Remote HTTPS with explicit key env succeeds
        assert jp.resolve_openai_compat_auth("https://remote.example.com/v1", "TEST_CUSTOM_JUDGE_KEY") == "custom-endpoint-token"

        # 5. Rubric cache identity separates hidden vs shown archetype labels
        assert jp.rubric_id(False) == "page-ab-v2"
        assert jp.rubric_id(True) == "page-ab-v2+label"
        assert jp.rubric_id(False) != jp.rubric_id(True)

        # 6. Redirects on OpenAI-compatible judge endpoint are refused (credentials never follow redirects)
        import http.server
        import threading

        class _RedirHandler(http.server.BaseHTTPRequestHandler):
            def do_POST(self):
                self.send_response(302)
                self.send_header("Location", "http://evil.example.invalid/steal")
                self.end_headers()

            def log_message(self, *args):
                pass

        srv = http.server.HTTPServer(("127.0.0.1", 0), _RedirHandler)
        t = threading.Thread(target=srv.handle_request, daemon=True)
        t.start()
        try:
            try:
                jp._call_openai_compat(f"http://127.0.0.1:{srv.server_port}/v1", "gemma-4", "hi", "secret-token")
            except ValueError as ex:
                assert "redirect" in str(ex).lower()
            else:
                raise AssertionError("expected ValueError when endpoint redirects")
        finally:
            t.join(timeout=2)
            srv.server_close()

        # 7. Shared payload validation rejects out-of-range scores, booleans, and invalid winners
        good = {"fit_a": 2, "fit_b": 3, "coverage_a": 1, "coverage_b": 2, "variety_a": 2, "variety_b": 2, "winner": "B", "reason": "x" * 500}
        res = jp.validate_judge_payload(good)
        assert res is not None and res[1] == "B" and len(res[2]) == 400
        for bad in (
            {**good, "winner": "Page B"},
            {**good, "fit_a": 5},
            {**good, "fit_b": True},
            {**good, "coverage_a": -1},
        ):
            assert jp.validate_judge_payload(bad) is None, f"expected None for {bad}"
    finally:
        for k, v in (
            ("OPENAI_API_KEY", prev_openai),
            ("JUDGE_OPENAI_API_KEY", prev_judge),
            ("TEST_CUSTOM_JUDGE_KEY", prev_custom),
        ):
            if v is None:
                os.environ.pop(k, None)
            else:
                os.environ[k] = v


def test_pages_must_say_what_ranked_them():
    with tempfile.TemporaryDirectory() as tmp:
        pages = Path(tmp) / "pages-new.tsv"
        pages.write_bytes(b"shelf_id\tpicks\ns1\t1,2\n")
        shelves = Path(tmp) / "shelves.tsv"
        shelves.write_bytes(b"id\tlabel\ns1\tx\n")
        good = {
            "variant": "new", "shelves": 1, "ranker": "on", "rankedPages": 1, "rankerPayloadSha256": "ab" * 32,
            "pagesTsvSha256": hashlib.sha256(pages.read_bytes()).hexdigest(),
            "shelvesSha256": hashlib.sha256(shelves.read_bytes()).hexdigest(),
        }

        def outcome(about):
            sidecar = pages.with_suffix(".json")
            sidecar.unlink(missing_ok=True)
            if about is not None:
                sidecar.write_text(json.dumps(about), encoding="utf-8")
            try:
                return jp.page_provenance(pages, shelves)[0]
            except ValueError:
                return None

        assert outcome(good) == "new, ranker abababababab"
        assert outcome({**good, "ranker": "off"}) == "new, no ranker"
        assert "3 side tastes fell back" in outcome({**good, "rankerOnLanes": True, "rankerFallbacks": 3})
        for bad in (
            None, {**good, "rankedPages": 0}, {**good, "rankerPayloadSha256": None}, {**good, "pagesTsvSha256": "00"},
            {**good, "shelvesSha256": "00"},
        ):
            assert outcome(bad) is None, bad

        # Two arms with the same pages would report a tie, whatever the arms were called.
        assert outcome(good)
        args = argparse.Namespace(a=str(pages), b=str(pages), shelves=str(shelves), unchecked_pages=False)
        for command in (jp.check_pages, jp.cmd_report):
            try:
                command(args)
            except SystemExit as exc:
                assert "same pages" in str(exc)
            else:
                raise AssertionError("identical arms were accepted")


def main():
    test_defaults()
    test_pages_must_say_what_ranked_them()
    test_cross_family_guard()
    test_label_hiding_and_tiered_depth30()
    test_openai_auth_and_rubric_cache_identity()
    print("OK: judge-page.py Wave 0 tests passed (depth 30, rubric v2, label hiding, cross-family guard, swap tasks, auth hygiene)")


if __name__ == "__main__":
    main()
