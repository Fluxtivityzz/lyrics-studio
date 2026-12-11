<div align="center">

<img src="docs/assets/lyrics-studio-banner.svg" alt="Lyrics Studio，演唱和字幕双轨" width="100%">

<h1>Lyrics Studio</h1>

<p><strong>为日语现场演唱打轴，制作中日双语 ASS 字幕。</strong><br>用波形逐句确认起唱与句尾，用独立的字幕轨控制屏幕上的停留时间。</p>

<p>
  <a href="https://github.com/Fluxtivityzz/lyrics-studio/releases/tag/v1.3.2"><img alt="版本 v1.3.2" src="https://img.shields.io/badge/Release-v1.3.2-a291ea?style=flat-square"></a>
  <img alt="Windows 11 x64" src="https://img.shields.io/badge/Windows-11%20x64-4565b6?style=flat-square">
  <img alt="WinUI 3" src="https://img.shields.io/badge/Desktop-WinUI%203-7d68c9?style=flat-square">
  <img alt="本地推理" src="https://img.shields.io/badge/Inference-Local-348c80?style=flat-square">
  <a href="LICENSE"><img alt="MIT 源码许可" src="https://img.shields.io/badge/Code-MIT-58677e?style=flat-square"></a>
</p>

<p>
  <a href="https://github.com/Fluxtivityzz/lyrics-studio/releases/latest/download/Lyrics-Studio-Windows-x64.zip"><strong>下载 Windows x64</strong></a>
  &nbsp;·&nbsp; <a href="#日语模型单独下载">日语模型单独下载</a>
  &nbsp;·&nbsp; <a href="#快速开始">快速开始</a>
  &nbsp;·&nbsp; <a href="#演唱会打轴">演唱会打轴</a>
  &nbsp;·&nbsp; <a href="docs/lyrics-studio-guide.md#从源码部署">从源码部署</a>
  &nbsp;·&nbsp; <a href="docs/templates/bilingual.ass">ASS 示例模板</a>
</p>

</div>

---

## 界面预览

<a href="docs/assets/studio-review.png"><img src="docs/assets/studio-review.png" alt="人工检查页，左侧为中日双语歌词，右侧为时间编辑，底部是演唱与字幕双轨和原音波形" width="100%"></a>

<sub>人工检查 · 逐句核对双语歌词、演唱边界与字幕显示。截图使用原创示例歌词和合成音频，点击可查看无损原图。</sub>

<details>
<summary><strong>查看导出前检查</strong></summary>
<br>
<a href="docs/assets/studio-export.png"><img src="docs/assets/studio-export.png" alt="导出页列出时间重叠和阅读时长提示，点击即可定位到人工检查" width="100%"></a>
<sub>导出检查 · 点击提示可返回对应歌词和波形，也可以直接另存 ASS。</sub>
</details>

## 功能一览

| 模块 | 能做什么 |
| :--- | :--- |
| **日语演唱对齐** | 从原音或分离人声定位原有歌词，保留音拍和模型 token。支持普通模式、LRC 辅助模式和可选的 Qwen3 强制对齐复核。 |
| **现场段落处理** | 在波形排除前歌、无关 MC 或纯观众合唱。对需要出字幕的重复段，可追加歌词、标记首末句起唱、重划范围、撤销配置和局部重跑。 |
| **逐句精校** | 切换原音和人声，循环、慢速试听，查看波形与频谱。按待复核或同轨重叠筛选，可用键盘设点、微调、确认和跳到下一句。 |
| **演唱与字幕双轨** | 独立保存实际起唱与句尾、字幕显示区间及淡入淡出。已确认的演唱时间可锁定。 |
| **双语 ASS** | 继承模板样式和排版，支持命名预设和 libass 预览。导出前检查漏句、时间重叠、显示过短和阅读时长。 |
| **本地工程** | 可另存 `.lyricsstudio` 工程以及三份独立 JSON。音频分析和模型推理在本机运行，ASS 可交给 Aegisub、PotPlayer 或 FFmpeg 使用。 |

