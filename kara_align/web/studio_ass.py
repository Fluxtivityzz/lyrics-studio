"""Import human-edited bilingual text and render it with an ASS template."""

from __future__ import annotations

import re
from bisect import bisect_left
from dataclasses import dataclass


def lyric_pairs(text: str, layout: str, header_lines: int = 0) -> list[tuple[str, str]]:
    rows = [line for line in text.splitlines() if line.strip()]
    rows = rows[header_lines:]
    if layout == "tsv":
        pairs = [row.split("\t") for row in rows]
    elif layout in {"ja-zh", "zh-ja"}:
        if len(rows) % 2:
            raise ValueError("交替格式需要偶数行非空文本，每句包含日语和中文各一行")
        pairs = [rows[i:i + 2][::1 if layout == "ja-zh" else -1] for i in range(0, len(rows), 2)]
    else:
        raise ValueError("未知歌词格式")
    if not pairs or any(len(pair) != 2 or not all(x.strip() for x in pair) for pair in pairs):
        raise ValueError("每句必须包含日语歌词和中文翻译")
    if any(any(c in x for c in "{}\\") for pair in pairs for x in pair):
        raise ValueError("歌词含 ASS 控制字符（反斜杠或花括号），请检查源文本")
    return [(ja, zh) for ja, zh in pairs]


TOKENS = ("{{ja}}", "{{zh}}")


def without_ass_title(text: str) -> str:
    """Remove only the Title field in Script Info, preserving the source formatting."""
    section = ""
    lines = []
    for line in text.splitlines(keepends=True):
        clean = line.lstrip("\ufeff").strip().casefold()
        if clean.startswith("[") and clean.endswith("]"):
            section = clean
        key, sep, _ = clean.partition(":")
        if section == "[script info]" and sep and key.strip() == "title":
            continue
        lines.append(line)
    return "".join(lines)


