"""Local Qwen checks on windows located by the singing-specific CTC pass."""

from __future__ import annotations

from functools import lru_cache
from math import isfinite

import numpy as np

from .. import service as S
from ..align.backends.wav2vec2_ctc import resolve_device
from ..align.emission_cache import EmissionCache, emission_cache_key
from ..project.store import cache_dir, models_dir
from ..timebase import ms_to_samples, samples_to_ms


QWEN_ALIGNER = "Qwen/Qwen3-ForcedAligner-0.6B"
QWEN_ASR = "Qwen/Qwen3-ASR-1.7B"
SAMPLE_RATE = 16000


def local_model(repo: str) -> tuple[str, str]:
    cache = models_dir("qwen") / ("models--" + repo.replace("/", "--"))
    ref = cache / "refs" / "main"
    if not ref.is_file():
        raise S.ServiceError(f"本地尚未部署 {repo}")
    revision = ref.read_text(encoding="ascii").strip()
    if len(revision) != 40 or any(ch not in "0123456789abcdef" for ch in revision):
        raise S.ServiceError(f"本地模型版本记录无效：{repo}")
    path = cache / "snapshots" / revision
    if not (path / "config.json").is_file():
        raise S.ServiceError(f"本地模型缓存不完整：{repo}")
    return str(path), revision


@lru_cache(maxsize=1)
def forced_aligner(path: str, device: str):
    import torch
    from qwen_asr import Qwen3ForcedAligner

    dtype = torch.bfloat16 if device.startswith("cuda") else torch.float32
    model = Qwen3ForcedAligner.from_pretrained(path, dtype=dtype, device_map=device, local_files_only=True)
    model.model.eval()
    # qwen-asr 0.0.6 repairs nonmonotonic timestamps by interpolating or copying neighbors.
    # Keep the raw predictions and flag unusable intervals instead.
    model.aligner_processor.fix_timestamp = lambda values: values
    return model


def onset_evidence(audio: np.ndarray, origin: int, start: int) -> dict | None:
    """Report a nearby spectral rise only if it is distinct from the surrounding activity."""
    center = ms_to_samples(start, SAMPLE_RATE) - origin
    lo, hi = max(0, center - 4800), min(len(audio), center + 4800)
    window, hop = 400, 80
    if hi - lo < window + 3 * hop:
        return None
    frames = np.lib.stride_tricks.sliding_window_view(audio[lo:hi], window)[::hop]
    spectrum = np.abs(np.fft.rfft(frames * np.hanning(window)))[:, 3:115]
    flux = np.maximum(0, np.diff(np.log1p(spectrum), axis=0)).mean(axis=1)
    positions = lo + (np.arange(len(flux)) + 1) * hop + window // 2
    nearby = np.flatnonzero(np.abs(positions - center) <= 1600)
    if not len(nearby):
        return None
    best = nearby[np.argmax(flux[nearby])]
    baseline = max(0.002, float(np.median(flux)))
    strength = float(flux[best]) / baseline
    if strength < 2.5:
        return None
    return {"time_ms": samples_to_ms(positions[best] + origin, SAMPLE_RATE), "flux_ratio": round(strength, 2)}


def posterior_onsets(h: S.ProjectHandle, result) -> dict:
    """Check the first CTC token's posterior before the decoded start on the vocal stem."""
    role = result.snapshot.audio_role
    asset = h.project.asset(role)
    if role != "vocals" or asset is None:
        return {}
    info = result.backend
    key = emission_cache_key(asset.sha256, role, asset.origin_offset_samples, info, result.config.chunk_s,
                             result.config.context_s, f"resample_poly->{info.sample_rate}")
    emission = EmissionCache(cache_dir("emissions")).get(key)
    if emission is None:
        return {}
    fm = emission.frame_map
    first_tokens = {}
    for unit in result.units:
        if unit.acoustic_tokens:
            token = unit.acoustic_tokens[0]
            if unit.line_id not in first_tokens or token.start_ms < first_tokens[unit.line_id].start_ms:
                first_tokens[unit.line_id] = token
    previous_end = 0
    candidates = {}
    for line in result.lines:
        token = first_tokens.get(line.line_id)
        bound = previous_end
        if line.end_ms is not None:
            previous_end = line.end_ms
        if line.status != "ok" or line.start_ms is None or line.end_ms is None:
            continue
        candidate = {"start_ms": line.start_ms, "end_ms": line.end_ms, "status": "ok",
                     "adjusted": False, "issues": []}
        candidates[line.line_id] = candidate
        if token is None or line.audio_role not in (None, role):
            continue
        point = round(fm.ms_to_frame(token.start_ms))
        lo = max(0, point - 5)
        scores = emission.logp[lo:point + 3]
        if len(scores) < 2:
            continue
        probs = np.exp(scores[:, token.token_id])
        blank = np.exp(scores[:, emission.blank_id])
        threshold = max(0.15, float(max(probs)) * 0.25)
        for j in range(len(scores) - 1):
            start = fm.frame_start_ms(lo + j)
            if start >= line.start_ms:
                break
            strength = float(min(probs[j:j + 2]))
            if start >= bound and strength >= threshold and max(blank[j:j + 2]) < 0.88:
                candidate.update(start_ms=start, adjusted=True, raw_start_ms=line.start_ms,
                                 token_id=token.token_id, posterior_floor=round(strength, 4))
                break
    return candidates


