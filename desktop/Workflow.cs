using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace LyricsStudio;

internal sealed partial class StudioWindow
{
    private bool creating;
    private string newMode = "plain";
    private string? audioFile, lyricsFile, lrcFile, templateFile;
    private string newName = "";
    private int lyricLayout = 1, skipLines;
    private PresetItem? importPreset;
    private StyleSource? importStyle;
    private readonly Dictionary<string, string> reportNames = new()
    {
        ["演唱时间轴"] = "vocal_timeline", ["字幕显示时间轴"] = "subtitle_timeline", ["多模型对齐报告"] = "alignment_results",
    };
    private bool useQwen, confirmedOnly;
    private int separator;
    private bool manualReview;
    private string? readingLineId;

    private void PrepareNew()
    {
        creating = true;
        newMode = "plain";
        audioFile = lyricsFile = lrcFile = templateFile = null;
        newName = "";
        lyricLayout = 1;
        skipLines = 0;
        importPreset = null;
        importStyle = null;
        navigation.SelectedIndex = 0;
        RenderPage();
    }

    private void RenderPage()
    {
        refreshReviewControls = null;
        reviewShortcut = null;
        refreshRepeatControls = null;
        wave.PreviewCandidate(null);
        RefreshTimeline();
        UpdateWorkflowNavigation();
        var index = navigation.SelectedIndex;
        if (index != 4) pickingRepeatAnchor = null;
        UpdateRepeatWave();
        if (index < 0) return;
        page.Children.Clear();
        page.Children.Add(Heading(Names[index]));
        page.Children.Add(notice);
        if (index == 0) ModePage();
        else if (index == 1) ImportPage();
        else if (index == 6) StylePage();
        else if (view is null || creating)
            page.Children.Add(Card(Column(Caption("请先打开一个项目，或导入原始 WAV、双语 TXT 和 ASS 样式。"),
                Action("前往音频与歌词", () => Go(1), true))));
        else if (index == 2) ReadingsPage();
        else if (index == 3) CalibrationPage();
        else if (index == 4) AlignPage();
        else if (index == 5) ReviewPage();
        else if (index == 7) ExportPage();
    }

    private Task Go(int index)
    {
        navigation.SelectedIndex = index;
        return Task.CompletedTask;
    }

    private bool HasAlignment => view?.Vocal.Any(v => v.Status == "confirmed") == true ||
        view?.Review.Any(r => r.Candidates.Length > 0) == true;

    private (int Step, string Message)? WorkflowRequirement(int index)
    {
        if (index is 0 or 1 or 6) return null;
        if (creating || view is null) return (1, "请先导入原始音频、歌词和字幕样式。");
        if (index == 3 && view.Project.Mode == "plain") return (4, "普通模式可直接开始对齐。");
        if (index == 4 && view.Project.Mode == "lrc" && !view.Project.Calibration.Confirmed)
            return (3, "请先完成首音校准，再运行 LRC 对齐。");
        if (index == 5 && !HasAlignment && !manualReview)
            return WorkflowRequirement(4) ?? (4, "请先自动对齐，或在自动对齐页选择「手动定时」。");
        if (index == 7 && !HasAlignment && !manualReview)
            return WorkflowRequirement(5) ?? (4, "请先准备字幕时间。");
        return null;
    }

