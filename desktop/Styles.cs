using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LyricsStudio;

internal sealed partial class StudioWindow
{
    private string? selectedPreset;

    private async Task RefreshPresets() => presets = await api.Request<PresetItem[]>("/api/studio/presets");

    private ComboBox PresetPicker(PresetItem? selected) => new()
    {
        ItemsSource = presets, SelectedItem = presets.FirstOrDefault(p => p.Id == selected?.Id),
        PlaceholderText = "选择已保存的样式预设", MinWidth = 240,
    };

    private void StylePage()
    {
        var picker = PresetPicker(presets.FirstOrDefault(p => p.Id == selectedPreset));
        picker.SelectionChanged += (_, _) => selectedPreset = (picker.SelectedItem as PresetItem)?.Id;
        PresetItem Selected() => picker.SelectedItem as PresetItem ?? throw new InvalidOperationException("请选择一个样式预设。");
        var projectOpen = view is not null && !creating;
        page.Children.Add(Card(Column(Heading("样式预设库", 21),
            Caption("保存一次 ASS 样式，以后创建项目时可直接选择。日语和中文使用模板中各自的外观及位置。", 15), picker,
            Flow(Action("导入 ASS 并保存预设", async () =>
            {
                if (await Pick(".ass") is not { } file || await MapStyle(file) is not { } style) return;
                await SavePreset(style, Path.GetFileNameWithoutExtension(file));
            }, true), Action("预览所选预设", async () =>
            {
                var style = await api.Request<StyleSource>($"/api/studio/presets/{Selected().Id}");
                await ImageDialog("字幕样式预览 · libass", await StyleImage(style));
            })), Flow(Action("重命名", async () =>
            {
                var preset = Selected();
                if (await PromptName("重命名预设", preset.Name) is not { } name) return;
                await api.Request<PresetItem>($"/api/studio/presets/{preset.Id}", HttpMethod.Patch, new { name });
                await RefreshPresets(); RenderPage();
            }), Action("复制预设", async () =>
            {
                var preset = Selected();
                if (await PromptName("复制样式预设", preset.Name + "（副本）") is not { } name) return;
                selectedPreset = (await api.Request<PresetItem>($"/api/studio/presets/{preset.Id}/copy", HttpMethod.Post, new { name })).Id;
                await RefreshPresets(); RenderPage();
            }), Action("删除预设", async () =>
            {
                var preset = Selected();
                if (!await Confirm("删除样式预设？", $"删除「{preset.Name}」。已使用此预设的项目保留各自的样式。", "删除")) return;
                await api.Request<object>($"/api/studio/presets/{preset.Id}", HttpMethod.Delete);
                selectedPreset = null;
                if (importPreset?.Id == preset.Id) importPreset = null;
                await RefreshPresets(); RenderPage();
            })))));

        if (projectOpen)
            page.Children.Add(Card(Column(Heading("当前项目样式", 21), Caption("应用预设时，项目会保存一份完整 ASS 模板。"),
                Flow(Action("应用所选预设", async () =>
                {
                    var preset = Selected();
                    if (!await Confirm("替换当前项目样式？", $"应用「{preset.Name}」到当前项目。", "应用")) return;
                    await api.Request<object>($"{Base}/style/preset/{preset.Id}", HttpMethod.Put);
                    Alert("已应用样式", preset.Name, InfoBarSeverity.Success);
                }), Action("导入 ASS 到当前项目", async () =>
                {
                    if (await Pick(".ass") is not { } file || await MapStyle(file) is not { } style) return;
                    await api.Request<object>(Base + "/style", HttpMethod.Put, style);
                    Alert("已应用样式", Path.GetFileName(file), InfoBarSeverity.Success);
                })), Flow(Action("预览当前项目样式", async () =>
                {
                    var style = await api.Request<StyleSource>(Base + "/style");
                    await ImageDialog("当前项目样式 · libass", await StyleImage(style));
                }), Action("将当前样式存为预设", async () => await SavePreset(
                    await api.Request<StyleSource>(Base + "/style"), view!.Project.Name))))));
    }

    private async Task SavePreset(StyleSource style, string suggested)
    {
        if (await PromptName("保存字幕样式预设", suggested) is not { } name) return;
        var item = await api.Request<PresetItem>("/api/studio/presets", HttpMethod.Post,
            new { name, style.Template, style.JaStyle, style.ZhStyle });
        selectedPreset = item.Id;
        await RefreshPresets();
        RenderPage();
        Alert("已保存样式预设", item.Name, InfoBarSeverity.Success);
    }

