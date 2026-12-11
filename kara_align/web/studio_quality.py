"""Read-only checks for the cues that the current ASS export will write."""

from __future__ import annotations

from bisect import bisect_left
from collections import defaultdict
from unicodedata import east_asian_width

from .studio_ass import ass_cue_timings


MIN_DISPLAY_MS = 1000


def reading_ms(text: str) -> int:
    # Treat the two languages as alternatives. Allow more time per CJK glyph than per Latin letter.
    return 500 + sum(125 if east_asian_width(c) in "WF" else 60 for c in text if c.isalnum())


def overlapping_lines(spans: dict[int, tuple[int, int]]) -> dict[int, list[int]]:
    pairs = defaultdict(list)
    active = []
    for line, (start, end) in sorted(spans.items(), key=lambda item: item[1]):
        active = [(other, stop) for other, stop in active if stop > start]
        for other, _ in active:
            pairs[line].append(other + 1)
            pairs[other].append(line + 1)
        active.append((line, end))
    return pairs


def check_export(vocal: list[dict], cues: list[dict], review: list[dict], repeats: list[dict],
                 duration: int) -> dict:
    indices = {row["id"]: i for i, row in enumerate(vocal)}
    vocal_spans = {i: (row["start_ms"], row["end_ms"]) for i, row in enumerate(vocal)
                   if row["start_ms"] is not None}
    export_times = {indices[c["id"]]: t for c, t in zip(cues, ass_cue_timings(cues), strict=True)}
    display_spans = {i: (a * 10, b * 10) for i, (a, b, _, _) in export_times.items()}
    vocal_overlaps = overlapping_lines(vocal_spans)
    display_overlaps = overlapping_lines(display_spans)
    nearby = sorted(vocal_spans)
    repeat_scopes = {line: (r["start_ms"], r["end_ms"]) for r in repeats for line in r["line_ids"]}
    issues = []

    def add(i: int, kind: str, detail: str, track: str, span: tuple[int | None, int | None]) -> None:
        issues.append(dict(line_id=vocal[i]["id"], line_number=i + 1, kind=kind, detail=detail,
                           track=track, start_ms=span[0], end_ms=span[1]))

    for i, row in enumerate(vocal):
        if i not in export_times:
            check = review[i]
            reason = "当前仅导出已确认时间，本句尚未确认。" if check["suggested"] else "本次没有可导出的时间。"
            options = ([check["suggested"]] if check["suggested"] else []) + check["candidates"]
            for candidate in options:
                start, end = candidate["start_ms"], candidate["end_ms"]
                if start is not None and end is not None and 0 <= start < end <= duration:
                    add(i, "missing", reason + " 跳到模型候选试听。", "vocal", (start, end))
                    break
            else:
                scope = repeat_scopes.get(row["id"])
                lower, upper = scope or (0, duration)
                index = bisect_left(nearby, i)
                previous = vocal_spans[nearby[index - 1]][1] if index else None
                following = vocal_spans[nearby[index]][0] if index < len(nearby) else None
                if previous is not None and lower <= previous < upper:
                    hint, position = "跳到前一条有时间的歌词结束处。", previous
                elif following is not None and lower <= following < upper:
                    hint, position = "跳到后一条有时间的歌词开始处。", following
                elif scope:
                    hint, position = "跳到所属重复段的开头。", lower
                else:
                    hint, position = "目前没有可定位的波形位置。", None
                add(i, "missing", reason + " " + hint, "context", (position, None))
            continue

        for track, label, conflicts, spans in (("display", "导出字幕", display_overlaps, display_spans),
                                               ("vocal", "演唱时间", vocal_overlaps, vocal_spans)):
            if related := conflicts.get(i):
                numbers = "、".join(map(str, sorted(related)[:4]))
                more = f"等 {len(related)} 句" if len(related) > 4 else "句"
                add(i, "overlap", f"{label}与第 {numbers} {more}重叠。", track, spans[i])

        start, end = display_spans[i]
        _, _, fade_in, fade_out = export_times[i]
        span = end - start
        if span < MIN_DISPLAY_MS:
            add(i, "short", f"显示 {span} ms，低于 {MIN_DISPLAY_MS} ms。", "display", (start, end))
        visible = span - fade_in - fade_out
        needed = max(reading_ms(row["ja"]), reading_ms(row["zh"]))
        if visible < needed:
            add(i, "reading", f"扣除淡入淡出后剩 {visible} ms，估计需 {needed} ms。", "display", (start, end))

    return dict(exported_lines=len(cues), total_lines=len(vocal), issues=issues)