    private void ModePage()
    {
        bool isNew = creating || view is null;
        var mode = isNew ? newMode : view!.Project.Mode;
        var modeLabel = Caption(isNew ? "为新项目选择对齐方式" :
            $"当前模式 · {(mode == "lrc" ? "LRC 辅助模式" : "普通模式")}", 14);
        modeLabel.Foreground = mutedText;
        page.Children.Add(modeLabel);
        page.Children.Add(Card(Column(Heading("普通模式", 21), Caption("用原始音频或分离人声定位日语歌词。只有双语 TXT 时，选择此模式。", 15),
            Action(isNew ? "用普通模式创建" : mode == "plain" ? "查看音频与歌词" : "切换到普通模式", async () =>
            {
                if (isNew) { creating = true; newMode = "plain"; await Go(1); }
                else if (mode == "plain") await Go(1);
                else await ChangeMode("plain", null);
            }, mode == "plain"))));
        var useLrc = Action(isNew ? "用 LRC 模式创建" : mode == "lrc" ? "打开首音校准" : "使用已导入的 LRC", async () =>
        {
            if (isNew) { creating = true; newMode = "lrc"; await Go(1); }
            else if (mode == "lrc") await Go(3);
            else await ChangeMode("lrc", null);
        }, mode == "lrc");
        useLrc.IsEnabled = isNew || view!.View.EffectiveStarts.Count > 0;
        page.Children.Add(Card(Column(Heading("LRC 辅助模式", 21), Caption("导入同一演出版本的 LRC 作为句首提示。通过首音校准统一偏移，并用中段或后段检查漂移。", 15),
            Flow(useLrc, Action(isNew || view!.View.EffectiveStarts.Count == 0 ? "导入 LRC" : "更换 LRC", async () =>
            {
                var path = await Pick(".lrc");
                if (path is null) return;
                if (isNew) { creating = true; newMode = "lrc"; lrcFile = path; await Go(1); }
                else await ChangeMode("lrc", await File.ReadAllTextAsync(path));
            })))));
    }

    private async Task ChangeMode(string mode, string? lrc)
    {
        if (!await Confirm("更新对齐方式？", "已确认和锁定的人工时间会保留。只有与当前模式、锚点及校准一致的模型结果才会参与推荐。", "更新")) return;
        view = await api.Request<StudioView>(Base + "/mode", HttpMethod.Put, new { mode, lrc });
        if (mode == "lrc") await Go(3);
        RenderPage();
    }

    private void ImportPage()
    {
        if (!creating && view is not null)
        {
            page.Children.Add(Card(Column(Heading(view.Project.Name, 21), Caption($"原始音频  {Stamp(Duration)}   ·   双语歌词  {view.Vocal.Length} 句"),
                Flow(Action("注音与分离", () => Go(2), true), Action("新建项目", NewProject)))));
            return;
        }

        var name = new TextBox { Header = "项目名称", PlaceholderText = "留空时使用音频文件名", Text = newName, MaxLength = 150 };
        name.TextChanged += (_, _) => newName = name.Text;
        var layout = Choices("每句一行，日语与中文用 Tab 分开", "每句两行，先日语后中文", "每句两行，先中文后日语");
        layout.Header = "TXT 排列方式";
        layout.SelectedIndex = lyricLayout;
        layout.SelectionChanged += (_, _) => lyricLayout = layout.SelectedIndex;
        var skip = Number("跳过开头非空行数", skipLines, 100);
        skip.ValueChanged += (_, _) => skipLines = double.IsNaN(skip.Value) ? 0 : (int)skip.Value;
        var audio = FileRow("原始音频（WAV）", audioFile, ".wav", path => audioFile = path);
        var lyrics = FileRow("双语歌词（TXT）", lyricsFile, ".txt", path => lyricsFile = path);
        var lrc = FileRow("同版同步歌词（LRC）", lrcFile, ".lrc", path => lrcFile = path);
        var preset = PresetPicker(importPreset);
        preset.SelectionChanged += (_, _) => importPreset = preset.SelectedItem as PresetItem;
        var template = Action(templateFile is null ? "导入 ASS 样式" : Path.GetFileName(templateFile), async () =>
        {
            var path = await Pick(".ass");
            if (path is null) return;
            var mapping = await MapStyle(path);
            if (mapping is null) return;
            templateFile = path;
            importStyle = mapping;
            importPreset = null;
            RenderPage();
        });
        page.Children.Add(Card(Column(Heading("导入素材", 21), name, audio, lyrics, Flow(layout, skip),
            newMode == "lrc" ? lrc : Caption("普通模式"))));
        page.Children.Add(Card(Column(Heading("字幕样式", 21), Caption("选择已保存的预设，或导入带双语示例的 ASS。模板中的首尾时间只用于识别示例。"),
            Flow(preset, template), Action("创建项目", CreateProject, true))));
    }

