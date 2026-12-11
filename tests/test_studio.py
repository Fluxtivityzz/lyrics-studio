import hashlib
import io
import json
import shutil
import wave
from zipfile import ZipFile

import pytest
from fastapi.testclient import TestClient
from PIL import Image

from kara_align.web.server import create_app
from kara_align.web.studio_api import pick_candidate, repeat_hints
from kara_align.web.studio_ass import Template, lyric_pairs
from kara_align.web.studio_lrc import attach_lrc
from kara_align.web.studio_quality import check_export
from kara_align.models import Line, LyricsDoc


ASS = r"""[Script Info]
Title: Template title
ScriptType: v4.00+
PlayResX: 640
PlayResY: 360

[V4+ Styles]
Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
Style: JP,Arial,28,&H00FFFFFF,&H00FFFFFF,&H00000000,&H80000000,0,0,0,0,100,100,0,0,1,2,1,2,31,31,42,1
Style: ZH,Arial,25,&H0000FFFF,&H00FFFFFF,&H00000000,&H80000000,0,0,0,0,100,100,0,0,1,2,1,2,31,31,15,1

[Events]
Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
Dialogue: 1,0:00:00.00,0:00:01.00,JP,Japanese,0000,0000,0042,,{\fad(99,99)\b1}{{ja}}
Dialogue: 0,0:00:00.00,0:00:01.00,ZH,Chinese,0000,0000,0015,,{{zh}}
"""
ASS_WITHOUT_TITLE = ASS.replace("Title: Template title\n", "")


def test_ass_template_preserves_style_and_layout():
    cue = {"ja": "海, 空", "zh": "天空", "start_ms": 901, "end_ms": 1001, "fade_in_ms": 20, "fade_out_ms": 30}
    exports = Template.parse(ASS).render([cue])
    assert exports.split("[Events]")[0] == ASS_WITHOUT_TITLE.split("[Events]")[0]
    assert r",JP,Japanese,0000,0000,0042,,{\fad(20,30)}{\b1}海, 空" in exports
    assert r",ZH,Chinese,0000,0000,0015,,{\fad(20,30)}天空" in exports
    assert "0:00:00.90,0:00:01.01" in exports
    assert "99,99" not in exports
    assert lyric_pairs("  空\t 天空  \n\n", "tsv") == [("  空", " 天空  ")]
    assert lyric_pairs("天空\n空\n", "zh-ja") == [("空", "天空")]
    with pytest.raises(ValueError, match="卡拉 OK"):
        Template.parse(ASS.replace(r"\b1", r"\kf25"))
    named = ASS.replace("JP,", "Original,").replace("ZH,", "Chinese,")
    examples = named.replace("{{ja}}", "海").replace("{{zh}}", "天空")
    assert Template.parse(examples).render([cue]) == Template.parse(named).render([cue])


def test_ass_rounding_keeps_adjacent_cues_separate():
    cue = {"ja": "空", "zh": "天空", "start_ms": 901, "end_ms": 1001, "fade_in_ms": 20, "fade_out_ms": 30}
    following = {**cue, "ja": "海", "start_ms": 1004, "end_ms": 1200}
    lines = Template.parse(ASS).render([cue, following]).splitlines()
    japanese = [line.split(",") for line in lines if line.startswith("Dialogue:") and ",JP," in line]
    assert japanese[0][2] == japanese[1][1] == "0:00:01.00"
    vocal = [{**cue, "id": "a"}, {**following, "id": "b"}]
    issues = check_export(vocal, vocal, [], [], 2000)["issues"]
    assert not any(item["kind"] == "overlap" for item in issues)
    assert issues[0]["end_ms"] == 1000


