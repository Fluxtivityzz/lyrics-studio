"""Assemble the Windows x64 ZIP from an isolated, prepared Python and FFmpeg runtime."""

import argparse
import hashlib
from pathlib import Path
from shutil import copy2, copytree, ignore_patterns
from zipfile import ZIP_DEFLATED, ZipFile


ROOT = Path(__file__).resolve().parents[2]


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("stage", type=Path, help="Staging directory containing runtime/python")
    parser.add_argument("ffmpeg", type=Path, help="Extracted FFmpeg directory containing bin/ and LICENSE.txt")
    parser.add_argument("output", type=Path, help="Destination ZIP file outside the staging directory")
    args = parser.parse_args()
    stage = args.stage.resolve()
    output = args.output.resolve()
    if output.is_relative_to(stage):
        parser.error("ZIP must be outside the staging directory")
    if not (stage / "runtime/python/python.exe").is_file():
        parser.error("prepare the portable Python runtime before assembling the ZIP")

    def install(source: Path, target: str) -> None:
        dest = stage / target
        dest.parent.mkdir(parents=True, exist_ok=True)
        if source.is_dir():
            copytree(source, dest, dirs_exist_ok=True, ignore=ignore_patterns("__pycache__", "*.pyc"))
        else:
            copy2(source, dest)

    for item in ("Lyrics Studio.exe", "desktop/bin/app", "kara_align", "pyproject.toml", "LICENSE",
                 "models/fonts/NotoSansCJK-Regular.ttc", "models/fonts/LICENSE-NotoSansCJK.txt", "docs/templates/bilingual.ass"):
        install(ROOT / item, item)
    install(ROOT / "packaging/windows/Setup-Japanese-Alignment.cmd", "Setup-Japanese-Alignment.cmd")
    install(ROOT / "docs/windows-package.md", "使用说明.md")
    for item in ("LICENSE.txt", "bin/ffmpeg.exe", "bin/ffprobe.exe"):
        install(args.ffmpeg / item, "runtime/ffmpeg/" + item)

    nuget = ROOT / ".runtime/nuget"
    for package, files in {
        "microsoft.windowsappsdk": ("license.txt",),
        "microsoft.netcore.app.runtime.win-x64": ("LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT"),
        "microsoft.windowsdesktop.app.runtime.win-x64": ("LICENSE",),
    }.items():
        for name in files:
            license_file = sorted((nuget / package).glob("*/" + name))[-1]
            install(license_file, f"licenses/{package}/{name}")

    output.parent.mkdir(parents=True, exist_ok=True)
    with ZipFile(output, "w", ZIP_DEFLATED, compresslevel=3) as archive:
        for path in sorted(stage.rglob("*")):
            relative = path.relative_to(stage)
            if (not path.is_file() or "__pycache__" in relative.parts or path.suffix == ".pyc"
                    or relative.parts[:3] == ("runtime", "python", "Scripts")):
                continue
            archive.write(path, (Path("Lyrics Studio") / relative).as_posix())
    with output.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    output.with_suffix(output.suffix + ".sha256").write_text(f"{digest}  {output.name}\n", encoding="ascii")
    print(f"{output}: {output.stat().st_size:,} bytes\nSHA-256 {digest}")


if __name__ == "__main__":
    main()