    private FlowPanel FileRow(string title, string? current, string extension, Action<string> assign) =>
        Flow(Action(title, async () =>
        {
            if (await Pick(extension) is not { } file) return;
            assign(file);
            RenderPage();
        }), Caption(current ?? "未选择"));

    private async Task CreateProject()
    {
        if (audioFile is null || lyricsFile is null || (importStyle is null && importPreset is null))
            throw new InvalidOperationException("请先选择 WAV、TXT 和 ASS 样式。");
        if (newMode == "lrc" && lrcFile is null)
            throw new InvalidOperationException("请选择与原音频同版本的 LRC。");
        using var form = new MultipartFormDataContent();
        StudioClient.AddFile(form, "audio", audioFile);
        StudioClient.AddFile(form, "lyrics", lyricsFile);
        if (newMode == "lrc") StudioClient.AddFile(form, "lrc", lrcFile!);
        var layout = new[] { "tsv", "ja-zh", "zh-ja" }[lyricLayout];
        foreach (var (key, value) in new[] { ("name", newName), ("layout", layout), ("header_lines", skipLines.ToString()) })
            form.Add(new StringContent(value), key);
        if (importPreset is not null) form.Add(new StringContent(importPreset.Id), "preset_id");
        else
        {
            form.Add(new StringContent(importStyle!.Template), "template", "template.ass");
            form.Add(new StringContent(importStyle.JaStyle), "ja_style");
            form.Add(new StringContent(importStyle.ZhStyle), "zh_style");
        }
        progress.IsIndeterminate = true;
        jobLabel.Text = "正在复制原始音频并解析歌词…";
        try
        {
            var result = await api.Request<ProjectItem>("/api/studio", HttpMethod.Post, form);
            creating = false;
            await RefreshProjects(result.Id);
            await OpenProject(result.Id, goToReview: false);
            await Go(2);
        }
        finally { progress.IsIndeterminate = false; jobLabel.Text = ""; }
    }