def test_export_checks_fades_nested_overlaps_and_missing_repeat_location():
    vocal = [dict(id=i, ja="あいうえおかきくけこ", zh="翻译", start_ms=a, end_ms=b)
             for i, a, b in [("a", 100, 500), ("b", 500, 700), ("c", 700, 900), ("d", None, None), ("e", None, None)]]
    cues = [dict(vocal[0], start_ms=100, end_ms=4000, fade_in_ms=0, fade_out_ms=0),
            dict(vocal[1], start_ms=500, end_ms=850, fade_in_ms=0, fade_out_ms=0),
            dict(vocal[2], start_ms=1100, end_ms=3000, fade_in_ms=100, fade_out_ms=100)]
    review = [dict(suggested=None, candidates=[]) for _ in vocal]
    review[4]["suggested"] = dict(start_ms=4500, end_ms=4700)
    report = check_export(vocal, cues, review, [dict(line_ids=["d"], start_ms=4000, end_ms=4500)], 5000)
    assert report["exported_lines"] == 3 and report["total_lines"] == 5
    issues = {(item["line_id"], item["kind"], item["track"]): item for item in report["issues"]}
    assert "2、3" in issues["a", "overlap", "display"]["detail"]
    assert ("c", "overlap", "display") in issues
    assert ("c", "short", "display") not in issues
    assert "1700 ms" in issues["c", "reading", "display"]["detail"]
    assert ("b", "short", "display") in issues
    assert issues["d", "missing", "context"]["start_ms"] == 4000
    assert issues["e", "missing", "vocal"]["start_ms"] == 4500


def test_automatic_subtitles_resolve_overlap_without_moving_saved_times():
    from kara_align.web.studio_api import subtitle_spans

    vocal = [dict(id="a", ja="空", zh="天空", start_ms=700, end_ms=1150, status="confirmed"),
             dict(id="b", ja="海", zh="大海", start_ms=1000, end_ms=1500, status="confirmed")]
    original = [row.copy() for row in vocal]
    a, b = subtitle_spans(vocal, {}, [], 2000, False)
    assert a["end_ms"] == b["start_ms"] == 1075
    assert b["fade_in_ms"] == 0
    manual = dict(start_ms=980, end_ms=1550, fade_in_ms=20, fade_out_ms=100)
    a, b = subtitle_spans(vocal, {"b": {"display": manual}}, [], 2000, False)
    assert a["end_ms"] == manual["start_ms"]
    assert all(b[field] == value for field, value in manual.items())
    assert vocal == original


def test_draft_timing_uses_model_output_without_guessing_missing_lines():
    def candidate(rid, start, end, *, status="ok", issues=(), role="original"):
        return dict(result_id=rid, start_ms=start, end_ms=end, status=status, issues=list(issues), audio_role=role)

    original = candidate("raw", 110, 940)
    bad = candidate("bad", 125, 900, issues=["order_conflict"], role="vocals")
    overlap = candidate("overlap", 90, 810, role="vocals")
    incomplete = candidate("missing", None, None, status="failed")
    vocals = candidate("vocals", 130, 950, role="vocals")
    assert pick_candidate([bad, incomplete, overlap, original, vocals], 100, 1000) == vocals
    assert pick_candidate([bad, incomplete, overlap], 100, 1000) is None


def test_drafts_split_overlaps_without_moving_confirmed_times():
    from kara_align.web.studio_api import choose_drafts, with_drafts

    def pending():
        return {"status": "review", "start_ms": None, "end_ms": None}

    def check(start, end, issues=()):
        return {"candidates": [{"result_id": "mms", "audio_role": "vocals", "status": "ok",
                                "start_ms": start, "end_ms": end, "issues": issues}]}

    confirmed = {"status": "confirmed", "start_ms": 700, "end_ms": 900}
    vocal = [pending(), pending(), confirmed, pending(), pending()]
    review = [check(120, 410), check(333, 714, ["boundary_conflict"]), check(650, 800),
              check(880, 1240), check(1000, 1100)]
    choose_drafts(vocal, review, 2000)
    draft = with_drafts(vocal, review)
    assert [(r["start_ms"], r["end_ms"]) for r in draft] == [
        (120, 371), (371, 700), (700, 900), (900, 1240), (None, None),
    ]
    assert review[0]["candidates"][0]["end_ms"] == 410
    assert "overlap_adjusted" in review[1]["suggested"]["issues"]
    assert draft[2] is confirmed and vocal[0]["start_ms"] is None
    chain = [check(0, 1000), check(100, 1100), check(200, 1200)]
    choose_drafts([pending() for _ in chain], chain, 2000)
    assert [(r["suggested"]["start_ms"], r["suggested"]["end_ms"]) for r in chain] == [
        (0, 550), (550, 650), (650, 1200),
    ]


