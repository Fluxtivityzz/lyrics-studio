"""Opt-in installer for the portable Windows Japanese alignment components."""

from __future__ import annotations

import os
from pathlib import Path
import subprocess
import sys


def main() -> None:
    root = Path.cwd()
    if not (root / "runtime/python/python.exe").is_file():
        raise SystemExit("请在 Windows 便携版目录内运行 Setup-Japanese-Alignment.cmd。")

    print("正在安装 CPU 对齐依赖，文件只写入当前便携版目录。", flush=True)
    pip = [sys.executable, "-m", "pip", "install", "--no-compile", "--disable-pip-version-check", "--no-cache-dir"]
    subprocess.run([*pip, "torch==2.11.0+cpu", "--index-url", "https://download.pytorch.org/whl/cpu"], check=True)
    subprocess.run([*pip, "transformers==4.57.6", "fugashi>=1.3", "unidic-lite>=1.0.8",
                    "--index-url", "https://pypi.org/simple"], check=True)

    os.environ["KARA_ALIGN_MODELS"] = str(root / "models")
    os.environ["HF_HOME"] = str(root / ".kara_align/huggingface")
    os.environ["HF_HUB_DISABLE_TELEMETRY"] = "1"
    os.environ["HF_HUB_DISABLE_IMPLICIT_TOKEN"] = "1"
    os.environ.pop("HF_HUB_OFFLINE", None)
    os.environ.pop("TRANSFORMERS_OFFLINE", None)

    from .align.backends.wav2vec2_ctc import DEFAULT_MODEL_ID, DEFAULT_REVISION, load_model

    print(f"正在下载并验证 {DEFAULT_MODEL_ID}。权重约 1.26 GB。", flush=True)
    load_model(DEFAULT_MODEL_ID, DEFAULT_REVISION, "cpu")
    print("日语自动对齐已就绪。重新启动 Lyrics Studio 后即可离线使用。", flush=True)


if __name__ == "__main__":
    main()