    private void ReadingsPage()
    {
        var model = Choices("MelBand RoFormer", "BS-RoFormer");
        model.SelectedIndex = separator;
        model.SelectionChanged += (_, _) => separator = model.SelectedIndex;
        page.Children.Add(Card(Column(Heading("人声分离", 21), Caption("分离后在底部切换试听，或在对齐页面分别运行原音轨和人声轨。"), Flow(model,
            Action("分离人声", () => StartJob("separate", new { preset = separator == 0 ? "melband-roformer" : "bs-roformer" }), true)),
            Caption(view!.View.Audio.GetValueOrDefault("vocals")?.Available == true ? "已有可用的分离人声" : "当前项目尚无人声轨"))));
        var lines = new ListView { MaxHeight = 240, SelectionMode = ListViewSelectionMode.Single };
        var segments = new StackPanel { Spacing = 8 };
        var lyricList = view.Vocal;
        foreach (var lyric in view.Vocal)
        {
            var readings = view.Readings.GetValueOrDefault(lyric.Id) ?? [];
            lines.Items.Add(Column(Caption(lyric.Ja, 15), Caption(string.Join("  ", readings.Select(s => s.Reading ?? s.Surface)))));
        }
        void ReadingsForLine()
        {
            segments.Children.Clear();
            if (lines.SelectedIndex < 0) return;
            var lyric = lyricList[lines.SelectedIndex];
            readingLineId = lyric.Id;
            var readings = view.Readings.GetValueOrDefault(lyric.Id) ?? [];
            var choices = new ComboBox { Header = "可编辑读音的片段", MinWidth = 220 };
            var readable = readings.Where(s => !string.IsNullOrWhiteSpace(s.Reading) || s.Uncertain).ToArray();
            choices.ItemsSource = readable.Select(s => $"{s.Surface}   {s.Reading}{(s.Uncertain && !s.Confirmed ? "  · 待确认" : "")}").ToArray();
            choices.SelectedIndex = readable.Length == 0 ? -1 : 0;
            var reading = new TextBox { Header = "对齐用假名", MinWidth = 160, MaxLength = 200 };
            var alternatives = Caption("");
            void ChooseSegment()
            {
                var segment = choices.SelectedIndex < 0 ? null : readable[choices.SelectedIndex];
                reading.Text = segment?.Reading ?? "";
                alternatives.Text = segment?.Candidates is { Length: > 0 } suggested ? "候选读音  " + string.Join("、", suggested) : "";
            }
            choices.SelectionChanged += (_, _) => ChooseSegment();
            ChooseSegment();
            var save = Action("保存读音", async () =>
            {
                if (choices.SelectedIndex < 0 || string.IsNullOrWhiteSpace(reading.Text)) return;
                var seg = readable[choices.SelectedIndex];
                view = await api.Request<StudioView>($"{Base}/readings/{lyric.Id}/{seg.Id}", HttpMethod.Put, new { reading = reading.Text });
                RenderPage();
                Alert("读音已保存", "这句的字幕文字保留原文。请重新对齐以使用新的读音。", InfoBarSeverity.Success);
            });
            save.IsEnabled = readable.Length > 0;
            segments.Children.Add(Flow(choices, reading, save));
            segments.Children.Add(alternatives);
        }
        lines.SelectedIndex = Array.FindIndex(lyricList, lyric => lyric.Id == (readingLineId ?? selectedLine));
        if (lines.SelectedIndex < 0 && lyricList.Length > 0) lines.SelectedIndex = 0;
        lines.SelectionChanged += (_, _) => ReadingsForLine();
        ReadingsForLine();
        page.Children.Add(Card(Column(Heading("日语读音", 21), lines, segments, Action("下一步", () => Go(view.Project.Mode == "lrc" ? 3 : 4)))));
    }

    private void CalibrationPage()
    {
        if (view!.Project.Mode != "lrc")
        {
            page.Children.Add(Card(Column(Caption("普通模式直接从音频定位歌词，可以开始对齐。"), Action("前往自动对齐", () => Go(4), true))));
            return;
        }
        var data = view;
        var anchored = data.Vocal.Where(v => data.View.EffectiveStarts.ContainsKey(v.Id)).ToArray();
        var lines = new ComboBox { Header = "带 LRC 锚点的歌词", ItemsSource = anchored.Select(v => v.Ja).ToArray(), MinWidth = 360,
            SelectedIndex = Array.FindIndex(anchored, v => v.Id == selectedLine) };
        if (lines.SelectedIndex < 0 && anchored.Length > 0) lines.SelectedIndex = 0;
        var estimate = Caption("");
        Vocal? Chosen() => lines.SelectedIndex >= 0 ? anchored[lines.SelectedIndex] : null;
        void Update()
        {
            if (Chosen() is not { } vocal) return;
            selectedLine = vocal.Id;
            var at = data.View.EffectiveStarts[vocal.Id].Ms;
            estimate.Text = $"当前锚点 {Stamp(at)}";
        }
        lines.SelectionChanged += (_, _) => Update();
        Update();
        Task Mark(string action) => Calibrate(action, Chosen()?.Id);
        var tools = Column(Caption("选一句，用波形定位真实起唱点。第一次保存会统一平移锚点。换到中段或后段标记可检查漂移。", 15),
            lines, estimate, Flow(Action("定位到锚点", () =>
            {
                if (Chosen() is { } v)
                {
                    var at = data.View.EffectiveStarts[v.Id].Ms;
                    Pause(); ClearRange(); Seek(at); wave.Reveal(at - 1000, at + 2000);
                }
                return Task.CompletedTask;
            }), Action("将播放头设为首音", () => Mark("mark"), true), Action("检查本句偏差", () => Mark("check"))),
            Flow(Action("确认零偏移", () => Mark("confirm_zero")), Action("撤销校准", () => Mark("undo")), Action("前往自动对齐", () => Go(4))),
            Caption(data.Project.Calibration.Confirmed ? $"已校准 · 整体偏移 {data.Project.Calibration.UserShiftMs} ms" : "等待首音校准"));
        foreach (var warning in data.LrcWarnings.Concat(data.View.CalibrationIssues.Select(i => i.Message))) tools.Children.Add(Caption(warning));
        page.Children.Add(Card(tools));
    }

