# Lyrics Studio Windows x64 便携版

1. 完整解压 ZIP 到当前账户可写的文件夹。
2. 双击文件夹里的 **Lyrics Studio.exe**。原音、对齐、预览和字幕导出在本机完成。
3. 导入 WAV、双语 TXT、ASS 模板。包内示例模板位于 `docs/templates/bilingual.ass`。

便携版内置 Python、WinUI/.NET 运行组件、FFmpeg/libass 和预览字体，解压即可离线手工打轴、预览和导出 ASS。首次需要自动对齐时，关闭 Lyrics Studio，双击同目录的 **Setup-Japanese-Alignment.cmd** 下载 CPU 依赖与日语模型。权重约 1.26 GB，下载完成后可离线使用。[日语模型下载页](https://huggingface.co/NextFire/mms-300m-ForcedAligner-karaoke-ja-Latn/tree/2ab2b5f46539ee284703c281f286b01d2410ee12) · [CUDA、人声分离与 Qwen3 部署指南](https://github.com/Fluxtivityzz/lyrics-studio/blob/main/docs/lyrics-studio-guide.md)

工程与样式预设保存在本目录的 `work`。换版本时可以用 `.lyricsstudio` 工程包迁移，或把原 `work` 目录复制到新解压的目录。

## 组件与许可证

- Lyrics Studio 源码及 MiliKara 上游版权声明见包内 `LICENSE`。
- Python 3.12.16 来自 Astral Python Build Standalone，附带许可证位于 `runtime/python`。[Python 发布来源](https://github.com/astral-sh/python-build-standalone/releases/tag/20261211)
- WinUI/.NET 许可证位于 `licenses/`。Python 依赖的许可证随 `runtime/python/Lib/site-packages` 中对应包发放。[PyTorch CPU 轮子](https://download.pytorch.org/whl/cpu/)
- 内置 FFmpeg 采用 LGPL 版 BtbN Windows x64 构建 `n9.1-34-g0cad0744d7-20261211`。许可证在 `runtime/ffmpeg/LICENSE.txt`。构建选项可从 `runtime/ffmpeg/bin/ffmpeg.exe -buildconf` 查看。[BtbN 构建脚本](https://github.com/BtbN/FFmpeg-Builds) · [对应 FFmpeg 源码](https://github.com/Fluxtivityzz/lyrics-studio/releases/download/v1.3.2/FFmpeg-source.tar.gz)
- 可选下载的日语 MMS 是 NextFire 从 Facebook MMS-300M 微调的日语歌唱对齐模型，遵循 CC BY-NC-SA 4.0。[模型和版本](https://huggingface.co/NextFire/mms-300m-ForcedAligner-karaoke-ja-Latn/tree/2ab2b5f46539ee284703c281f286b01d2410ee12) · [许可全文](https://creativecommons.org/licenses/by-nc-sa/4.0/legalcode)
- Noto 字体遵循 SIL Open Font License，许可文本随 `models/fonts` 附带。
