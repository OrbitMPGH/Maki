"""Offline unit tests for Wave 0 judge-page.py upgrades (zero live LLM calls)."""

from __future__ import annotations

import http.server
import os
import threading

from dist_common import load_script

jp = load_script("judge-page.py", "judge_page")


def _assert_raises(exc_type, fn, *args, **kwargs):
    try:
        fn(*args, **kwargs)
    except exc_type as ex:
        return ex
    raise AssertionError(f"expected {exc_type.__name__} from {fn.__name__}({args!r}, {kwargs!r})")


def test_defaults():
    assert jp.DEFAULT_DEPTH == 30, jp.DEFAULT_DEPTH
    assert jp.RUBRIC_VERSION == "page-ab-v2", jp.RUBRIC_VERSION
    assert jp.DEFAULT_FORBID_FAMILY == "qwen"


def test_cross_family_guard():
    for bad in ("Qwen/Qwen4-35B-A3B-FP8", "qwen3-32b", "QWEN-local"):
        _assert_raises(ValueError, jp.check_cross_family, bad, jp.DEFAULT_FORBID_FAMILY)
    jp.check_cross_family("google/gemma-4-31b-it", jp.DEFAULT_FORBID_FAMILY)
    jp.check_cross_family("claude-opus-5-5", jp.DEFAULT_FORBID_FAMILY)
    jp.check_cross_family("Qwen/Qwen4-35B-A3B-FP8", jp.DEFAULT_FORBID_FAMILY, allow_same_family=True)


def test_label_hiding_and_tiered_depth30():
    long_syn = "A " * 120 + "ending."
    cards = {
        i: {
            "title": f"Series {i}", "type": "manga" if i % 2 else "manhwa",
            "origin": "jp" if i % 2 else "kr", "year": 2022, "rating": "safe",
            "genres": ["Romance", "Action", "Drama", "Fantasy", "Comedy"],
            "central": ["Magic", "School", "Slow Burn", "Found Family", "Adventure", "Mystery", "Tragedy", "Politics"],
            "synopsis": long_syn,
        }
        for i in range(1, 70)
    }
    shelf = {
        "id": "test-shelf", "label": "SECRET-ARCHETYPE-LABEL-ROMANCE-MANHWA", "seeds": list(range(1, 11)),
        "strands": [
            {"name": "SECRET-STRAND-ONE", "count": 7, "share": 0.7, "seed_ids": list(range(1, 8))},
            {"name": "SECRET-STRAND-TWO", "count": 3, "share": 0.3, "seed_ids": list(range(8, 11))},
        ],
    }
    page_a, page_b = list(range(11, 41)), list(range(40, 10, -1))
    prompt_hidden = jp.render_prompt(shelf, page_a, page_b, cards, show_label=False)
    assert "SECRET-ARCHETYPE-LABEL" not in prompt_hidden
    assert "SECRET-STRAND-ONE" not in prompt_hidden
    assert "Taste group 1" in prompt_hidden
    assert "SECRET-ARCHETYPE-LABEL" in jp.render_prompt(shelf, page_a, page_b, cards, show_label=True)

    c_head, c_tail = jp.compact_card(5, cards[11], concise=False), jp.compact_card(20, cards[11], concise=True)
    assert len(c_tail) < len(c_head), f"expected concise rank-20 card ({len(c_tail)}) < head card ({len(c_head)})"

    tasks = jp.build_tasks([shelf], {"test-shelf": page_a + [65]}, {"test-shelf": page_b + [66]}, depth=30)
    assert len(tasks) == 2 and len(tasks[0][1]) == 30 and len(tasks[0][2]) == 30
    assert tasks[0][1] == tasks[1][2] and tasks[0][2] == tasks[1][1]


def test_openai_auth_and_rubric_cache_identity():
    keys = ("OPENAI_API_KEY", "JUDGE_OPENAI_API_KEY", "TEST_CUSTOM_JUDGE_KEY")
    prev = {k: os.environ.get(k) for k in keys}
    try:
        os.environ["OPENAI_API_KEY"] = "sk-unrelated-secret"
        os.environ.pop("JUDGE_OPENAI_API_KEY", None)
        os.environ["TEST_CUSTOM_JUDGE_KEY"] = "custom-endpoint-token"

        assert jp.resolve_openai_compat_auth("http://localhost:11434/v1") is None
        assert jp.resolve_openai_compat_auth("http://127.0.0.1:8000/v1") is None

        os.environ["JUDGE_OPENAI_API_KEY"] = "local-token"
        assert jp.resolve_openai_compat_auth("http://localhost:11434/v1") == "local-token"
        assert jp.resolve_openai_compat_auth("https://remote.example.com/v1") is None
        _assert_raises(ValueError, jp.resolve_openai_compat_auth, "http://remote.example.com/v1", "TEST_CUSTOM_JUDGE_KEY")
        assert jp.resolve_openai_compat_auth("https://remote.example.com/v1", "TEST_CUSTOM_JUDGE_KEY") == "custom-endpoint-token"

        assert jp.rubric_id(False) == "page-ab-v2" and jp.rubric_id(True) == "page-ab-v2+label"

        class _Redir(http.server.BaseHTTPRequestHandler):
            def do_POST(self):
                self.send_response(302)
                self.send_header("Location", "http://evil.example.invalid/steal")
                self.end_headers()
            def log_message(self, *args):
                pass

        srv = http.server.HTTPServer(("127.0.0.1", 0), _Redir)
        t = threading.Thread(target=srv.handle_request, daemon=True)
        t.start()
        try:
            ex = _assert_raises(ValueError, jp._call_openai_compat, f"http://127.0.0.1:{srv.server_port}/v1", "gemma-4", "hi", "secret-token")
            assert "redirect" in str(ex).lower()
        finally:
            t.join(timeout=2)
            srv.server_close()

        good = {"fit_a": 2, "fit_b": 3, "coverage_a": 1, "coverage_b": 2, "variety_a": 2, "variety_b": 2, "winner": "B", "reason": "x" * 500}
        res = jp.validate_judge_payload(good)
        assert res is not None and res[1] == "B" and len(res[2]) == 400
        for bad in ({**good, "winner": "Page B"}, {**good, "fit_a": 5}, {**good, "fit_b": True}, {**good, "coverage_a": -1}):
            assert jp.validate_judge_payload(bad) is None, f"expected None for {bad}"
    finally:
        for k, v in prev.items():
            os.environ.pop(k, None) if v is None else os.environ.__setitem__(k, v)


def main():
    test_defaults()
    test_cross_family_guard()
    test_label_hiding_and_tiered_depth30()
    test_openai_auth_and_rubric_cache_identity()
    print("OK: judge-page.py Wave 0 tests passed (depth 30, rubric v2, label hiding, cross-family guard, swap tasks, auth hygiene)")


if __name__ == "__main__":
    main()