    private async Task Calibrate(string action, string? line)
    {
        view = await api.Request<StudioView>(Base + "/calibrate", HttpMethod.Post,
            new { action, line_id = line, marked_ms = position });
        RenderPage();
    }

    private void AlignPage()
    {
        var qwen = new CheckBox { Content = "使用 Qwen3 交叉复核", IsChecked = useQwen };
        qwen.Checked += (_, _) => useQwen = true;
        qwen.Unchecked += (_, _) => useQwen = false;
        var vocals = Action("使用分离人声对齐", () => Align("vocals"));
        vocals.IsEnabled = view!.View.Audio.GetValueOrDefault("vocals")?.Available == true;
        var review = HasAlignment ? Action("进入人工检查", () => Go(5)) : Action("手动定时", () =>
        {
            manualReview = true;
            return Go(5);
        });
        page.Children.Add(Card(Column(Heading(view.Project.Mode == "lrc" ? "LRC 辅助对齐" : "普通模式对齐", 21),
            Caption("日语演唱专项 MMS 输出音拍和音素候选。可分别运行原音轨和分离人声，交叉检查后进入人工检查。", 15), qwen,
            Flow(Action("使用原音轨对齐", () => Align("original"), true), vocals, review))));
        page.Children.Add(AlignmentRangesCard());
    }

    private Task Align(string source, string? line = null, string? repeat = null, AudioSpan? window = null) =>
        StartJob("align", new { audio_role = source, line_id = line, repeat_id = repeat, qwen = useQwen, window });

    private async Task StartJob(string action, object body)
    {
        if (jobId is not null) throw new InvalidOperationException("请等待当前任务完成，或先取消任务。");
        var job = await api.Request<Job>($"{Base}/{action}", HttpMethod.Post, body);
        _ = WatchJob(job);
    }