def check_qwen(h, primary, cancel, progress) -> dict:
    path, revision = local_model(QWEN_ALIGNER)
    device = resolve_device(primary.config.device)
    progress(0.0, "加载 Qwen3 强制对齐模型")
    model = forced_aligner(path, device)
    role = primary.snapshot.audio_role
    asset = h.project.asset(role)
    audio = S._load_for_backend(h, asset, SAMPLE_RATE)
    origin = round(asset.origin_offset_samples * SAMPLE_RATE / asset.sample_rate)
    duration = h.project.asset("original").duration_ms
    lines = {line.id: line for line in h.project.lyrics.lines}
    blocked = {issue.line_id for issue in primary.issues if issue.code in {"order_conflict", "boundary_conflict"}}
    timing = [line for line in primary.lines if line.status == "ok" and line.line_id not in blocked
              and line.start_ms is not None and line.end_ms is not None and line.end_ms > line.start_ms]
    timing.sort(key=lambda line: line.start_ms)
    jobs, candidates = [], {}
    for i, line in enumerate(timing):
        start, end = line.start_ms, line.end_ms
        previous = timing[i - 1].end_ms if i else 0
        following = timing[i + 1].start_ms if i + 1 < len(timing) else duration
        left = max(0, start - 650, min(start - 180, (previous + start) // 2))
        right = min(duration, end + 650, max(end + 180, (end + following) // 2))
        lo = max(0, ms_to_samples(left, SAMPLE_RATE) - origin)
        hi = min(len(audio), ms_to_samples(right, SAMPLE_RATE) - origin)
        if 3200 <= hi - lo <= 25 * SAMPLE_RATE:
            jobs.append((line, lo, hi, lines[line.line_id].text))
    for idx in range(0, len(jobs), 4):
        cancel.check()
        batch = jobs[idx:idx + 4]
        outputs = model.align(audio=[(audio[lo:hi], SAMPLE_RATE) for _, lo, hi, _ in batch],
                              text=[text for _, _, _, text in batch], language="Japanese")
        for (line, lo, hi, _), output in zip(batch, outputs, strict=True):
            base = samples_to_ms(lo + origin, SAMPLE_RATE)
            limit = samples_to_ms(hi + origin, SAMPLE_RATE)
            words = [{"text": item.text, "start_ms": base + round(item.start_time * 1000),
                      "end_ms": base + round(item.end_time * 1000)} for item in output
                     if isfinite(item.start_time) and isfinite(item.end_time)]
            valid = bool(words) and len(words) == len(output.items) and all(
                base <= item["start_ms"] <= item["end_ms"] <= limit and
                (j == 0 or words[j - 1]["end_ms"] <= item["start_ms"]) for j, item in enumerate(words))
            valid = valid and words[0]["start_ms"] < words[-1]["end_ms"]
            flags = []
            start = words[0]["start_ms"] if valid else None
            end = words[-1]["end_ms"] if valid else None
            if not valid:
                flags.append("qwen_invalid_raw_timestamps")
            elif start - base < 40 or limit - end < 40:
                flags.append("qwen_window_edge")
            elif abs(start - line.start_ms) > 100 or abs(end - line.end_ms) > 180:
                flags.append("model_boundary_disagreement")
            if valid and any(item["start_ms"] == item["end_ms"] for item in words):
                flags.append("qwen_zero_duration_word")
            candidates[line.line_id] = {
                "start_ms": start, "end_ms": end, "status": "ok" if valid else "failed", "issues": flags,
                "window_ms": [base, limit], "words": words,
                "spectral_onset": onset_evidence(audio, origin, line.start_ms),
            }
        progress(min(1.0, (idx + len(batch)) / len(jobs)), f"Qwen3 复核 {idx + len(batch)} / {len(jobs)}")
    return {"model": QWEN_ALIGNER, "revision": revision, "device": device, "audio_role": role, "lines": candidates}