def test_waveform_rerun_reclaims_time_from_guesses_but_not_confirmed_lines():
    from kara_align.web.studio_api import choose_drafts

    def check(start, end, scoped=False):
        return {"candidates": [{"result_id": "new" if scoped else "old", "audio_role": "original", "status": "ok",
                                "start_ms": start, "end_ms": end, "issues": [],
                                "selected_window": scoped, "latest_rerun": scoped}]}

    prior, target, following = check(100, 710), check(540, 690, True), check(615, 870)
    vocal = [{"status": "review", "start_ms": None, "end_ms": None} for _ in range(3)]
    choose_drafts(vocal, [prior, target, following], 1000)
    assert target["suggested"] == target["candidates"][0]
    assert [(r["suggested"]["start_ms"], r["suggested"]["end_ms"]) for r in (prior, following)] == [(100, 540), (690, 870)]
    assert prior["candidates"][0]["end_ms"] == 710

    vocal[0] = {"status": "confirmed", "start_ms": 100, "end_ms": 600}
    choose_drafts(vocal, [prior, target, following], 1000)
    assert target["suggested"] is None and target["candidates"][0]["start_ms"] == 540
    assert vocal[0]["end_ms"] == 600


def test_lrc_repeat_count_mismatch_skips_ambiguous_lines():
    doc = LyricsDoc(lines=[Line(text=word) for word in ("空", "朝", "空")])
    updated, warnings = attach_lrc(doc, {}, "[offset:20]\n[00:00.20]空\n[00:01.00]朝")
    assert [line.imported_start_ms for line in updated.lines] == [None, 1000, None]
    assert [line.text for line in updated.lines] == ["空", "朝", "空"]
    assert updated.embedded_shift_ms == -20
    assert "1/3" in warnings[0]
    with pytest.raises(ValueError, match="冲突"):
        attach_lrc(doc, {}, "[00:00.20]空\n[00:00.30]空\n[00:01.00]朝")


def test_repeat_anchor_hints_use_source_spacing_and_confirmed_starts():
    repeat = {"line_ids": ["first", "second", "last"], "start_ms": 500, "end_ms": 2100,
              "first_anchor_ms": 600, "last_anchor_ms": 1800,
              "source_starts": {"first": 100, "second": 250, "last": 700}}
    assert repeat_hints(repeat, {}) == {"first": 600, "second": 900, "last": 1800}
    confirmed = {"first": {"vocal": {"start_ms": 800, "end_ms": 890}}}
    assert repeat_hints(repeat, confirmed) == {"first": 800, "second": 1050, "last": 1800}