    private async Task WatchJob(Job job)
    {
        var id = projectId;
        jobId = job.Id;
        cancel.Visibility = Visibility.Visible;
        refreshReviewControls?.Invoke();
        refreshRepeatControls?.Invoke();
        int failedPolls = 0;
        try
        {
            while (!closed && job.Active)
            {
                if (jobId == job.Id)
                {
                    progress.Value = job.Progress;
                    jobLabel.Text = failedPolls > 0 ? "正在重新连接本地任务…" : string.IsNullOrEmpty(job.Message) ? "等待处理" : job.Message;
                }
                await Task.Delay(failedPolls > 0 ? 1400 : 650);
                if (closed) return;
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                    job = await api.Request<Job>($"/api/jobs/{job.Id}", cancellation: timeout.Token);
                    failedPolls = 0;
                }
                catch (Exception error) when ((error is HttpRequestException or OperationCanceledException) && ++failedPolls < 4) { }
            }
            await mutations.WaitAsync();
            try
            {
                if (closed || projectId != id) return;
                if (job.Status == "failed") Alert("任务失败", job.Error ?? job.Message, InfoBarSeverity.Error);
                else if (job.Status == "cancelled") Alert("任务已取消", "已保存的工程时间可以继续编辑。");
                else if (job.Status == "succeeded")
                {
                    if (job.Kind == "align" && job.Output is { LineId: { } lineId, ResultId: { } resultId })
                    {
                        await Reload(redraw: false);
                        if (!closed && projectId == id) FinishLineAlignment(lineId, resultId);
                    }
                    else
                    {
                        await Reload();
                        Alert(job.Kind == "align" ? "对齐完成" : "分离完成", "可在人工检查中试听或比较时间。", InfoBarSeverity.Success);
                    }
                }
            }
            finally { mutations.Release(); }
        }
        catch (Exception ex) { if (!closed) Alert("读取任务状态失败", ex.Message, InfoBarSeverity.Error); }
        finally
        {
            if (!closed && jobId == job.Id)
            {
                jobId = null; cancel.Visibility = Visibility.Collapsed; progress.Value = 0; jobLabel.Text = "";
                refreshReviewControls?.Invoke();
                refreshRepeatControls?.Invoke();
            }
        }
    }

    private void ExportPage()
    {
        var data = view!;
        var count = data.Vocal.Count(v => v.Status == "confirmed");
        var only = new CheckBox { Content = "仅使用已确认的时间", IsChecked = confirmedOnly };
        var assName = count == data.Vocal.Length ? "final.ass" : "preview.ass";
        var export = Action(count == data.Vocal.Length ? "另存 final.ass" : "另存预览 ASS",
            () => SaveExport("export.ass", ".ass", assName), true);
        void UpdateExport()
        {
            confirmedOnly = only.IsChecked == true;
            export.IsEnabled = count > 0 || (!confirmedOnly && data.Review.Any(r => r.Suggested is not null));
        }
        only.Checked += (_, _) => UpdateExport();
        only.Unchecked += (_, _) => UpdateExport();
        UpdateExport();
        var reports = Choices(reportNames.Keys.ToArray());
        page.Children.Add(Card(Column(Heading("ASS 字幕", 21), Caption($"已确认 {count} / {data.Vocal.Length} 句。草稿使用可信模型候选，跳过没有可靠时间的歌词。"),
            Flow(only, export))));
        page.Children.Add(ExportCheckCard(data, only));
        page.Children.Add(Card(Column(Heading("JSON 时间轴与报告", 21), Flow(reports, Action("另存为 JSON", () =>
        {
            var name = reportNames[(string)reports.SelectedItem] + ".json";
            return SaveExport(name, ".json", name);
        })))));
    }

    private async Task SaveExport(string route, string extension, string fallback)
    {
        if (route != "alignment_results.json" && !await ConfirmExportDrafts("导出文件")) return;
        var path = $"{Base}/{route}?include_candidates={(!confirmedOnly).ToString().ToLowerInvariant()}";
        var picker = new FileSavePicker { SuggestedFileName = Path.GetFileNameWithoutExtension(fallback) };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        picker.FileTypeChoices.Add(extension == ".ass" ? "ASS 字幕" : "JSON 文件", [extension]);
        if (await picker.PickSaveFileAsync() is not { } target) return;
        await WithProjectFileProgress("正在生成导出文件…", async () =>
        {
            var file = await api.File(path);
            await Windows.Storage.FileIO.WriteBytesAsync(target, file.Bytes);
        });
        Alert("已保存", target.Path, InfoBarSeverity.Success);
    }

    private Task<bool> ConfirmExportDrafts(string destination) => reviewDrafts.Count == 0
        ? Task.FromResult(true)
        : Confirm("还有未保存的时间编辑", $"{destination}将使用已保存的时间，未保存的编辑仍留在人工检查页。", "继续");

    private static NumberBox Number(string header, int? value, int max = int.MaxValue) => new()
    {
        Header = header, Minimum = 0, Maximum = max, Value = value is int number ? number : double.NaN,
        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, MinWidth = 95,
    };
}