    private async Task<string?> PromptName(string title, string suggested)
    {
        var name = new TextBox { Header = "预设名称", Text = suggested, MinWidth = 260, MaxLength = 80 };
        var dialog = new ContentDialog { Title = title, Content = name, PrimaryButtonText = "保存", CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary, XamlRoot = shell.XamlRoot };
        dialog.PrimaryButtonClick += (_, e) => e.Cancel = string.IsNullOrWhiteSpace(name.Text);
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? name.Text.Trim() : null;
    }

    private async Task<StyleSource?> MapStyle(string path)
    {
        if (new FileInfo(path).Length > 2 * 1024 * 1024) throw new InvalidOperationException("ASS 模板不能超过 2 MiB。");
        var text = await File.ReadAllTextAsync(path);
        var names = new[] { "自动识别" }.Concat(ExampleStyles(text)).ToArray();
        var ja = Choices(names); ja.Header = "日语歌词外观";
        var zh = Choices(names); zh.Header = "中文翻译外观";
        var preview = new Border { Height = 190, CornerRadius = new CornerRadius(7),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Black) };
        var status = Caption("选择模板里承担日语和中文排版的示例。带歌词占位符的模板可直接自动识别。");
        StyleSource style() => new(text, ja.SelectedIndex > 0 ? names[ja.SelectedIndex] : "", zh.SelectedIndex > 0 ? names[zh.SelectedIndex] : "");
        var button = new Button { Content = "渲染双语预览" };
        var body = Column(Caption(Path.GetFileName(path)), Flow(ja, zh), status, preview, button);
        body.MaxWidth = 480;
        var dialog = new ContentDialog { Title = "检查双语字幕样式", Content = body, PrimaryButtonText = "使用此样式",
            IsPrimaryButtonEnabled = false, CloseButtonText = "取消", XamlRoot = shell.XamlRoot };
        int revision = 0;
        async Task Render()
        {
            var version = ++revision;
            dialog.IsPrimaryButtonEnabled = false;
            preview.Child = null;
            status.Text = "正在以 libass 渲染…";
            try
            {
                var image = await ImageFrom(await StyleImage(style()));
                if (revision != version) return;
                preview.Child = image;
                status.Text = "预览通过。请检查日语与中文的外观和位置。";
                dialog.IsPrimaryButtonEnabled = true;
            }
            catch (Exception ex) { if (revision == version) status.Text = ex.Message; }
        }
        dialog.Opened += async (_, _) => await Render();
        button.Click += async (_, _) => await Render();
        void Reset() { revision++; dialog.IsPrimaryButtonEnabled = false; preview.Child = null; status.Text = "请重新渲染以上选择。"; }
        ja.SelectionChanged += (_, _) => Reset();
        zh.SelectionChanged += (_, _) => Reset();
        var accepted = await dialog.ShowAsync() == ContentDialogResult.Primary;
        revision++;
        return accepted ? style() : null;
    }

    private async Task<byte[]> StyleImage(StyleSource style)
    {
        var ja = Line?.Ja ?? "青い空を見上げて";
        var zh = Line?.Zh ?? "抬头仰望蓝天";
        return (await api.File("/api/studio/style-preview.png", new { style.Template, style.JaStyle, style.ZhStyle, ja, zh })).Bytes;
    }

    private static string[] ExampleStyles(string text)
    {
        bool events = false;
        int column = -1, fields = 0;
        var styles = new List<string>();
        foreach (var line in text.Split('\n').Select(l => l.Trim()))
        {
            if (line.StartsWith('[')) events = line.Equals("[Events]", StringComparison.OrdinalIgnoreCase);
            if (!events) continue;
            int split = line.IndexOf(':');
            if (split < 0) continue;
            if (line[..split].Trim().Equals("Format", StringComparison.OrdinalIgnoreCase))
            {
                var names = line[(split + 1)..].Split(',').Select(s => s.Trim()).ToArray();
                fields = names.Length;
                column = Array.FindIndex(names, n => n.Equals("Style", StringComparison.OrdinalIgnoreCase));
            }
            else if (column >= 0 && line[..split].Trim().Equals("Dialogue", StringComparison.OrdinalIgnoreCase))
            {
                var values = line[(split + 1)..].Split(',', fields);
                if (values.Length == fields) styles.Add(values[column].Trim());
            }
        }
        return styles.Distinct(StringComparer.Ordinal).ToArray();
    }
}
