"""Attach same-version LRC hints to the existing bilingual lyric instances."""

from collections import Counter
import unicodedata

from ..lyrics.lrc import OFFSET_NOTE, parse_lrc
from ..models import Line, LyricsDoc
from .studio_ass import alignment_text


def attach_lrc(doc: LyricsDoc, original: dict[str, str], source: str) -> tuple[LyricsDoc, list[str]]:
    parsed = parse_lrc(source)

    def key(text):
        text = unicodedata.normalize("NFKC", alignment_text(text)).casefold()
        return "".join(c for c in text if not c.isspace() and not unicodedata.category(c).startswith("P"))

    by_key = {}
    starts = Counter(e.time_ms for e in parsed.entries if key(e.text))
    for entry in parsed.entries:
        if normalized := key(entry.text):
            by_key.setdefault(normalized, []).append(entry)
    keys = [key(original.get(line.id, line.text)) for line in doc.lines]
    counts = Counter(keys)
    remaining = {k: iter(entries) for k, entries in by_key.items() if len(entries) == counts[k]}
    matched = [(i, next(remaining[k])) for i, k in enumerate(keys) if k in remaining]
    # Repeated choruses are paired in file order only when occurrence counts agree.
    # A crossing or shared timestamp requires a better source instead of a guessed mapping.
    if any(starts[e.time_ms] > 1 for _, e in matched) or any(
            a.time_ms >= b.time_ms for (_, a), (_, b) in zip(matched, matched[1:])):
        raise ValueError("LRC 句序或时间有冲突，请检查重复副歌及演出版本")
    if not matched:
        raise ValueError("LRC 中没有可唯一对应的日语歌词，请检查是否为同一场演出")

    updated = doc.model_copy(deep=True)
    for line in updated.lines:
        line.imported_start_ms = line.imported_end_ms = None
    for i, entry in matched:
        line: Line = updated.lines[i]
        line.imported_start_ms = entry.time_ms
        line.imported_end_ms = entry.end_ms
    updated.embedded_offset_raw = parsed.offset_raw
    updated.embedded_shift_ms = parsed.embedded_shift_ms
    updated.embedded_offset_note = OFFSET_NOTE
    warnings = list(parsed.warnings)
    if len(matched) != len(keys):
        warnings.append(f"LRC 已匹配 {len(matched)}/{len(keys)} 句。其余句子没有 LRC 锚点，请复核。")
    return updated, warnings
