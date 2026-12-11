"""Subtitle workflow on the existing MiliKara workspace, player and job engine."""

from __future__ import annotations

import io
import json
import tempfile
from uuid import uuid4
from collections import defaultdict
from pathlib import Path
from typing import Literal
from zipfile import BadZipFile, ZIP_DEFLATED, ZipFile

from fastapi import FastAPI, File, Form, HTTPException, UploadFile
from fastapi.responses import FileResponse, Response
from pydantic import BaseModel, ConfigDict, Field, StrictInt, field_validator
from starlette.concurrency import run_in_threadpool
from starlette.background import BackgroundTask

from .. import service as S
from ..audio.io import AudioError, validate_upload
from ..karaoke.render import RenderError, preview_png
from ..models import Calibration, Line, LyricsDoc, new_id
from ..project.jobs import progress_setter
from ..project.store import MAX_PACKAGE_BYTES, ProjectError, export_package, project_to_json
from .studio_ass import Template, alignment_text, lyric_pairs, without_ass_title
from .studio_lrc import attach_lrc
from .studio_quality import check_export


class Span(BaseModel):
    model_config = ConfigDict(extra="forbid")
    start_ms: StrictInt = Field(ge=0)
    end_ms: StrictInt = Field(gt=0)


class Display(Span):
    fade_in_ms: StrictInt = Field(ge=0)
    fade_out_ms: StrictInt = Field(ge=0)


class Edit(BaseModel):
    track: Literal["vocal", "display"]
    time: Display | Span | None
    locked: bool | None = None


class RunAlignment(BaseModel):
    audio_role: Literal["original", "vocals"] = "original"
    line_id: str | None = None
    qwen: bool = False
    repeat_id: str | None = None
    window: Span | None = None


class Repeat(Span):
    line_ids: list[str] = Field(min_length=1, max_length=100)
    reference_shift_ms: StrictInt | None = None


class RepeatSettings(Span):
    first_anchor_ms: StrictInt | None = Field(default=None, ge=0)
    last_anchor_ms: StrictInt | None = Field(default=None, ge=0)


def repeat_hints(repeat: dict, edits: dict) -> dict[str, int]:
    ids = repeat["line_ids"]
    source = repeat.get("source_starts", {}) or {lid: t["start_ms"] for lid, t in repeat.get("references", {}).items()}
    hints = {lid: t["start_ms"] for lid, t in repeat.get("references", {}).items()}
    anchors = {lid: time for lid, time in ((ids[0], repeat.get("first_anchor_ms")),
                                          (ids[-1], repeat.get("last_anchor_ms"))) if time is not None}
    first, last = ids[0], ids[-1]
    confirmed = {lid: edits[lid]["vocal"]["start_ms"] for lid in ids if edits.get(lid, {}).get("vocal")}
    anchors.update({lid: confirmed[lid] for lid in (first, last) if lid in confirmed})
    if first in anchors and last in anchors and first in source and last in source and source[first] < source[last]:
        scale = (anchors[last] - anchors[first]) / (source[last] - source[first])
        hints.update({lid: anchors[first] + round((time - source[first]) * scale) for lid, time in source.items()})
    hints.update(anchors)
    # Confirmed lyrics can supply context without changing their saved boundaries.
    hints.update(confirmed)
    return {lid: time for lid, time in hints.items() if repeat["start_ms"] <= time < repeat["end_ms"]}


class Separate(BaseModel):
    preset: Literal["melband-roformer", "bs-roformer"] = "melband-roformer"


class StyleSource(BaseModel):
    template: str = Field(max_length=2 * 1024 * 1024)
    ja_style: str = ""
    zh_style: str = ""

    @field_validator("template")
    @classmethod
    def strip_title(cls, template: str) -> str:
        return without_ass_title(template)


class PresetName(BaseModel):
    name: str = Field(min_length=1, max_length=80, pattern=r"\S")


class ProjectName(BaseModel):
    name: str = Field(min_length=1, max_length=150, pattern=r"\S")


class Preset(StyleSource, PresetName):
    pass


class StylePreview(StyleSource):
    ja: str = "青い空を見上げて"
    zh: str = "抬头仰望蓝天"


class Mode(BaseModel):
    mode: Literal["plain", "lrc"]
    lrc: str | None = Field(None, max_length=2 * 1024 * 1024)


class Calibrate(BaseModel):
    action: Literal["mark", "check", "confirm_zero", "undo"]
    line_id: str | None = None
    marked_ms: StrictInt | None = None


class Reading(BaseModel):
    reading: str = Field(min_length=1, max_length=200, pattern=r"\S")


def decode_text(raw: bytes) -> str:
    return raw.decode("utf-16" if raw.startswith((b"\xff\xfe", b"\xfe\xff")) else "utf-8-sig")