## 快速开始

1. 下载 **Lyrics-Studio-Windows-x64.zip**，完整解压到当前账户可写的目录。约 323 MB，内置运行环境与 FFmpeg。[下载 Windows x64](https://github.com/Fluxtivityzz/lyrics-studio/releases/latest/download/Lyrics-Studio-Windows-x64.zip)
2. 双击 **Lyrics Studio.exe**。新建工程并导入同版 WAV 和已校对的中日双语 TXT，再选择样式。首次可用包内的 [双语 ASS 示例模板](docs/templates/bilingual.ass)。
3. 仅有 WAV 和 TXT 时选「普通模式」。手上有同一演出、同一剪辑版本的 LRC 时，选「LRC 辅助模式」并校准起唱。
4. 可直接进入手工定时。需要自动对齐时，先安装下方的日语模型组件，运行对齐后进入「人工检查」逐句试听确认。
5. 打开「导出」，点提示定位疑难句。想先看整体效果可另存预览 ASS，全部确认后可另存 `final.ass`。导出时歌词以导入文本为准，原 WAV 保留原样。

## 日语模型单独下载

首次需要自动对齐时，关闭 Lyrics Studio，双击解压目录内的 **Setup-Japanese-Alignment.cmd**。它从 PyTorch、PyPI 和 Hugging Face 获取 CPU 对齐依赖与日语 MMS 权重，文件写入当前便携目录。权重约 1.26 GB，完成后可离线对齐。CUDA、人声分离和 Qwen3 可按需从源码部署。[日语模型下载页](https://huggingface.co/NextFire/mms-300m-ForcedAligner-karaoke-ja-Latn/tree/2ab2b5f46539ee284703c281f286b01d2410ee12) · [Windows 便携版说明](docs/windows-package.md)

## 演唱会打轴

- **前歌、口播与纯观众声**。在波形拖出实际范围，点「排除选区」。被排除的片段保留在音频中，后续歌词继续使用原 WAV 的时间坐标。
- **安可、重唱与观众跟唱**。需要字幕时，选中现场重复的尾段，在「自动对齐」追加对应歌词并设置搜索范围，再标记首句和末句的起唱点。锚点用来缩小搜索，重跑保留已确认的句子。
- **邻句占用本句时间**。在波形上拖出本句实际出现的区间，选择「在波形选区内重跑」，试听新候选后再填入演唱时间。
- **字幕闪过或重叠**。「导出前检查」按当前导出范围列出问题。字幕时长按 ASS 的厘秒精度计算，阅读提示会扣除淡入淡出。提示供人工判断，确认时间由用户保存。

## 文档与反馈

| 文档 | 内容 |
| :--- | :--- |
| [部署与使用指南](docs/lyrics-studio-guide.md) | Windows 源码部署、模型准备、歌词格式、快捷键和项目数据目录 |
| [导出文件与误差评估](docs/lyrics-studio-guide.md#导出与误差评估) | 最终与预览 ASS、JSON 字段用途及真实起唱误差评测 |
| [ASS 示例模板](docs/templates/bilingual.ass) | 使用两个事件放置日语和中文，适合作为新预设的起点 |
| [MiliKara 上游说明](README.upstream.md) | 原项目背景与技术资料 |
| [问题反馈](https://github.com/Fluxtivityzz/lyrics-studio/issues) | 可附 Windows 版本、操作步骤和问题截图。请隐去个人路径与未公开素材。 |

## 许可证与致谢

Lyrics Studio 基于 MiliKara，保留 BilyHurington 的版权声明与 [MIT 许可证](LICENSE)。上游基线为 [`80c062b`](https://github.com/BilyHurington/MiliKara/tree/80c062ba280941b8957236cf37e3e0506ee293a0)。

模型和字体各自按原许可证分发。默认日语对齐模型使用 **CC BY-NC-SA 4.0**。详见 [NextFire 日语演唱对齐模型卡](https://huggingface.co/NextFire/mms-300m-ForcedAligner-karaoke-ja-Latn)。