@dataclass(frozen=True)
class Template:
    lines: list[str]
    prototypes: dict[int, list[str]]
    start: int
    end: int
    size: tuple[int, int]

    @classmethod
    def parse(cls, text: str, ja_style: str = "", zh_style: str = "") -> Template:
        lines = without_ass_title(text).splitlines()
        section = ""
        fields: list[str] = []
        style_fields: list[str] = []
        styles: set[str] = set()
        prototypes: dict[int, list[str]] = {}
        sizes: dict[str, int] = {}
        for i, line in enumerate(lines):
            clean = line.lstrip("\ufeff").strip()
            if clean.startswith("[") and clean.endswith("]"):
                section = clean.lower()
            key, sep, value = line.partition(":")
            if not sep:
                continue
            key = key.strip().lower()
            if section == "[script info]" and key in {"playresx", "playresy"}:
                sizes[key] = int(value)
            elif section == "[v4+ styles]":
                if key == "format":
                    style_fields = [x.strip().lower() for x in value.split(",")]
                if key == "style" and "name" in style_fields:
                    row = value.split(",")
                    if len(row) == len(style_fields):
                        styles.add(row[style_fields.index("name")].strip())
            elif section == "[events]" and key == "format":
                if fields:
                    raise ValueError("ASS 模板需要唯一的 Events Format")
                fields = [x.strip().lower() for x in value.split(",")]
            elif section == "[events]" and key == "dialogue":
                row = value.split(",", len(fields) - 1)
                if len(row) != len(fields) or not fields or fields[-1] != "text" or "style" not in fields:
                    raise ValueError("ASS 模板的 Dialogue 与 Events Format 不匹配")
                prototypes[i] = row
        if not {"start", "end", "style", "text"}.issubset(fields) or fields[-1] != "text" or len(set(fields)) != len(fields):
            raise ValueError("ASS 模板需要有效的 Events Format，Text 必须位于末尾")
        marked = [row for row in prototypes.values() if any(token in row[-1] for token in TOKENS)]
        if not marked and not ja_style and not zh_style:
            examples = {row[fields.index("style")].strip() for row in prototypes.values()}
            ja_style = "Original" if "Original" in examples else ""
            zh_style = "Chinese" if "Chinese" in examples else ""
        if not marked and ja_style and zh_style and ja_style != zh_style:
            for token, style in zip(TOKENS, (ja_style, zh_style)):
                row = next((r for r in prototypes.values() if r[fields.index("style")].strip() == style), None)
                if row is None:
                    raise ValueError(f"ASS 模板没有样式 {style} 的示例 Dialogue")
                # An inline tag between multiple text runs can change bilingual layout. It requires
                # an explicit placeholder so the author's placement is preserved exactly.
                prefix = re.match(r"(?:\{[^{}]*\})*", row[-1]).group()
                visible = row[-1][len(prefix):]
                if re.search(r"[{}]|\\[Nnh]", visible):
                    raise ValueError(f"样式 {style} 的示例含内联排版，请用 {token} 标记歌词位置")
                row[-1] = prefix + token
                marked.append(row)
        if any(sum(row[-1].count(token) for row in marked) != 1 for token in TOKENS):
            raise ValueError("无法识别双语排版。请在「ASS 模板排版」里为日语和中文各选一个示例样式，或使用带 {{ja}} / {{zh}} 的模板。")
        for row in marked:
            if row[fields.index("style")].strip() not in styles:
                raise ValueError("ASS 示例 Dialogue 引用了未定义的 Style")
            override = re.findall(r"\{([^{}]*)\}", re.sub(r"\{\{(?:ja|zh)\}\}", "", row[-1]))
            if any(re.search(r"\\k[fot]?\s*\d", block, re.I) for block in override):
                raise ValueError("ASS 示例 Dialogue 包含卡拉 OK 效果，请移除该效果")
        size = sizes.get("playresx", 384), sizes.get("playresy", 288)
        if not all(1 <= n <= 16384 for n in size):
            raise ValueError("ASS 模板分辨率不合法")
        return cls(lines, prototypes, fields.index("start"), fields.index("end"), size)

    def render(self, cues: list[dict]) -> str:
        events = list(zip(cues, ass_cue_timings(cues), strict=True))
        output = []
        for i, line in enumerate(self.lines):
            row = self.prototypes.get(i)
            if row is None:
                output.append(line)
                continue
            if not any(token in row[-1] for token in TOKENS):
                continue  # example dialogue is replaced by the project lyrics
            for cue, (ass_start, ass_end, fade_in, fade_out) in events:
                values = row.copy()
                values[self.start] = ass_time(ass_start)
                values[self.end] = ass_time(ass_end)
                payload = row[-1]
                payload = re.sub(r"\{([^{}]*)\}", strip_fade, payload)
                payload = re.sub(r"\{\{(ja|zh)\}\}", lambda m: cue[m[1]], payload)
                values[-1] = rf"{{\fad({fade_in},{fade_out})}}" + payload
                output.append("Dialogue:" + ",".join(values))
        return "\n".join(output) + "\n"


def ass_cue_timings(cues: list[dict]) -> list[tuple[int, int, int, int]]:
    """Return the written start/end in ASS ticks and fades in milliseconds."""
    starts = sorted(cue["start_ms"] for cue in cues)
    timings = []
    for cue in cues:
        start, end = cue["start_ms"], cue["end_ms"]
        ass_start, ass_end = start // 10, (end + 9) // 10
        following = bisect_left(starts, end)
        if following < len(starts):
            # A gap shorter than an ASS tick must not turn into an overlap.
            ass_end = max(ass_start + 1, min(ass_end, starts[following] // 10))
        fade_in = min(cue["fade_in_ms"], (ass_end - ass_start) * 10)
        fade_out = min(cue["fade_out_ms"], (ass_end - ass_start) * 10 - fade_in)
        timings.append((ass_start, ass_end, fade_in, fade_out))
    return timings


def strip_fade(match: re.Match) -> str:
    value = re.sub(r"\\(?:fad|fade)\([^)]*\)", "", match[1], flags=re.I)
    return "{" + value + "}" if value else ""


def ass_time(cs: int) -> str:
    return f"{cs // 360000}:{cs // 6000 % 60:02}:{cs // 100 % 60:02}.{cs % 100:02}"


READING = re.compile(r"[一-龯々〆]+(?:\(([ぁ-ゖァ-ヺー]+)\)|（([ぁ-ゖァ-ヺー]+)）)")


def alignment_text(text: str) -> str:
    """Use explicit kana glosses only as the model's input."""
    return READING.sub(lambda match: match[1] or match[2], text)
