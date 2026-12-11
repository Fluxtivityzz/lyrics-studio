# Lyrics Studio 部署与使用

## Windows 便携版

在 Windows 11 x64 上完整解压便携包，双击 `Lyrics Studio.exe`。包内已有运行环境、FFmpeg 和示例 ASS，软件可直接离线启动并手工打轴。首次需要自动对齐时，关闭程序并运行 `Setup-Japanese-Alignment.cmd`。完成日语 MMS 和 CPU 推理依赖下载后，重新启动即可离线对齐。[下载 Windows x64](https://github.com/Fluxtivityzz/lyrics-studio/releases/latest/download/Lyrics-Studio-Windows-x64.zip) · [便携版说明](windows-package.md)

## 从源码部署

### 准备环境

- Windows 11 x64，安装 Python 3.12 x64 和 .NET 9 SDK x64。[下载 Python](https://www.python.org/downloads/windows/) · [下载 .NET](https://dotnet.microsoft.com/download/dotnet/9.0)
- 安装带 libass 的 FFmpeg，并把 `ffmpeg.exe` 和 `ffprobe.exe` 所在目录加入 `PATH`。运行 `ffmpeg -hide_banner -filters | Select-String 'subtitles'` 检查字幕滤镜。[下载 FFmpeg](https://ffmpeg.org/download.html)
- 使用 NVIDIA GPU 时，安装可运行所选 PyTorch CUDA 轮子的驱动。项目曾在 RTX 5090 上验证 `torch 2.11.0+cu128` 的日语对齐与人声分离。[PyTorch 安装说明](https://pytorch.org/get-started/locally/)

### 安装和构建

在 PowerShell 中从仓库根目录执行。`.venv-cuda` 是桌面启动器查找本地 Python 的固定目录。

```powershell
py -3.12 -m venv .venv-cuda
$python = '.\.venv-cuda\Scripts\python.exe'
& $python -m pip install --upgrade pip
& $python -m pip install torch==2.11.0 --index-url https://download.pytorch.org/whl/cu128
& $python -m pip install -e '.[ml,separation,dev]'
& $python packaging/fetch_models.py models
& $python packaging/fetch_fonts.py models/fonts
& .\desktop\Build.ps1
```

CPU 环境可把 PyTorch 安装命令的索引换为 `https://download.pytorch.org/whl/cpu`。只做人工打轴时，安装 `.[dev]` 即可，可跳过 PyTorch 和模型下载。字体下载用于 libass 字形回退，使用现有系统字体时可以跳过。

`Build.ps1` 生成根目录的 `Lyrics Studio.exe` 和 `desktop/bin/app`。首次还原依赖需要网络，之后可用 `Build.ps1 -Offline` 复建。双击根目录 EXE 启动，后台服务默认只监听 `127.0.0.1:8789`。

`fetch_models.py` 准备默认日语 MMS 和 MelBand RoFormer。用其他分离模型前先准备该预设的权重和配置。可选的 Qwen3 复核使用 `Qwen/Qwen3-ForcedAligner-0.6B`，安装 `.[qwen]` 之后，在联网环境单独把模型写入 `models/qwen` 的 Hugging Face 缓存。

```powershell
& $python -m pip install -e '.[qwen]'
& $python -c "from huggingface_hub import snapshot_download; snapshot_download('Qwen/Qwen3-ForcedAligner-0.6B', cache_dir='models/qwen')"
```

## 导入素材

| 文件 | 要求 |
| :--- | :--- |
| **WAV** | 使用与目标视频同版、同起点的完整音轨。波形、对齐与导出共享这条时间基准。 |
| **TXT** | 已校对的中日双语歌词。支持 UTF-8 或带 BOM 的 UTF-16，可选 Tab 分隔、两行先日后中或两行先中后日。标题等开头非空行可在导入时跳过。 |
| **ASS** | 用包含日语与中文示例事件的 ASS，或选择已保存的样式预设。两种语言共用一个事件时，可在正文放入 `{{ja}}` 和 `{{zh}}`，并使用 `\N` 控制换行。 |
| **LRC** | 可选。同一演出且同一剪辑的带时间歌词可用作句首提示。导入后校准首音，并试听中后段检查漂移。 |

ASS 会沿用模板的分辨率、样式、边距与排版。项目保存模板副本，样式预设可另行命名。模板的 `Title` 字段会移除，原模板文件保持原样。[双语 ASS 示例模板](templates/bilingual.ass)

## 人工检查快捷键

| 按键 | 操作 |
| :--- | :--- |
| `Space` / `L` | 播放或暂停 / 循环本句 |
| `C` / `V` | 试听选中候选 / 填入演唱时间编辑框 |
| `I` / `O` | 把播放头位置填作起点 / 终点 |
| `A` / `D` | 起点提前 / 延后 10 ms |
| `J` / `K` | 终点提前 / 延后 10 ms |
| `Shift` + 微调 | 改用 1 ms 步长 |
| `Ctrl+Enter` | 保存演唱时间并到下一待复核句 |
| 波形滚轮 / `Shift` + 滚轮 | 缩放 / 平移 |

点选模型候选会在波形上标出起止位置，填入后可继续编辑。把时间写回工程需要点击确认或保存。字幕显示时间可单独调整，`0 ms` 的淡入或淡出表示立即显示或消失。

## 导出与误差评估

| 文件 | 用途 |
| :--- | :--- |
| `final.ass` | 所有歌词的演唱时间均已确认时导出的中日双语字幕。 |
| `preview.ass` | 校对中的 ASS。可以使用可用模型候选，或勾选仅导出已确认句。没有可用时间的句子会跳过，并列在导出前检查中。 |
| `vocal_timeline.json` | 实际演唱起止时间、复核状态和原 WAV 校验信息。 |
| `subtitle_timeline.json` | 字幕显示起止和淡入淡出毫秒数。写入 ASS 时转换为厘秒。 |
| `alignment_results.json` | 模型候选、复核问题、读音、音拍与 token 时间、重复段及排除区间。 |

导出检查区分演唱重叠与最终 ASS 的跨句显示重叠。显示不足 1 秒会提示。阅读时间按中日两行里估计用时较长的一行计算，可读时间采用扣除淡入淡出后的时长。检查结果可点击定位，确认时间由用户编辑，提示不会阻止保存 ASS。

要评估实际起唱误差，请准备同一 WAV 的独立人工起唱标注，并采用 `vocal_timeline.json` 的结构。脚本会核对原音频哈希及逐行日语歌词，按模型和音轨报告覆盖率、绝对起唱误差中位数与 P95。已有 ASS 的显示时间可以用于检查分歧。真实起唱误差仍待独立标注验证。

```powershell
& .\.venv-cuda\Scripts\python.exe packaging/score_onsets.py reference.json alignment_results.json
```

## 本地数据与开发

| 目录 | 用途 |
| :--- | :--- |
| `work/projects` | 工程资料和原音、人声副本。另存 `.lyricsstudio` 后可在另一台工作站打开。 |
| `work/style-presets` | 命名的 ASS 模板预设。 |
| `models/alignment`、`models/separation`、`models/qwen` | 模型权重和配置。 |
| `models/fonts` | 可选字幕预览字体及各自许可证。 |
| `.venv-cuda`、`.runtime`、`.kara_align` | Python 环境、本地开发工具和推理缓存。 |

桌面源代码位于 `desktop`，字幕工作流 API 位于 `kara_align/web`。Windows ZIP 打包工具位于 `packaging/windows/build_studio_zip.py`。
MiliKara 原打包工作流已随源代码归档到 `packaging/upstream-workflows`，可作为上游构建参考。