def test_studio_workflow(tmp_path, monkeypatch):
    if not shutil.which("ffmpeg"):
        pytest.skip("libass preview requires ffmpeg")
    monkeypatch.setenv("KARA_ALIGN_HOME", str(tmp_path / "cache"))
    monkeypatch.setenv("LYRICS_STUDIO", "1")
    raw = io.BytesIO()
    with wave.open(raw, "wb") as wav:
        wav.setparams((1, 2, 16000, 0, "NONE", ""))
        wav.writeframes(bytes(48000 * 4))
    audio = raw.getvalue()
    app = create_app(tmp_path / "projects")
    with TestClient(app, base_url="http://127.0.0.1") as client:
        presets = "/api/studio/presets"
        created = client.post(presets, json={"name": "现场字幕", "template": ASS})
        assert created.status_code == 200, created.text
        key = created.json()["id"]
        renamed = client.patch(f"{presets}/{key}", json={"name": "巡演字幕"}).json()
        assert renamed["name"] == "巡演字幕"
        copy = client.post(f"{presets}/{key}/copy", json={"name": "备份"}).json()
        assert copy["id"] != key
        assert client.get(f"{presets}/{copy['id']}").json()["template"] == ASS_WITHOUT_TITLE
        assert client.post("/api/studio/style-preview.png", json={"template": ASS}).content.startswith(b"\x89PNG")
        response = client.post("/api/studio", files={
            "audio": ("audio.wav", audio), "lyrics": ("sub.txt", "青い空\t蓝色天空\n朝の光\t晨光".encode()),
        }, data={"preset_id": key, "name": "双语"})
        assert response.status_code == 200, response.text
        pid = response.json()["id"]
        base = f"/api/studio/{pid}"
        view = client.get(base).json()
        first, second = view["vocal"]
        one = f"{base}/lines/{first['id']}"
        two = f"{base}/lines/{second['id']}"
        assert first["start_ms"] is None and first["status"] == "review"
        assert client.get(f"{base}/export.zip").status_code == 422
        assert client.get("/api/update/check").status_code == 404
        spectrum = client.get(f"{base}/spectrum.png?role=original&start=500&end=1500")
        assert Image.open(io.BytesIO(spectrum.content)).size == (900, 120)

        vocal = {"start_ms": 600, "end_ms": 1300}
        assert client.put(one, json={"track": "vocal", "time": vocal, "locked": True}).status_code == 200
        assert client.put(one, json={"track": "vocal", "time": None}).status_code == 409
        mode = client.put(base + "/mode", json={"mode": "lrc", "lrc": "[offset:20]\n[00:00.50]青い空\n[00:01.50]朝の光"})
        assert mode.status_code == 200, mode.text
        assert mode.json()["view"]["effective_starts"][first["id"]]["ms"] == 480
        assert client.post(base + "/align", json={}).status_code == 422
        zero = client.post(base + "/calibrate", json={"action": "confirm_zero"}).json()
        assert zero["project"]["calibration"]["confirmed"] and zero["project"]["calibration"]["user_shift_ms"] == 0
        mark = client.post(base + "/calibrate", json={"action": "mark", "line_id": first["id"], "marked_ms": 600})
        assert mark.status_code == 200, mark.text
        assert mark.json()["project"]["calibration"]["user_shift_ms"] == 120
        check = client.post(base + "/calibrate", json={"action": "check", "line_id": second["id"], "marked_ms": 1950})
        assert check.status_code == 200, check.text
        assert check.json()["project"]["calibration"]["checks"][0]["residual_ms"] == 350
        plain = client.put(base + "/mode", json={"mode": "plain"}).json()
        assert plain["vocal"][0]["locked"] and plain["vocal"][0]["start_ms"] == 600
        assert client.delete(f"{presets}/{key}").status_code == 200
        assert client.get(base + "/style").json()["template"] == ASS_WITHOUT_TITLE
        report = client.get(f"{base}/export-check?include_candidates=false").json()
        assert report["exported_lines"] == 1 and report["total_lines"] == 2
        assert any(i["line_id"] == second["id"] and i["kind"] == "missing" and i["start_ms"] == 1300
                   for i in report["issues"])
        draft = client.get(f"{base}/export.ass")
        assert draft.status_code == 200
        assert 'filename="preview.ass"' in draft.headers["Content-Disposition"]
        assert "青い空" in draft.content.decode("utf-8-sig") and "朝の光" not in draft.content.decode("utf-8-sig")
        assert client.put(two, json={"track": "vocal", "time": {"start_ms": 1600, "end_ms": 2000}}).status_code == 200
        screen = {"start_ms": 400, "end_ms": 1500, "fade_in_ms": 120, "fade_out_ms": 90}
        result = client.put(one, json={"track": "display", "time": screen}).json()
        assert result["vocal"][0]["start_ms"] == 600 and result["display"][0]["start_ms"] == 400
        assert result["display"][0]["manual"] and not result["display"][1]["manual"]
        png = client.get(f"{base}/preview.png?ms=900")
        assert png.status_code == 200, png.text[:250] if png.status_code != 200 else None
        rendered = Image.open(io.BytesIO(png.content)).convert("RGB")
        assert rendered.size == (640, 360) and rendered.getbbox() is not None
        url = f"{base}/preview.png?line_id={first['id']}&start=2500&end=2900&ms=2700"
        preview_draft = client.get(url + "&fade_in=80&fade_out=120")
        assert preview_draft.status_code == 200 and preview_draft.content.startswith(b"\x89PNG")
        assert client.get(url + "&fade_in=300&fade_out=200").status_code == 422
        assert client.get(base).json()["display"][0] == result["display"][0]

        overlapping = {"start_ms": 1100, "end_ms": 1450, "fade_in_ms": 80, "fade_out_ms": 80}
        assert client.put(two, json={"track": "display", "time": overlapping}).status_code == 200
        saved = client.get(base).json()
        report = client.get(f"{base}/export-check").json()
        assert {(i["line_number"], i["kind"], i["track"]) for i in report["issues"]} == {
            (1, "overlap", "display"), (1, "reading", "display"),
            (2, "overlap", "display"), (2, "short", "display"), (2, "reading", "display"),
        }
        assert client.get(f"{base}/export.ass").status_code == 200
        after = client.get(base).json()
        assert (after["vocal"], after["display"]) == (saved["vocal"], saved["display"])
        assert client.put(two, json={"track": "display", "time": None}).status_code == 200

        package = client.get(f"{base}/export.zip")
        assert package.status_code == 200, package.text[:250] if package.status_code != 200 else None
        with ZipFile(io.BytesIO(package.content)) as archive:
            assert set(archive.namelist()) == {"final.ass", "vocal_timeline.json", "subtitle_timeline.json", "alignment_results.json"}
            ass = archive.read("final.ass").decode("utf-8-sig")
            assert r"{\fad(120,90)}{\b1}青い空" in ass and "蓝色天空" in ass
            exported_vocal = json.loads(archive.read("vocal_timeline.json"))
            assert exported_vocal["audio_sha256"] == hashlib.sha256(audio).hexdigest()
            assert exported_vocal["lines"][0]["start_ms"] == 600
            assert json.loads(archive.read("subtitle_timeline.json"))["lines"][0]["start_ms"] == 400
        segment = next(item for item in view["readings"][first["id"]] if item["reading"])
        reading = client.put(base + f"/readings/{first['id']}/{segment['id']}", json={"reading": segment["reading"]})
        assert reading.status_code == 200, reading.text
        assert reading.json()["vocal"][0]["ja"] == "青い空" and reading.json()["vocal"][0]["locked"]
        ranges = client.put(base + "/excluded-spans", json=[{"start_ms": 0, "end_ms": 300},
                                                           {"start_ms": 200, "end_ms": 500}])
        assert ranges.status_code == 200, ranges.text
        assert ranges.json()["excluded_spans"] == [{"start_ms": 0, "end_ms": 500}]
        repeat = client.post(base + "/repeats", json={"start_ms": 2100, "end_ms": 3000,
                                                     "line_ids": [second["id"]]})
        assert repeat.status_code == 200, repeat.text
        after = repeat.json()
        assert after["vocal"][:2] == reading.json()["vocal"]
        assert after["display"] == reading.json()["display"]
        last = after["vocal"][-1]
        assert last["id"] != second["id"] and last["ja"] == second["ja"] and last["zh"] == second["zh"]
        assert last["start_ms"] is None and after["repeats"][0]["line_ids"] == [last["id"]]
        request = {"line_id": first["id"], "window": {"start_ms": 500, "end_ms": 1100}}
        assert client.post(base + "/align", json=request).status_code == 409
        request = {"line_id": last["id"], "window": {"start_ms": 2000, "end_ms": 2500}}
        assert client.post(base + "/align", json=request).status_code == 422
        request = {"line_id": second["id"], "window": {"start_ms": 50, "end_ms": 400}}
        assert client.post(base + "/align", json=request).status_code == 422
        rename = client.patch(base, json={"name": "  演唱会精校  "})
        assert rename.status_code == 200 and rename.json()["project"]["name"] == "演唱会精校"
        assert rename.json()["draft_display"][0]["start_ms"] == 400
        portable = client.get(base + "/project-file")
        assert portable.status_code == 200 and ".lyricsstudio" in portable.headers["Content-Disposition"]
        imported = client.post("/api/studio/import", files={"file": ("测试.lyricsstudio", portable.content)})
        assert imported.status_code == 200, imported.text
        copy_id = imported.json()["id"]
        copy = client.get(f"/api/studio/{copy_id}").json()
        assert copy_id != pid and copy["project"]["name"] == "演唱会精校"
        for key in ("vocal", "display", "repeats", "excluded_spans"):
            assert copy[key] == after[key]
        restored = client.get(f"/api/studio/{copy_id}/vocal_timeline.json").json()
        assert restored["audio_sha256"] == hashlib.sha256(audio).hexdigest()
        copy_base = f"/api/studio/{copy_id}"
        path = f"{copy_base}/repeats/{copy['repeats'][0]['id']}"
        settings = {"start_ms": 2200, "end_ms": 2900, "first_anchor_ms": 2400}
        assert client.put(path, json={**settings, "first_anchor_ms": 2000}).status_code == 422
        change = client.put(path, json=settings)
        assert change.status_code == 200, change.text
        assert change.json()["repeats"][0]["first_anchor_ms"] == 2400
        assert change.json()["vocal"] == copy["vocal"]
        undo = client.post(path + "/undo")
        assert undo.status_code == 200 and undo.json()["repeats"][0]["start_ms"] == 2100
        assert undo.json()["repeats"][0]["first_anchor_ms"] is None
        appended = client.post(copy_base + "/repeats", json={"start_ms": 3100, "end_ms": 4400,
                                                             "line_ids": [first["id"], second["id"]]}).json()
        group = appended["repeats"][-1]
        added = f"{copy_base}/repeats/{group['id']}"
        endpoints = {"start_ms": 3200, "end_ms": 4350, "first_anchor_ms": 3250, "last_anchor_ms": 3850}
        assert client.put(added, json={**endpoints, "last_anchor_ms": 3200}).status_code == 422
        assert client.put(added, json=endpoints).status_code == 200
        deleted = client.delete(added)
        assert deleted.status_code == 200, deleted.text
        assert deleted.json()["vocal"] == copy["vocal"]
        confirmed = client.put(f"{copy_base}/lines/{last['id']}",
                               json={"track": "vocal", "time": {"start_ms": 2150, "end_ms": 2700}})
        assert confirmed.status_code == 200, confirmed.text
        assert client.put(path, json=settings).status_code == 422
        assert client.delete(path).status_code == 409
        assert client.post(copy_base + "/align", json={"repeat_id": copy['repeats'][0]['id']}).status_code == 422
        assert client.delete(f"/api/projects/{copy_id}").status_code == 200
    with TestClient(create_app(tmp_path / "projects"), base_url="http://127.0.0.1") as reopened:
        assert reopened.get(base).json()["vocal"][0]["locked"]
        assert reopened.get(base).json()["excluded_spans"][0]["end_ms"] == 500
        assert reopened.get(f"/api/projects/{pid}").status_code == 404
        delete = reopened.delete(f"/api/projects/{pid}")
        assert delete.status_code == 200, delete.text
        assert reopened.get("/api/studio").json() == []
        assert reopened.get(base).status_code == 404