def display_span(row: dict, next_start: int, duration: int) -> dict:
    start, end = row["start_ms"], row["end_ms"]
    lead = min(120, start)
    reading_ms = min(3200, 600 + max(len(row["ja"]), len(row["zh"])) * 75)
    trail = min(650, max(140, reading_ms - (end - start)))
    display_start = start - lead
    display_end = min(duration, max(end, min(end + trail, next_start - 60)))
    span = display_end - display_start
    return {"start_ms": display_start, "end_ms": display_end,
            "fade_in_ms": min(lead, span // 4), "fade_out_ms": min(180, span // 4)}


def ordered_overlap(prior: dict, current: dict, prior_start: int) -> bool:
    return (prior_start < current["start_ms"] < prior["end_ms"] <= current["end_ms"]
            and prior["start_ms"] < (current["start_ms"] + prior["end_ms"]) // 2)


def pick_candidate(choices: list[dict], lower: int, upper: int, prior: dict | None = None,
                   prior_start: int = 0) -> dict | None:
    blocking = {"order_conflict", "boundary_conflict", "qwen_window_edge", "model_boundary_disagreement", "repeat_needs_listening"}
    usable = []
    for c in choices:
        if c["status"] != "ok" or c["start_ms"] is None or c["end_ms"] is None:
            continue
        problems = blocking.intersection(c["issues"])
        if problems == {"boundary_conflict"} and prior and ordered_overlap(prior, c, prior_start):
            problems.clear()
        if not problems and lower <= c["start_ms"] < c["end_ms"] <= upper:
            usable.append(c)
    return min(usable, key=lambda c: (
        "low_confidence" in c["issues"], len(c["issues"]),
        not c.get("crosscheck"), c["result_id"].endswith("-qwen"),
        c["audio_role"] != "vocals", not c.get("adjusted"),
    ), default=None)


def choose_drafts(vocal: list[dict], review: list[dict], duration: int) -> None:
    # An explicitly located, usable rerun can displace earlier automatic guesses. Reserve it
    # only if it fits between the user's saved times and other reserved lines in lyric order.
    reservations = [row.copy() for row in vocal]
    selected = {}
    for i in reversed(range(len(vocal))):
        if vocal[i]["status"] == "confirmed":
            continue
        choices = [c for c in review[i]["candidates"] if c.get("selected_window") and c.get("latest_rerun")
                   and "low_confidence" not in c["issues"]]
        if not choices:
            continue
        lower = max((r["end_ms"] for r in reservations[:i] if r["status"] == "confirmed"), default=0)
        upper = min((r["start_ms"] for r in reservations[i + 1:] if r["status"] == "confirmed"), default=duration)
        if choice := pick_candidate(choices, lower, upper):
            selected[i] = choice
            reservations[i].update(status="confirmed", start_ms=choice["start_ms"], end_ms=choice["end_ms"])
    choose_ordered_drafts(reservations, review, duration)
    for i, choice in selected.items():
        review[i]["suggested"] = choice


def choose_ordered_drafts(vocal: list[dict], review: list[dict], duration: int) -> None:
    upper = duration
    bounds = []
    for row in reversed(vocal):
        bounds.append(upper)
        if row["status"] == "confirmed":
            upper = min(upper, row["start_ms"])

    lower = 0
    previous = None
    prior_start = 0
    for row, check, upper in zip(vocal, review, reversed(bounds), strict=True):
        check["suggested"] = None
        if row["status"] == "confirmed":
            lower = max(lower, row["end_ms"])
            previous = None
            continue
        choices = []
        for candidate in check["candidates"]:
            start, end = candidate["start_ms"], candidate["end_ms"]
            if start is not None and end is not None and lower <= (start + end) // 2 < upper:
                if candidate.get("selected_window") and not lower <= start < end <= upper:
                    continue
                choices.append(trim_draft(candidate, max(start, lower), min(end, upper)))
        prior = previous["suggested"] if previous else None
        choice = pick_candidate(choices, lower, upper, prior, prior_start)
        chosen_start = choice["start_ms"] if choice else None
        if prior and choice and choice["start_ms"] < prior["end_ms"]:
            if ordered_overlap(prior, choice, prior_start):
                split = (choice["start_ms"] + prior["end_ms"]) // 2
                previous["suggested"] = trim_draft(prior, prior["start_ms"], split)
                choice = trim_draft(choice, split, choice["end_ms"])
            else:
                # Nested or reversed matches can indicate the wrong occurrence of a lyric.
                choice = pick_candidate(choices, prior["end_ms"], upper)
                chosen_start = choice["start_ms"] if choice else None
        if choice:
            check["suggested"] = choice
            previous = check
            prior_start = chosen_start


def trim_draft(candidate: dict, start: int, end: int) -> dict:
    if (start, end) == (candidate["start_ms"], candidate["end_ms"]):
        return candidate
    return {**candidate, "start_ms": start, "end_ms": end,
            "issues": sorted({*candidate["issues"], "overlap_adjusted"})}


def with_drafts(vocal: list[dict], review: list[dict]) -> list[dict]:
    return [
        {**row, **{k: choice[k] for k in ("start_ms", "end_ms", "result_id")}} if (choice := check["suggested"]) else row
        for row, check in zip(vocal, review, strict=True)
    ]


def timelines(h: S.ProjectHandle, include_candidates: bool = False) -> tuple[list[dict], list[dict], list[dict], list]:
    p = h.project
    original = p.asset("original")
    duration = original.duration_ms if original else 0
    S.refresh_staleness(p)
    results = [r for r in p.results if not r.stale and r.backend.name != "scripted"]
    candidates = defaultdict(list)
    checks = p.studio.get("checks", {})
    refined = p.studio.get("refinements", {})
    excluded = p.studio.get("excluded_spans", [])
    scopes = {lid: repeat for repeat in p.studio.get("repeats", []) for lid in repeat["line_ids"]}
    reruns = {r.stats["studio_line_rerun"]: r.id for r in results if "studio_line_rerun" in r.stats}
    windows = {r.id: r.stats["studio_selected_window"] for r in results if "studio_selected_window" in r.stats}
    repeat_revisions = {r.id: r.stats.get("studio_repeat_revision") for r in results}
    for result in results:
        issues = defaultdict(list)
        global_issues = []
        for issue in result.issues:
            if issue.severity in {"warning", "error"}:
                (issues[issue.line_id] if issue.line_id else global_issues).append(issue.code)
        for line in result.lines:
            primary = {
                "result_id": result.id, "model": result.backend.model_id,
                "audio_role": result.snapshot.audio_role, "status": line.status,
                "start_ms": line.start_ms, "end_ms": line.end_ms,
                "full_coverage": result.coverage.full, "source_audio_sha256": result.snapshot.audio_sha256,
                "model_revision": result.backend.model_revision,
                "issues": sorted(set(global_issues + issues[line.line_id] + line.flags)),
            }
            if reruns.get(line.line_id) == result.id:
                primary["latest_rerun"] = True
            if result.id in windows:
                primary["selected_window"] = True
            candidates[line.line_id].append(primary)
            refinement = refined.get(result.id, {}).get(line.line_id)
            if refinement:
                candidates[line.line_id].append({
                    **primary, **refinement, "issues": primary["issues"],
                    "result_id": result.id + "-posterior", "model": primary["model"] + " · CTC 后验",
                })
            secondary = checks.get(result.id, {}).get("lines", {}).get(line.line_id)
            if secondary:
                candidates[line.line_id].append({
                    "result_id": result.id + "-qwen", "model": checks[result.id]["model"],
                    "audio_role": result.snapshot.audio_role, "full_coverage": result.coverage.full,
                    "source_audio_sha256": result.snapshot.audio_sha256,
                    "model_revision": checks[result.id]["revision"],
                    "latest_rerun": primary.get("latest_rerun", False),
                    "selected_window": primary.get("selected_window", False), **secondary,
                })
                # Keep the singing-specialized CTC estimate. Agreement and a nearby spectral rise
                # make it a better review candidate without turning the heuristic into approval.
                onset = secondary["spectral_onset"]
                if (not primary["issues"] and not secondary["issues"] and onset and line.start_ms is not None
                        and abs(onset["time_ms"] - line.start_ms) <= 70):
                    primary["crosscheck"] = "agreement_with_spectral_onset"
    vocal, review = [], []
    edits = p.studio["edits"]
    for ln in p.lyrics.lines:
        edit = edits.get(ln.id, {})
        accepted = edit.get("vocal", {})
        row = {"id": ln.id, "ja": p.studio.get("ja_text", {}).get(ln.id, ln.text), "zh": ln.translation or "",
               "start_ms": accepted.get("start_ms"), "end_ms": accepted.get("end_ms"),
               "status": "confirmed" if accepted else "review", "locked": edit.get("locked", False)}
        vocal.append(row)
        choices = []
        for choice in candidates[ln.id]:
            a, b = choice["start_ms"], choice["end_ms"]
            scope = scopes.get(ln.id)
            run_id = choice["result_id"].removesuffix("-posterior").removesuffix("-qwen")
            window = windows.get(run_id)
            if scope and not accepted and scope.get("revision") != repeat_revisions.get(run_id):
                continue
            if a is not None and b is not None and (
                any(a < s["end_ms"] and b > s["start_ms"] for s in excluded)
                or (scope and (a < scope["start_ms"] or b > scope["end_ms"]))
                or (window and (a < window[0] or b > window[1]))
            ):
                continue
            if scope and a is not None and b is not None:
                reference = scope.get("references", {}).get(ln.id)
                doubtful = set(choice["issues"]) & {"token_gap", "low_confidence"}
                if reference:
                    length = reference["end_ms"] - reference["start_ms"]
                    doubtful = doubtful or abs(a - reference["start_ms"]) > 1400 or not 0.55 * length <= b - a <= 1.8 * length
                if doubtful:
                    choice = {**choice, "issues": [*choice["issues"], "repeat_needs_listening"]}
            choices.append(choice)
        choices.sort(key=lambda c: not c.get("latest_rerun", False))
        starts = [c["start_ms"] for c in choices if c["status"] == "ok" and c["start_ms"] is not None]
        review.append({"id": ln.id, "ja": row["ja"], "status": row["status"], "candidates": choices,
                       "onset_spread_ms": max(starts) - min(starts) if len(starts) > 1 else None})
    choose_drafts(vocal, review, duration)
    if include_candidates:
        vocal = with_drafts(vocal, review)
    return vocal, subtitle_spans(vocal, edits, excluded, duration, include_candidates), review, results


def subtitle_spans(vocal: list[dict], edits: dict, excluded: list, duration: int,
                   include_candidates: bool) -> list[dict]:
    timed = sorted((r for r in vocal if r["start_ms"] is not None), key=lambda row: row["start_ms"])
    subtitles = []
    previous_end = 0
    for i, row in enumerate(timed):
        next_start = timed[i + 1]["start_ms"] if i + 1 < len(timed) else duration + 60
        override = edits.get(row["id"], {}).get("display")
        if override is None:
            override = display_span(row, next_start, duration)
            if row["status"] != "confirmed":
                for s in excluded:
                    if s["end_ms"] <= row["start_ms"]:
                        override["start_ms"] = max(override["start_ms"], s["end_ms"])
                    if s["start_ms"] >= row["end_ms"]:
                        override["end_ms"] = min(override["end_ms"], s["start_ms"])
            override["start_ms"] = min(row["start_ms"], max(override["start_ms"], previous_end))
            override["fade_in_ms"] = min(override["fade_in_ms"], row["start_ms"] - override["start_ms"])
            override["fade_out_ms"] = min(override["fade_out_ms"], (override["end_ms"] - override["start_ms"]) // 4)
        subtitles.append({"id": row["id"], "ja": row["ja"], "zh": row["zh"], **override})
        if include_candidates:
            subtitles[-1]["status"] = row["status"]
        previous_end = override["end_ms"]

    # Automatic display can share an overlap without changing either saved vocal interval.
    # Manual subtitle intervals act as fixed boundaries where the automatic cue still fits.
    for left, right in zip(subtitles, subtitles[1:]):
        if left["end_ms"] <= right["start_ms"]:
            continue
        left_manual = edits.get(left["id"], {}).get("display") is not None
        right_manual = edits.get(right["id"], {}).get("display") is not None
        if left_manual and right_manual:
            continue
        if left_manual:
            boundary = left["end_ms"]
        elif right_manual:
            boundary = right["start_ms"]
        else:
            boundary = (right["start_ms"] + min(left["end_ms"], right["end_ms"])) // 2
        if left["start_ms"] < boundary < right["end_ms"]:
            left["end_ms"] = boundary
            right["start_ms"] = boundary

    for cue, row in zip(subtitles, timed, strict=True):
        if edits.get(cue["id"], {}).get("display") is None:
            quarter = (cue["end_ms"] - cue["start_ms"]) // 4
            cue["fade_in_ms"] = min(cue["fade_in_ms"], max(0, row["start_ms"] - cue["start_ms"]), quarter)
            cue["fade_out_ms"] = min(cue["fade_out_ms"], quarter)
    return subtitles


def mount_studio(app: FastAPI, ws, handle, view, save_upload, audio_limit, no_jobs) -> None:
    presets = ws.root.parent / "style-presets"

    def preset_path(key: str) -> Path:
        if len(key) != 32 or any(c not in "0123456789abcdef" for c in key):
            raise HTTPException(404, "找不到样式预设")
        return presets / (key + ".json")

    def load_preset(key: str) -> dict:
        try:
            data = json.loads(preset_path(key).read_text(encoding="utf-8"))
            data["template"] = without_ass_title(data["template"])
            return data
        except FileNotFoundError as exc:
            raise HTTPException(404, "找不到样式预设") from exc

    def save_preset(data: dict) -> dict:
        presets.mkdir(parents=True, exist_ok=True)
        path = preset_path(data["id"])
        with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", dir=presets, delete=False) as f:
            temp = Path(f.name)
            json.dump(data, f, ensure_ascii=False)
        try:
            temp.replace(path)
        finally:
            temp.unlink(missing_ok=True)
        return data

    def parse_style(style: dict) -> Template:
        try:
            return Template.parse(style["template"], style.get("ja_style", ""), style.get("zh_style", ""))
        except ValueError as exc:
            raise HTTPException(422, str(exc)) from exc

    @app.get("/api/studio/presets")
    def list_presets():
        items = [load_preset(path.stem) for path in presets.glob("*.json")]
        return sorted(({"id": p["id"], "name": p["name"]} for p in items), key=lambda p: p["name"].casefold())

    @app.post("/api/studio/presets")
    def create_preset(body: Preset):
        style = body.model_dump(exclude={"name"})
        parse_style(style)
        return save_preset({**style, "id": uuid4().hex, "name": body.name.strip()})

    @app.post("/api/studio/style-preview.png")
    def preview_style(body: StylePreview):
        if any(c in body.ja + body.zh for c in "{}\\\r\n"):
            raise HTTPException(422, "预览歌词含 ASS 控制字符")
        template = parse_style(body.model_dump())
        cue = dict(ja=body.ja, zh=body.zh, start_ms=0, end_ms=2000, fade_in_ms=0, fade_out_ms=0)
        return Response(render_frame(template, template.render([cue]), 1000), media_type="image/png")

    @app.patch("/api/studio/presets/{key}")
    def rename_preset(key: str, body: PresetName):
        return save_preset({**load_preset(key), "name": body.name.strip()})

    @app.get("/api/studio/presets/{key}")
    def read_preset(key: str):
        return load_preset(key)

    @app.post("/api/studio/presets/{key}/copy")
    def copy_preset(key: str, body: PresetName):
        return save_preset({**load_preset(key), "id": uuid4().hex, "name": body.name.strip()})

    @app.delete("/api/studio/presets/{key}")
    def delete_preset(key: str):
        preset_path(key).unlink(missing_ok=True)
        return {"ok": True}

    def studio_project(pid: str) -> S.ProjectHandle:
        h = handle(pid)
        if not h.project.studio:
            raise HTTPException(404, "找不到歌词项目")
        return h

    @app.get("/api/studio")
    def list_studio():
        return [row for row in ws.list() if ws.get(row["id"]).project.studio]

    @app.post("/api/studio/import")
    async def import_studio(file: UploadFile = File(...)):
        if Path(file.filename or "").suffix.lower() != ".lyricsstudio":
            raise HTTPException(400, "请选择 .lyricsstudio 工程文件")
        with tempfile.TemporaryDirectory(dir=ws.root) as directory:
            package = Path(directory) / "project.zip"
            await save_upload(file, package, MAX_PACKAGE_BYTES + 1024**2)
            try:
                h = await run_in_threadpool(ws.import_file, package, "project.zip", studio_only=True)
            except (BadZipFile, OSError, RuntimeError) as exc:
                raise ProjectError("工程包损坏或无法读取") from exc
        return {"id": h.project.id, "name": h.project.name}

    @app.patch("/api/studio/{pid}")
    def rename_studio(pid: str, body: ProjectName):
        h = studio_project(pid)
        with h.lock:
            no_jobs(pid, "重命名工程")
            h.project.name = body.name.strip()
            h.save()
        return get_studio(pid)

    @app.get("/api/studio/{pid}/project-file")
    def project_file(pid: str):
        h = studio_project(pid)
        directory = tempfile.TemporaryDirectory(dir=ws.root)
        package = Path(directory.name) / f"{pid}.lyricsstudio"
        try:
            with h.lock:
                no_jobs(pid, "另存工程")
                studio = h.project.studio
                project = h.project.model_copy(update={"studio": {**studio, "template": without_ass_title(studio["template"])}})
                assets = {S.asset_path(h, asset) for asset in project.audio if asset.path}
                if sum(path.stat().st_size for path in assets) + len(project_to_json(project).encode()) > MAX_PACKAGE_BYTES:
                    raise HTTPException(413, "原音轨和分离人声合计超过工程包 4 GiB 上限")
                export_package(project, h.dir, package)
        except BaseException:
            directory.cleanup()
            raise
        return FileResponse(package, filename=package.name, media_type="application/zip",
                            background=BackgroundTask(directory.cleanup))

    @app.post("/api/studio")
    async def create_studio(audio: UploadFile = File(...), lyrics: UploadFile = File(...),
                            template: UploadFile | None = File(None), layout: str = Form("tsv"),
                            header_lines: int = Form(0, ge=0, le=100),
                            ja_style: str = Form(""), zh_style: str = Form(""),
                            preset_id: str = Form(""), name: str = Form("", max_length=150),
                            lrc: UploadFile | None = File(None)):
        if Path(audio.filename or "").suffix.lower() != ".wav":
            raise HTTPException(400, "原始音频必须是 WAV")
        if Path(lyrics.filename or "").suffix.lower() != ".txt" or (not preset_id and (
                not template or Path(template.filename or "").suffix.lower() != ".ass")):
            raise HTTPException(400, "请分别选择 TXT 歌词和 ASS 模板")
        if lrc and Path(lrc.filename or "").suffix.lower() != ".lrc":
            raise HTTPException(400, "请选择同版本 LRC 文件")
        limit = 2 * 1024 * 1024
        texts = [await part.read(limit + 1) if part else b"" for part in (lyrics, template, lrc)]
        if any(len(raw) > 2 * 1024 * 1024 for raw in texts):
            raise HTTPException(413, "TXT 或 ASS 文件大于 2 MiB")
        try:
            raw_lyrics, raw_ass, raw_lrc = map(decode_text, texts)
            if preset_id:
                selected = load_preset(preset_id)
                raw_ass, ja_style, zh_style = (selected[k] for k in ("template", "ja_style", "zh_style"))
            raw_ass = without_ass_title(raw_ass)
            pairs = lyric_pairs(raw_lyrics, layout, header_lines)
            Template.parse(raw_ass, ja_style, zh_style)
            lines = [Line(text=alignment_text(ja), translation=zh) for ja, zh in pairs]
            doc = LyricsDoc(lines=lines)
            ja_text = {line.id: ja for line, (ja, _) in zip(lines, pairs, strict=True)}
            warnings = []
            if lrc is not None:
                doc, warnings = attach_lrc(doc, ja_text, raw_lrc)
        except (UnicodeError, ValueError) as exc:
            raise HTTPException(400, str(exc)) from exc

        def save_original(path: Path):
            h = ws.create(name.strip() or Path(audio.filename or "audio.wav").stem, "lrc" if lrc else "plain")
            try:
                S.add_audio(h, path, "original", filename=Path(audio.filename or "audio.wav").name)
                with h.lock:
                    h.project.lyrics = doc
                    h.project.studio = {"template": raw_ass, "lyrics": raw_lyrics, "layout": layout,
                                        "edits": {}, "header_lines": header_lines, "ja_style": ja_style,
                                        "zh_style": zh_style,
                                        "ja_text": ja_text, "lrc_warnings": warnings}
                    S.prepare_readings_locked(h.project)
                    h.save()
            except Exception:
                ws.delete(h.project.id)
                raise
            return {"id": h.project.id}

        with tempfile.TemporaryDirectory() as td:
            wav = Path(td, "audio.wav")
            size = await save_upload(audio, wav, audio_limit)
            try:
                with wav.open("rb") as f:
                    header = f.read(64)
                if header[:4] not in (b"RIFF", b"RF64", b"RIFX") or header[8:12] != b"WAVE":
                    raise ValueError("文件内容不是 WAV")
                validate_upload(wav.name, header, size, audio_limit)
                return await run_in_threadpool(save_original, wav)
            except (AudioError, ValueError) as exc:
                raise HTTPException(400, str(exc)) from exc

    @app.get("/api/studio/{pid}")
    def get_studio(pid: str):
        h = studio_project(pid)
        with h.lock:
            vocal, display, review, _ = timelines(h)
            upstream = view(h)
            upstream["project"] = {k: upstream["project"][k] for k in ("id", "name", "audio", "mode", "calibration")}
            upstream["lrc_warnings"] = h.project.studio.get("lrc_warnings", [])
            upstream["excluded_spans"] = h.project.studio.get("excluded_spans", [])
            upstream["repeats"] = h.project.studio.get("repeats", [])
            upstream["readings"] = {line.id: [s.model_dump(mode="json") for s in line.segments]
                                    for line in h.project.lyrics.lines}
            draft_display = subtitle_spans(with_drafts(vocal, review), h.project.studio["edits"],
                                           upstream["excluded_spans"], h.project.asset("original").duration_ms, True)
            for row in display:
                row["manual"] = "display" in h.project.studio["edits"].get(row["id"], {})
        return {**upstream, "vocal": vocal, "display": display, "review": review, "draft_display": draft_display}

    @app.put("/api/studio/{pid}/excluded-spans")
    def set_excluded(pid: str, spans: list[Span]):
        h = studio_project(pid)
        with h.lock:
            no_jobs(pid, "编辑排除区间")
            duration = h.project.asset("original").duration_ms
            merged = []
            for span in sorted(spans, key=lambda s: s.start_ms):
                if not 0 <= span.start_ms < span.end_ms <= duration:
                    raise HTTPException(422, "排除区间必须在原音频范围内")
                if merged and span.start_ms <= merged[-1]["end_ms"]:
                    merged[-1]["end_ms"] = max(merged[-1]["end_ms"], span.end_ms)
                else:
                    merged.append(span.model_dump())
            if merged == [{"start_ms": 0, "end_ms": duration}]:
                raise HTTPException(422, "请至少保留一段音频供对齐")
            h.project.studio["excluded_spans"] = merged
            h.save()
        return get_studio(pid)

    @app.post("/api/studio/{pid}/repeats")
    def append_repeat(pid: str, body: Repeat):
        h = studio_project(pid)
        with h.lock:
            no_jobs(pid, "追加重复歌词")
            p = h.project
            repeats = p.studio.setdefault("repeats", [])
            latest_end = max([s["end_ms"] for s in repeats] + [e["vocal"]["end_ms"]
                             for e in p.studio["edits"].values() if e.get("vocal")] + [0])
            if not latest_end <= body.start_ms < body.end_ms <= p.asset("original").duration_ms:
                raise HTTPException(422, "追加范围须在最后一条已确认歌词及之前的重复范围之后")
            if any(s["start_ms"] <= body.start_ms and body.end_ms <= s["end_ms"]
                   for s in p.studio.get("excluded_spans", [])):
                raise HTTPException(422, "选区已被全部排除，请先调整排除区间")
            ids = [line.id for line in p.lyrics.lines]
            if body.line_ids[0] not in ids:
                raise HTTPException(422, "找不到要复制的歌词")
            start = ids.index(body.line_ids[0])
            if ids[start:start + len(body.line_ids)] != body.line_ids:
                raise HTTPException(422, "请选择连续的歌词行")
            ja_text = p.studio.setdefault("ja_text", {})
            copies = []
            references = {}
            source_starts = {}
            for source in p.lyrics.lines[start:start + len(body.line_ids)]:
                line = Line(text=source.text, translation=source.translation, voice=source.voice)
                line.segments = [segment.model_copy(update={"id": new_id("S"), "units": [
                    unit.model_copy(update={"id": new_id("U")}) for unit in segment.units]})
                    for segment in source.segments]
                ja_text[line.id] = ja_text.get(source.id, source.text)
                copies.append(line)
                prior = p.studio["edits"].get(source.id, {}).get("vocal")
                if prior and body.reference_shift_ms is not None:
                    shifted = {k: prior[k] + body.reference_shift_ms for k in ("start_ms", "end_ms")}
                    if body.start_ms <= shifted["start_ms"] < shifted["end_ms"] <= body.end_ms:
                        references[line.id] = shifted
                if prior:
                    source_starts[line.id] = prior["start_ms"]
            p.lyrics.lines.extend(copies)
            repeats.append({"id": uuid4().hex, "start_ms": body.start_ms, "end_ms": body.end_ms,
                            "line_ids": [line.id for line in copies], "references": references,
                            "source_starts": source_starts})
            S.refresh_staleness(p)
            h.save()
        return get_studio(pid)

    def find_repeat(p, rid: str):
        repeats = p.studio.get("repeats", [])
        index = next((i for i, item in enumerate(repeats) if item["id"] == rid), None)
        if index is None:
            raise HTTPException(404, "找不到重复段")
        return repeats, index

    def validate_repeat_settings(p, repeats: list, index: int, settings: RepeatSettings) -> None:
        start, end = settings.start_ms, settings.end_ms
        ids = repeats[index]["line_ids"]
        edits = p.studio["edits"]
        lower = repeats[index - 1]["end_ms"] if index else 0
        for line in p.lyrics.lines:
            if line.id == ids[0]:
                break
            if t := edits.get(line.id, {}).get("vocal"):
                lower = max(lower, t["end_ms"])
        upper = repeats[index + 1]["start_ms"] if index + 1 < len(repeats) else p.asset("original").duration_ms
        if not lower <= start < end <= upper:
            raise HTTPException(422, "搜索范围必须位于原音频内，且在先前的已确认歌词之后、下一重复段之前")
        excluded = p.studio.get("excluded_spans", [])
        if any(s["start_ms"] <= start and end <= s["end_ms"] for s in excluded):
            raise HTTPException(422, "搜索范围完全位于排除区间内")
        if any(t["start_ms"] < start or t["end_ms"] > end for lid in ids if (t := edits.get(lid, {}).get("vocal"))):
            raise HTTPException(422, "新的搜索范围必须包含重复段内所有已确认歌词")
        for anchor in (settings.first_anchor_ms, settings.last_anchor_ms):
            if anchor is None:
                continue
            if not start <= anchor < end or any(s["start_ms"] <= anchor < s["end_ms"] for s in excluded):
                raise HTTPException(422, "起唱锚点必须位于搜索范围内，并避开排除区间")
        first = settings.first_anchor_ms
        last = settings.last_anchor_ms
        first = edits.get(ids[0], {}).get("vocal", {}).get("start_ms", first)
        last = edits.get(ids[-1], {}).get("vocal", {}).get("start_ms", last)
        if (settings.last_anchor_ms is not None and len(ids) == 1) or (
            len(ids) > 1 and first is not None and last is not None and first >= last
        ):
            raise HTTPException(422, "末句起唱必须晚于首句；单句只需设置首句锚点")

    @app.put("/api/studio/{pid}/repeats/{rid}")
    def change_repeat(pid: str, rid: str, body: RepeatSettings):
        h = studio_project(pid)
        with h.lock:
            no_jobs(pid, "修改重复段")
            repeats, index = find_repeat(h.project, rid)
            current = repeats[index]
            validate_repeat_settings(h.project, repeats, index, body)
            settings = body.model_dump()
            if any(current.get(k) != v for k, v in settings.items()):
                current["previous_settings"] = {k: current.get(k) for k in (*settings, "revision")}
                current.update(settings, revision=uuid4().hex)
                h.save()
        return get_studio(pid)

    @app.post("/api/studio/{pid}/repeats/{rid}/undo")
    def undo_repeat_settings(pid: str, rid: str):
        h = studio_project(pid)
        with h.lock:
            no_jobs(pid, "撤销重复段修改")
            repeats, index = find_repeat(h.project, rid)
            current = repeats[index]
            previous = current.get("previous_settings")
            if previous is None:
                raise HTTPException(409, "没有可撤销的范围或锚点修改")
            body = RepeatSettings.model_validate({k: v for k, v in previous.items() if k != "revision"})
            validate_repeat_settings(h.project, repeats, index, body)
            current.update(current.pop("previous_settings"))
            h.save()
        return get_studio(pid)

    @app.delete("/api/studio/{pid}/repeats/{rid}")
    def undo_repeat_append(pid: str, rid: str):
        h = studio_project(pid)
        with h.lock:
            no_jobs(pid, "撤销追加")
            p = h.project
            repeats, index = find_repeat(p, rid)
            ids = set(repeats[index]["line_ids"])
            if index != len(repeats) - 1 or any(p.studio["edits"].get(lid, {}).get("vocal") for lid in ids):
                raise HTTPException(409, "只可以撤销最后追加且尚无已确认歌词的重复段")
            repeats.pop()
            p.lyrics.lines = [line for line in p.lyrics.lines if line.id not in ids]
            for lid in ids:
                p.studio["ja_text"].pop(lid, None)
                p.studio["edits"].pop(lid, None)
            S.refresh_staleness(p)
            h.save()
        return get_studio(pid)

    @app.put("/api/studio/{pid}/style")
    def project_style(pid: str, body: StyleSource):
        style = body.model_dump()
        parse_style(style)
        h = studio_project(pid)
        with h.lock:
            h.project.studio.update(style)
            h.save()
        return {"ok": True}

    @app.get("/api/studio/{pid}/style")
    def current_style(pid: str):
        return StyleSource.model_validate(studio_project(pid).project.studio)

    @app.put("/api/studio/{pid}/style/preset/{key}")
    def apply_preset(pid: str, key: str):
        return project_style(pid, StyleSource.model_validate(load_preset(key)))

    @app.put("/api/studio/{pid}/mode")
    def set_mode(pid: str, body: Mode):
        h = studio_project(pid)
        with h.lock:
            no_jobs(pid, "切换模式")
            p = h.project
            if body.mode == "lrc":
                if body.lrc is not None:
                    try:
                        updated, warnings = attach_lrc(p.lyrics, p.studio.get("ja_text", {}), body.lrc)
                    except ValueError as exc:
                        raise HTTPException(422, str(exc)) from exc
                    p.lyrics, p.calibration = updated, Calibration()
                    p.studio["lrc_warnings"] = warnings
                elif not any(line.imported_start_ms is not None for line in p.lyrics.lines):
                    raise HTTPException(422, "请先导入同版本 LRC")
            S.update_settings(h, mode=body.mode)
        return get_studio(pid)

    @app.post("/api/studio/{pid}/calibrate")
    def calibrate(pid: str, body: Calibrate):
        h = studio_project(pid)
        with h.lock:
            no_jobs(pid, "保存首音校准")
            p = h.project
            if p.mode != "lrc":
                raise HTTPException(422, "仅 LRC 模式需要首音校准")
            if body.action in {"mark", "check"}:
                if body.marked_ms is None or not 0 <= body.marked_ms < p.asset("original").duration_ms:
                    raise HTTPException(422, "标记必须位于原始音频范围内")
                if not any(line.id == body.line_id and line.imported_start_ms is not None for line in p.lyrics.lines):
                    raise HTTPException(422, "请选择有 LRC 锚点的歌词行")
                if body.action == "check" and not p.calibration.confirmed:
                    raise HTTPException(422, "请先完成首音校准")
            S.calibration_op(h, body.action.replace("_", "-"), line_id=body.line_id, marked_ms=body.marked_ms)
        return get_studio(pid)

    @app.put("/api/studio/{pid}/readings/{line_id}/{segment_id}")
    def update_reading(pid: str, line_id: str, segment_id: str, body: Reading):
        h = studio_project(pid)
        with h.lock:
            no_jobs(pid, "保存日语读音")
            try:
                S.set_segment_reading(h, line_id, segment_id, body.reading.strip())
            except S.ServiceError as exc:
                raise HTTPException(422, str(exc)) from exc
        return get_studio(pid)

    @app.post("/api/studio/{pid}/align")
    def align(pid: str, body: RunAlignment):
        h = studio_project(pid)
        jm = app.state.jobs
        with h.lock:
            no_jobs(pid, "开始对齐")
            p = h.project
            repeats = p.studio.get("repeats", [])
            repeat = next((r for r in repeats if r["id"] == body.repeat_id), None) if body.repeat_id else next(
                (r for r in repeats if body.line_id in r["line_ids"]), None)
            if body.repeat_id and repeat is None:
                raise HTTPException(404, "找不到重复段")
            if p.mode == "lrc" and not p.calibration.confirmed and repeat is None and body.window is None:
                raise HTTPException(422, "请先完成 LRC 首音校准")
            line_ids = [body.line_id] if body.line_id else None
            if body.repeat_id and body.line_id and body.line_id not in repeat["line_ids"]:
                raise HTTPException(422, "该歌词不在所选重复段中")
            if body.line_id and not any(line.id == body.line_id for line in p.lyrics.lines):
                raise HTTPException(404, "找不到歌词行")
            if body.line_id and p.studio["edits"].get(body.line_id, {}).get("locked"):
                raise HTTPException(409, "请先解锁本句，再重新对齐")
            if body.audio_role == "vocals" and not S.stems_current(p):
                raise HTTPException(400, "请先分离人声")
            confirmed = {lid for lid, edit in p.studio["edits"].items() if edit.get("vocal")}
            appended = {lid for r in repeats for lid in r["line_ids"]}
            scope = (repeat["start_ms"], repeat["end_ms"]) if repeat else None
            omit = ({line.id for line in p.lyrics.lines} - set(repeat["line_ids"])) if repeat else appended
            hints = repeat_hints(repeat, p.studio["edits"]) if repeat else None
            revision = repeat.get("revision") if repeat else None
            if body.window is not None:
                a, b = body.window.start_ms, body.window.end_ms
                if not body.line_id or not 0 <= a < b <= p.asset("original").duration_ms:
                    raise HTTPException(422, "请为本句拖选原音频内的搜索区间")
                if scope and (a < scope[0] or b > scope[1]):
                    raise HTTPException(422, "请在该重复段内部拖选搜索区间")
                if any(s["start_ms"] <= a and b <= s["end_ms"] for s in p.studio.get("excluded_spans", [])):
                    raise HTTPException(422, "选区完全位于排除区间，请重新拖选")
                scope, hints = (a, b), None
                omit = {line.id for line in p.lyrics.lines if line.id != body.line_id}
            if repeat and not body.line_id:
                line_ids = [lid for lid in (line_ids or repeat["line_ids"]) if lid not in confirmed]
                if not line_ids:
                    raise HTTPException(422, "所选歌词已确认，无需重新对齐")
            elif repeats and line_ids is None:
                line_ids = [line.id for line in p.lyrics.sung_lines() if line.id not in appended and line.id not in confirmed]
                if not line_ids:
                    raise HTTPException(422, "正歌已确认。追加歌词请使用「对齐此重复段」")

            def run(job):
                from .studio_models import posterior_onsets

                set_progress = progress_setter(job)
                result = S.run_align(h, line_ids=line_ids, audio_role=body.audio_role,
                                     scope_ms=scope, omit_line_ids=omit, onset_hints=hints,
                                     cancel=job.cancel_token,
                                     progress=lambda f, msg: set_progress(f * (0.65 if body.qwen else 1), msg))
                refinements = posterior_onsets(h, result)
                if refinements or body.line_id or repeat:
                    with h.lock:
                        if repeat:
                            result.stats["studio_repeat_revision"] = revision
                        if body.line_id:
                            result.stats["studio_line_rerun"] = body.line_id
                            if body.window is not None:
                                result.stats["studio_selected_window"] = scope
                        if refinements:
                            h.project.studio.setdefault("refinements", {})[result.id] = refinements
                        h.save()
                if body.qwen:
                    from .studio_models import check_qwen

                    check = check_qwen(h, result, job.cancel_token,
                                       lambda f, msg: set_progress(0.65 + f * 0.35, msg))
                    with h.lock:
                        h.project.studio.setdefault("checks", {})[result.id] = check
                        h.save()
                return {"result_id": result.id, "line_id": body.line_id}

            return jm.submit("align", run, project_id=pid).to_dict()

    @app.post("/api/studio/{pid}/separate")
    def separate(pid: str, body: Separate):
        from ..audio.separation import get_preset, models_dir

        h = studio_project(pid)
        jm = app.state.jobs
        with h.lock:
            no_jobs(pid, "开始分离")
            if not (models_dir() / get_preset(body.preset).model_filename).is_file():
                raise HTTPException(422, "该分离模型还未部署，请先离线准备模型权重")

            def run(job):
                return S.run_separation(h, body.preset, cancel=job.cancel_token, progress=progress_setter(job))

            return jm.submit("separate", run, project_id=pid).to_dict()

    @app.get("/api/studio/{pid}/spectrum.png")
    def spectrum(pid: str, role: Literal["original", "vocals"], start: int, end: int):
        import numpy as np
        import soundfile as sf
        from PIL import Image

        h = studio_project(pid)
        with h.lock:
            asset = h.project.asset(role)
            if not asset or (role == "vocals" and not S.stems_current(h.project)):
                raise HTTPException(404, "找不到音轨")
            if not 0 <= start < end <= asset.duration_ms or end - start > 30000:
                raise HTTPException(400, "频谱区间必须在音轨内且不超过 30 秒")
            if asset.origin_offset_samples != 0:
                raise HTTPException(422, "该人声音轨的原点存在偏移")
            path = S.asset_path(h, asset)
            with sf.SoundFile(path) as source:
                first = start * source.samplerate // 1000
                last = (end * source.samplerate + 999) // 1000
                source.seek(first)
                signal = source.read(last - first, dtype="float32", always_2d=True).mean(axis=1)
                sr = source.samplerate
        n_fft = 2048
        padded = np.pad(signal, (n_fft // 2, n_fft // 2))
        centers = np.linspace(0, len(signal), num=900, endpoint=False).astype(int)
        frames = np.lib.stride_tricks.sliding_window_view(padded, n_fft)[centers]
        power = np.abs(np.fft.rfft(frames * np.hanning(n_fft)))[:, :max(2, min(1025, 8000 * n_fft // sr))]
        db = 20 * np.log10(np.maximum(power / (n_fft / 4), 1e-5))
        level = np.clip((db + 80) / 75, 0, 1).T[::-1]
        rgb = np.stack([level ** 1.8, level, np.sqrt(level) * (1 - level * 0.45)], axis=-1)
        image = io.BytesIO()
        Image.fromarray((rgb * 255).astype("uint8")).resize((900, 120), Image.Resampling.BILINEAR).save(image, "PNG")
        return Response(image.getvalue(), media_type="image/png")

    @app.put("/api/studio/{pid}/lines/{lid}")
    def edit_line(pid: str, lid: str, body: Edit):
        h = studio_project(pid)
        with h.lock:
            no_jobs(pid, "保存时间")
            p = h.project
            if not any(ln.id == lid for ln in p.lyrics.lines):
                raise HTTPException(404, "歌词行不存在")
            edit = p.studio["edits"].get(lid, {}).copy()
            time = body.time
            if body.track == "vocal" and edit.get("locked"):
                if body.locked is not False:
                    raise HTTPException(409, "请先解锁演唱时间")
                # An unlock request can only keep the saved interval.
                if (time.model_dump() if time else None) != edit.get("vocal"):
                    raise HTTPException(409, "请先解锁，再调整演唱时间")
            if time:
                if not 0 <= time.start_ms < time.end_ms <= p.asset("original").duration_ms:
                    raise HTTPException(400, "时间必须位于原音频范围内，且结束晚于开始")
                if body.track == "display" and (not edit.get("vocal") or not isinstance(time, Display)
                        or time.fade_in_ms + time.fade_out_ms > time.end_ms - time.start_ms):
                    raise HTTPException(400, "请先确认演唱时间，淡入和淡出之和不能超过显示时长")
                if body.track == "vocal" and isinstance(time, Display):
                    raise HTTPException(400, "演唱时间只包含开始与结束")
                edit[body.track] = time.model_dump()
            else:
                edit.pop(body.track, None)
                if body.track == "vocal":
                    edit.pop("display", None)
                    edit["locked"] = False
            if body.track == "vocal" and time and body.locked is not None:
                edit["locked"] = body.locked
            p.studio["edits"][lid] = edit
            h.save()
        return get_studio(pid)

    def export_data(h: S.ProjectHandle, include_candidates: bool = False):
        with h.lock:
            vocal, display, review, results = timelines(h, include_candidates)
            settings = h.project.studio
            template = Template.parse(settings["template"], settings.get("ja_style", ""), settings.get("zh_style", ""))
            original = h.project.asset("original")
            base = {"timebase": "original WAV, ms, [start, end)", "audio_sha256": original.sha256,
                    "sample_rate": original.sample_rate, "num_samples": original.num_samples}
            return template, display, {
                "vocal_timeline.json": {**base, "lines": vocal},
                "subtitle_timeline.json": {**base, "lines": display},
                "alignment_results.json": {**base, "lines": review,
                                           "excluded_spans": settings.get("excluded_spans", []),
                                           "repeats": settings.get("repeats", []),
                                           "reading_segments": {line.id: [segment.model_dump(mode="json")
                                                                          for segment in line.segments]
                                                                for line in h.project.lyrics.lines},
                                           "auxiliary_results": {r.id: settings["checks"][r.id] for r in results
                                                                 if r.id in settings.get("checks", {})},
                                           "results": [r.model_dump(mode="json") for r in results]},
            }

    @app.get("/api/studio/{pid}/{name}.json")
    def export_json(pid: str, name: Literal["vocal_timeline", "subtitle_timeline", "alignment_results"],
                    include_candidates: bool = False):
        _, _, data = export_data(studio_project(pid), include_candidates)
        return data[name + ".json"]

    def render_frame(template: Template, ass: str, ms: int) -> bytes:
        try:
            size = template.size
            ratio = min(1, 1920 / size[0], 1080 / size[1])
            canvas = tuple(max(2, round(n * ratio / 2) * 2) for n in size)
            return preview_png(ass, max(0, ms), canvas, filter_events=False)
        except RenderError as exc:
            raise HTTPException(422, str(exc)) from exc

    @app.get("/api/studio/{pid}/preview.png")
    def preview(pid: str, ms: int, line_id: str | None = None, start: int | None = None, end: int | None = None,
                fade_in: int | None = None, fade_out: int | None = None):
        template, cues, data = export_data(studio_project(pid))
        if line_id is not None:
            reference = data["vocal_timeline.json"]
            duration = round(reference["num_samples"] * 1000 / reference["sample_rate"])
            row = next((line for line in reference["lines"] if line["id"] == line_id), None)
            if row is None or start is None or end is None or not 0 <= start < end <= duration:
                raise HTTPException(422, "预览时间无效")
            if fade_in is None and fade_out is None:
                timing = display_span({**row, "start_ms": start, "end_ms": end}, duration + 60, duration)
            elif fade_in is not None and fade_out is not None and min(fade_in, fade_out) >= 0 and fade_in + fade_out <= end - start:
                timing = dict(start_ms=start, end_ms=end, fade_in_ms=fade_in, fade_out_ms=fade_out)
            else:
                raise HTTPException(422, "预览的淡入和淡出之和不能超过字幕显示时长")
            cues = [{**row, **timing}]
            ms = max(timing["start_ms"], min(ms, timing["end_ms"] - 1))
        if not cues:
            raise HTTPException(422, "请先确认至少一句演唱时间")
        png = render_frame(template, template.render(cues), ms)
        return Response(png, media_type="image/png", headers={"Cache-Control": "no-store"})

    def render_export(pid: str, include_candidates: bool):
        template, cues, data = export_data(studio_project(pid), include_candidates)
        if not cues:
            raise HTTPException(422, "没有可导出的字幕时间。请先运行对齐或确认至少一句。")
        ass = template.render(cues)
        draft = any(row["status"] != "confirmed" for row in data["vocal_timeline.json"]["lines"])
        if draft:
            ass = "; Lyrics Studio preview: timing review is incomplete.\n" + ass
        first = cues[0]
        render_frame(template, ass, (first["start_ms"] + first["end_ms"]) // 2)
        return ass.encode("utf-8-sig"), data, "preview.ass" if draft else "final.ass"

    @app.get("/api/studio/{pid}/export-check")
    def export_check(pid: str, include_candidates: bool = True):
        h = studio_project(pid)
        with h.lock:
            vocal, cues, review, _ = timelines(h, include_candidates)
            return check_export(vocal, cues, review, h.project.studio.get("repeats", []),
                                h.project.asset("original").duration_ms)

    @app.get("/api/studio/{pid}/export.ass")
    def export_ass(pid: str, include_candidates: bool = True):
        ass, _, filename = render_export(pid, include_candidates)
        return Response(ass, media_type="text/plain; charset=utf-8",
                        headers={"Content-Disposition": f'attachment; filename="{filename}"'})

    @app.get("/api/studio/{pid}/export.zip")
    def export(pid: str, include_candidates: bool = True):
        ass, data, filename = render_export(pid, include_candidates)
        archive = io.BytesIO()
        with ZipFile(archive, "w", ZIP_DEFLATED) as z:
            z.writestr(filename, ass)
            for name, payload in data.items():
                z.writestr(name, json.dumps(payload, ensure_ascii=False, indent=2, allow_nan=False))
        return Response(archive.getvalue(), media_type="application/zip",
                        headers={"Content-Disposition": 'attachment; filename="LyricsStudio.zip"'})
