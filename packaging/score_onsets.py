"""Compare model candidates with independently annotated starts on the same WAV."""

import argparse
import json
from collections import defaultdict
from math import ceil
from pathlib import Path
from statistics import median


def score(reference: dict, prediction: dict) -> dict:
    if not reference.get("audio_sha256") or reference["audio_sha256"] != prediction.get("audio_sha256"):
        raise ValueError("参考轴和对齐报告必须使用同一个 WAV（SHA-256 不一致）")
    gold = reference["lines"]
    test = prediction["lines"]
    if not gold or [row["ja"] for row in gold] != [row["ja"] for row in test]:
        raise ValueError("参考轴与对齐报告的日文歌词和顺序必须一致，包括重复副歌")
    if any(type(row.get("start_ms")) is not int or row["start_ms"] < 0 for row in gold):
        raise ValueError("参考轴每行必须标有实际起唱毫秒")
    count, measurements = len(gold), defaultdict(list)
    for known, found in zip(gold, test, strict=True):
        per_model = {}
        for candidate in found["candidates"]:
            if not candidate.get("full_coverage", True):
                continue
            key = (candidate["model"], candidate["audio_role"])
            # Compare the first full take for each model and role. Local reruns aren't independent tests.
            per_model.setdefault(key, candidate)
        for key, candidate in per_model.items():
            values = measurements[key]
            if candidate["status"] == "ok" and candidate["start_ms"] is not None:
                values.append(abs(known["start_ms"] - candidate["start_ms"]))
    results = []
    for (model, role), values in sorted(measurements.items()):
        values.sort()
        n = len(values)
        p50 = median(values) if n else None
        p95 = values[ceil(n * 0.95) - 1] if n else None
        results.append({"model": model, "audio_role": role, "scored": n, "reference_rows": count,
                        "coverage": n / count, "median_ms": p50, "p95_ms": p95,
                        "target_met_on_this_sample": n > 0 and n == count and p50 <= 50 and p95 <= 150})
    return {"audio_sha256": reference["audio_sha256"], "models": results}


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("reference", type=Path)
    parser.add_argument("alignment_results", type=Path)
    args = parser.parse_args()
    result = score(json.loads(args.reference.read_text(encoding="utf-8-sig")),
                   json.loads(args.alignment_results.read_text(encoding="utf-8-sig")))
    print(json.dumps(result, indent=2, ensure_ascii=False))


if __name__ == "__main__":
    main()
