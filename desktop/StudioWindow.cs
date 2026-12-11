using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;

namespace LyricsStudio;

internal sealed partial class StudioWindow : Window
{
    private readonly StudioClient api = new();
    private readonly MediaPlayer player = new();
    private readonly Grid shell = new();
    private readonly StackPanel page = new() { Spacing = 14, MaxWidth = 1280, Margin = new Thickness(24, 22, 24, 24) };
    private readonly ScrollViewer scroll = new()
    {
        HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalContentAlignment = HorizontalAlignment.Stretch,
    };
    private readonly ColumnDefinition sidebarWidth = new() { Width = new GridLength(220) };
    private readonly ListView navigation = new() { SelectionMode = ListViewSelectionMode.Single };
    private readonly ComboBox projects = new() { PlaceholderText = "打开现有项目", MinWidth = 185, MaxWidth = 290 };
    private readonly InfoBar notice = new() { IsClosable = true, Visibility = Visibility.Collapsed };
    private readonly ProgressBar progress = new() { Minimum = 0, Maximum = 1, Height = 3 };
    private readonly TextBlock jobLabel = Caption("");
    private readonly Waveform wave = new();
    private readonly TextBlock clock = Caption("00:00.000");
    private readonly Button play = new() { Content = "播放" };
    private readonly Button loop = new() { Content = "循环试听" };
    private readonly Button cancel = new() { Content = "取消任务", Visibility = Visibility.Collapsed };
    private readonly ComboBox tracks = new() { MinWidth = 76 };
    private readonly ComboBoxItem vocalTrack = new() { Content = "分离人声", IsEnabled = false };
    private readonly DispatcherTimer tick = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private readonly SemaphoreSlim mutations = new(1);
    private StudioView? view;
    private PresetItem[] presets = [];
    private string? selectedLine;
    private string role = "original";
    private string? audioKey;
    private int audioSerial;
    private int position;
    private int? seekTarget;
    private (int Start, int End)? selection;
    private bool drawnSelection;
    private bool mediaOpened, looping, playing, changingProjects, changingTrack, ready, closed, allowClose, confirmingClose;
    private bool workflowNotice;
    private string? jobId;
    private string? projectId => view?.Project.Id;
    private string Base => StudioClient.Studio(projectId ?? throw new InvalidOperationException("请先打开项目。"));
    private int Duration => view?.View.Audio.GetValueOrDefault("original")?.DurationMs ?? 0;
    private Vocal? Line => view?.Vocal.FirstOrDefault(v => v.Id == selectedLine);
    private Review? LineReview => view?.Review.FirstOrDefault(r => r.Id == selectedLine);
    private static readonly string[] Names = ["选择模式", "音频与歌词", "注音与分离", "首音校准", "自动对齐", "人工检查", "字幕样式", "导出"];

    public StudioWindow()
    {
        Title = "Lyrics Studio";
        SystemBackdrop = new MicaBackdrop();
        foreach (var length in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto })
            shell.RowDefinitions.Add(new RowDefinition { Height = length });
        shell.ColumnDefinitions.Add(sidebarWidth);
        shell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        shell.SizeChanged += (_, e) =>
        {
            bool compact = e.NewSize.Width < 960;
            sidebarWidth.Width = new GridLength(compact ? 166 : 220);
            page.Margin = new Thickness(compact ? 12 : 24, 22, compact ? 14 : 28, 24);
            bool shortWindow = e.NewSize.Height < 620;
            wave.Height = shortWindow ? 98 : 130;
            spectrumPlot.Height = Math.Clamp(e.NewSize.Height * .14, 45, 116);
            foreach (var item in navigation.Items.OfType<ListViewItem>())
                item.MinHeight = shortWindow ? 34 : 42;
        };

        var assets = Path.Combine(AppContext.BaseDirectory, "Assets");
        AppWindow.SetIcon(Path.Combine(assets, "LyricsStudio.ico"));
        var logo = new Image { Source = new BitmapImage(new Uri(Path.Combine(assets, "LyricsStudio.png"))),
            Width = 28, Height = 28, IsHitTestVisible = false };
        var brand = Row(logo, Heading("Lyrics Studio", 20));
        brand.Margin = new Thickness(0, 0, 10, 0);
        var projectActions = Flow(brand,
            projects, Action("新建项目", NewProject, true), ProjectMenu());
        var toolbar = new Grid { ColumnSpacing = 10 };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolbar.Children.Add(projectActions);
        var theme = Action("外观", ToggleTheme);
        theme.Content = Row(themeIcon, Caption("外观"));
        theme.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(theme, "切换浅色或深色");
        ToolTipService.SetToolTip(theme, "切换浅色或深色");
        Grid.SetColumn(theme, 1);
        toolbar.Children.Add(theme);
        Place(new Border { Padding = new Thickness(16, 10, 16, 10), Child = toolbar,
            BorderThickness = new Thickness(0, 0, 0, 1), BorderBrush = cardStroke, Background = chromeFill,
            Margin = new Thickness(0, 0, 0, 10) }, 0, 0, 2);

        var sidebar = new Grid { RowSpacing = 7, Padding = new Thickness(5, 10, 5, 7) };
        sidebar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        sidebar.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var navLabel = Caption("工作流程", 13);
        navLabel.Foreground = mutedText;
        navLabel.Margin = new Thickness(12, 0, 10, 5);
        sidebar.Children.Add(navLabel);
        Grid.SetRow(navigation, 1);
        sidebar.Children.Add(navigation);
        for (int i = 0; i < Names.Length; i++)
        {
            navigation.Items.Add(NavigationItem(i));
        }
        var sidebarCard = Card(sidebar, new Thickness(4));
        sidebarCard.Background = chromeFill;
        sidebarCard.Margin = new Thickness(12, 0, 0, 8);
        Place(sidebarCard, 1, 0);
        page.HorizontalAlignment = HorizontalAlignment.Left;
        scroll.SizeChanged += (_, e) => page.Width = Math.Clamp(
            e.NewSize.Width - page.Margin.Left - page.Margin.Right, 0, page.MaxWidth);
        scroll.Content = page;
        var workspace = new Grid();
        workspace.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        workspace.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        workspace.Children.Add(scroll);
        var spectrum = SpectrumPanel();
        Grid.SetRow(spectrum, 1);
        workspace.Children.Add(spectrum);
        Place(workspace, 1, 1);

        var speeds = Choices("1×", "0.85×", "0.75×", "0.5×", "0.35×");
        double[] rates = [1, .85, .75, .5, .35];
        speeds.SelectionChanged += (_, _) =>
        {
            if (speeds.SelectedIndex >= 0) player.PlaybackSession.PlaybackRate = rates[speeds.SelectedIndex];
        };
        play.Click += (_, _) => TogglePlayback();
        loop.Click += (_, _) => ToggleLoop();
        tracks.Items.Add(new ComboBoxItem { Content = "原音轨" });
        tracks.Items.Add(vocalTrack);
        tracks.SelectedIndex = 0;
        tracks.SelectionChanged += async (_, _) =>
        {
            if (changingTrack || tracks.SelectedIndex < 0) return;
            var desired = tracks.SelectedIndex == 1 ? "vocals" : "original";
            SyncTrackPicker();
            if (view is not null) await Run(() => LoadAudio(desired));
        };
        StyleAccent(play);
        clock.FontFamily = new FontFamily("Consolas");
        clock.Foreground = mutedText;
        clock.MinWidth = 80;
        var dock = Column(Flow(play, loop, tracks, speeds, clock,
            Action("−", () => Zoom(1.6)), Action("＋", () => Zoom(.65)),
            Action("全曲", () => { wave.ShowAll(); return Task.CompletedTask; }),
            Action("频谱", ToggleSpectrum), Action("排除选区", ExcludeSelection), PlaybackVolume(), jobLabel, cancel),
            TimelineLegend(), wave, progress);
        dock.Spacing = 8;
        var dockCard = Card(dock, new Thickness(11, 9, 11, 5));
        dockCard.Background = chromeFill;
        dockCard.Margin = new Thickness(12, 0, 12, 10);
        Place(dockCard, 2, 0, 2);
        cancel.Click += async (_, _) => await Run(async () =>
        {
            if (jobId is not null) await api.Request<object>($"/api/jobs/{jobId}/cancel", HttpMethod.Post);
        });
        Content = shell;
        notice.Closed += (_, _) => notice.Visibility = Visibility.Collapsed;
        shell.ActualThemeChanged += (_, _) => UpdatePalette();
        UpdatePalette();

        wave.Seek += async ms =>
        {
            if (navigation.SelectedIndex == 5) play.Focus(FocusState.Programmatic);
            await SeekOrSetRepeatAnchor(ms);
        };
        wave.SelectRange += (a, b) =>
        {
            if (b <= a) return;
            if (navigation.SelectedIndex == 5) play.Focus(FocusState.Programmatic);
            Pause();
            SetRange(a, b, start: false, drawn: true);
        };
        wave.SelectCue += InspectCue;
        wave.ViewChanged += () => QueueSpectrum();
        shell.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(Shortcut), true);
        player.MediaOpened += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            mediaOpened = true;
            if (seekTarget is int ms) player.PlaybackSession.Position = TimeSpan.FromMilliseconds(ms);
            if (playing) player.Play();
        });
        player.MediaFailed += (_, args) => DispatcherQueue.TryEnqueue(() =>
        {
            mediaOpened = false;
            Pause();
            Alert("音频播放失败", args.ErrorMessage, InfoBarSeverity.Error);
        });
        player.MediaEnded += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (looping && selection is { } span) { Seek(span.Start); player.Play(); }
            else { Pause(); Seek(Duration); }
        });
        tick.Tick += (_, _) => UpdatePlayback();
        tick.Start();
        Closed += (_, _) => { closed = true; spectrumRequest?.Cancel(); SaveWindowPlacement(); tick.Stop(); player.Dispose(); api.Dispose(); };
        AppWindow.Closing += async (_, args) =>
        {
            if (!allowClose && mutations.CurrentCount == 0)
            {
                args.Cancel = true;
                Alert("当前操作尚未完成", "请先完成或取消当前操作，再关闭窗口。", InfoBarSeverity.Warning);
                return;
            }
            if (allowClose || (jobId is null && reviewDrafts.Count == 0)) return;
            args.Cancel = true;
            if (confirmingClose) return;
            confirmingClose = true;
            try
            {
                var message = jobId is null ? "" : "关闭窗口会停止当前本地任务。";
                if (reviewDrafts.Count > 0) message += "未保存的时间编辑会丢失。";
                allowClose = await Confirm("关闭 Lyrics Studio？", message, "关闭窗口");
                if (allowClose) Close();
            }
            finally { confirmingClose = false; }
        };
        navigation.SelectionChanged += (_, _) =>
        {
            var step = navigation.SelectedIndex;
            if (step < 0) return;
            if (workflowNotice) { notice.IsOpen = false; workflowNotice = false; }
            if (WorkflowRequirement(step) is { } required)
            {
                navigation.SelectedIndex = required.Step;
                bool optional = step == 3;
                Alert(optional ? "普通模式" : "先完成前置步骤", required.Message,
                    optional ? InfoBarSeverity.Informational : InfoBarSeverity.Warning);
                workflowNotice = true;
                return;
            }
            RenderPage();
            scroll.ChangeView(null, 0, null, true);
            if (navigation.SelectedIndex == 5) LocateReviewSpan();
        };
        projects.SelectionChanged += async (_, _) =>
        {
            if (changingProjects || projects.SelectedItem is not ProjectItem item || item.Id == projectId) return;
            var previous = projectId;
            changingProjects = true;
            projects.SelectedItem = (projects.ItemsSource as ProjectItem[])?.FirstOrDefault(p => p.Id == previous);
            changingProjects = false;
            await Run(async () =>
            {
                if (jobId is not null || reviewDrafts.Count > 0)
                    if (!await ConfirmProjectSwitch()) return;
                await OpenProject(item.Id);
            });
        };
        navigation.SelectedIndex = 0;
        shell.Loaded += async (_, _) => await Run(Initialize);
        RestoreWindowPlacement();
    }

    private async Task Initialize()
    {
        if (ready) return;
        await api.StartAsync();
        ready = true;
        await RefreshPresets();
        var list = await RefreshProjects();
        if (list.Length > 0) await OpenProject(list[0].Id, goToReview: false);
        else RenderPage();
    }

    private async Task<ProjectItem[]> RefreshProjects(string? id = null)
    {
        var list = await api.Request<ProjectItem[]>("/api/studio");
        changingProjects = true;
        projects.ItemsSource = list;
        projects.SelectedItem = list.FirstOrDefault(p => p.Id == id);
        changingProjects = false;
        return list;
    }

    private async Task OpenProject(string id, bool goToReview = true)
    {
        var loaded = await api.Request<StudioView>(StudioClient.Studio(id));
        if (closed) return;
        if (projectId != id)
        {
            ResetAudio();
            readingLineId = null;
            selectedLine = loaded.Vocal.FirstOrDefault(v => v.Status != "confirmed")?.Id ?? loaded.Vocal.FirstOrDefault()?.Id;
            reviewDrafts.Clear();
            chosenCandidates.Clear();
            markedRepeatId = null;
            pickingRepeatAnchor = null;
            reviewFilter = ReviewFilter.All;
            displayTrack = manualReview = false;
        }
        view = loaded;
        creating = false;
        changingProjects = true;
        if (projects.ItemsSource is ProjectItem[] list) projects.SelectedItem = list.FirstOrDefault(p => p.Id == id);
        changingProjects = false;
        if (goToReview) navigation.SelectedIndex = WorkflowRequirement(5)?.Step ?? 5;
        else if (WorkflowRequirement(navigation.SelectedIndex) is { } required) navigation.SelectedIndex = required.Step;
        RenderPage();
        await LoadAudio(role);
        if (goToReview && navigation.SelectedIndex == 5) LocateReviewSpan();
        var active = (await api.Request<Job[]>($"/api/projects/{id}/jobs")).FirstOrDefault(j => j.Active);
        if (active is not null && jobId != active.Id) _ = WatchJob(active);
    }

    private async Task Reload(bool redraw = true)
    {
        var id = projectId;
        var data = await api.Request<StudioView>(Base);
        if (closed || projectId != id) return;
        view = data;
        if (redraw) RenderPage();
        await LoadAudio(role);
    }

    private async Task DeleteProject()
    {
        if (view is null) return;
        var id = view.Project.Id;
        if (!await Confirm("删除项目？", $"确定删除「{view.Project.Name}」及其项目内副本？原始导入文件仍在原路径。", "删除")) return;
        await api.Request<object>($"/api/projects/{id}", HttpMethod.Delete);
        view = null;
        reviewDrafts.Clear();
        ResetAudio();
        var list = await RefreshProjects();
        if (list.Length > 0) await OpenProject(list[0].Id);
        else { navigation.SelectedIndex = 0; RenderPage(); }
    }

    private async Task LoadAudio(string desired)
    {
        if (view is null) return;
        if (desired == "vocals" && view.View.Audio.GetValueOrDefault("vocals")?.Available != true) desired = "original";
        var source = view.View.Audio.GetValueOrDefault(desired);
        if (source is not { Available: true }) return;
        role = desired;
        var key = StudioClient.Audio(view.Project.Id, source.AssetId);
        var changed = audioKey != key;
        audioKey = key;
        SyncTrackPicker();
        if (!changed) return;
        var serial = ++audioSerial;
        Pause();
        seekTarget = position;
        mediaOpened = false;
        wave.SetAudio(Duration, null);
        QueueSpectrum();
        player.Source = MediaSource.CreateFromUri(api.UriFor(key + "/playback.wav"));
        try
        {
            var peaks = await api.Request<Peaks>(key + "/peaks");
            if (audioSerial == serial && !closed) wave.SetAudio(Duration, peaks);
        }
        catch { if (audioSerial == serial) audioKey = null; throw; }
    }

    private void SyncTrackPicker()
    {
        changingTrack = true;
        vocalTrack.IsEnabled = audioKey is not null && view?.View.Audio.GetValueOrDefault("vocals")?.Available == true;
        tracks.SelectedIndex = role == "vocals" ? 1 : 0;
        changingTrack = false;
    }

    private void ResetAudio()
    {
        Pause();
        player.Source = null;
        audioSerial++;
        audioKey = null;
        mediaOpened = false;
        seekTarget = null;
        position = 0;
        role = "original";
        SyncTrackPicker();
        ClearRange();
        wave.SetAudio(0, null);
        wave.Position(0);
        QueueSpectrum();
        clock.Text = Stamp(0);
    }

    private void Seek(int ms)
    {
        position = Math.Clamp(ms, 0, Duration);
        seekTarget = position;
        if (mediaOpened) player.PlaybackSession.Position = TimeSpan.FromMilliseconds(position);
        wave.Position(position);
        UpdateSpectrumCursor();
        clock.Text = Stamp(position);
    }

    private void SeekFromUser(int ms)
    {
        if (looping && selection is { } span && (ms < span.Start || ms >= span.End)) SetLooping(false);
        Seek(ms);
    }

    private void Pause()
    {
        player.Pause();
        playing = false;
        play.Content = "播放";
    }

    private void TogglePlayback()
    {
        if (playing) { Pause(); return; }
        if (audioKey is null) return;
        if (looping && selection is { } span && (position < span.Start || position >= span.End)) Seek(span.Start);
        else if (position >= Duration) Seek(0);
        if (mediaOpened) player.Play();
        playing = true;
        play.Content = "暂停";
    }

    private void UpdatePlayback()
    {
        if (!mediaOpened || player.Source is null) return;
        int ms = (int)player.PlaybackSession.Position.TotalMilliseconds;
        if (seekTarget is int target)
        {
            if (Math.Abs(ms - target) > 150) return;
            seekTarget = null;
        }
        if (playing && looping && selection is { } span && ms >= span.End)
        {
            Seek(span.Start);
            player.Play();
            return;
        }
        if (playing && ms >= Duration - 30 && !looping && player.PlaybackSession.PlaybackState == MediaPlaybackState.Paused) Pause();
        position = ms;
        wave.Position(position);
        UpdateSpectrumCursor();
        clock.Text = Stamp(position);
    }

    private void ClearRange()
    {
        selection = null;
        drawnSelection = false;
        SetLooping(false);
        wave.Range(null);
        refreshReviewControls?.Invoke();
        refreshRepeatControls?.Invoke();
    }

    private void SetLooping(bool value)
    {
        looping = value;
        loop.Content = value ? "停止循环" : "循环试听";
    }

    private void SetRange(int startMs, int endMs, bool start, bool reveal = false, bool drawn = false)
    {
        if (endMs <= startMs) return;
        selection = (startMs, endMs);
        drawnSelection = drawn;
        wave.Range(selection);
        if (reveal) wave.Reveal(startMs, endMs);
        SetLooping(start);
        Seek(startMs);
        if (start && !playing) TogglePlayback();
        refreshReviewControls?.Invoke();
        refreshRepeatControls?.Invoke();
    }

    private void ToggleLoop()
    {
        if (looping) { SetLooping(false); return; }
        if (selection is null && navigation.SelectedIndex == 5) LocateReviewSpan();
        if (selection is { } chosen) SetRange(chosen.Start, chosen.End, start: true, drawn: drawnSelection);
        else Alert("请选择试听区间", "在底部波形中拖选一段后即可循环试听。");
    }

    private Task Zoom(double factor) { wave.Zoom(factor, position); return Task.CompletedTask; }

    private async void Shortcut(object sender, KeyRoutedEventArgs e)
    {
        var focus = FocusManager.GetFocusedElement(shell.XamlRoot);
        bool typing = focus is TextBox or NumberBox or ComboBoxItem or ComboBox { IsDropDownOpen: true };
        bool Down(VirtualKey key) => Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (e.Key == VirtualKey.Escape && pickingRepeatAnchor is not null && !typing)
        {
            pickingRepeatAnchor = null;
            UpdateRepeatWave();
            e.Handled = true;
            return;
        }
        if (typing || Down(VirtualKey.Menu) || Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows)) return;
        bool control = Down(VirtualKey.Control);
        bool repeat = e.KeyStatus.WasKeyDown;
        if (reviewShortcut?.Invoke(e.Key, Down(VirtualKey.Shift), control, repeat) is { } action)
        {
            e.Handled = true;
            await Run(action);
            return;
        }
        if (control || repeat) return;
        if (e.Key == VirtualKey.Space && focus is not (ButtonBase or ComboBox or Slider)) { TogglePlayback(); e.Handled = true; }
        if (e.Key == VirtualKey.L) { ToggleLoop(); e.Handled = true; }
    }

    private Task ToggleTheme()
    {
        var next = shell.ActualTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
        shell.RequestedTheme = next;
        return Task.CompletedTask;
    }

    private async Task Run(Func<Task> work)
    {
        if (!await mutations.WaitAsync(0)) return;
        try { await work(); }
        catch (Exception ex) when (!closed) { Alert("操作未完成", ex.Message, InfoBarSeverity.Error); }
        finally { mutations.Release(); }
    }

    private void Alert(string title, string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        workflowNotice = false;
        notice.Title = title;
        notice.Message = message;
        notice.Severity = severity;
        notice.Visibility = Visibility.Visible;
        notice.IsOpen = true;
    }

    private void Place(FrameworkElement element, int row, int col, int span = 1)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, col);
        Grid.SetColumnSpan(element, span);
        shell.Children.Add(element);
    }

    private static TextBlock Caption(string text, double size = 13) => new()
    {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
    };
    private static TextBlock Heading(string text, double size = 28)
    {
        var label = Caption(text, size);
        label.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        return label;
    }
    private static StackPanel Row(params UIElement[] controls) => Arrange(Orientation.Horizontal, 8, controls);
    private static FlowPanel Flow(params UIElement[] controls)
    {
        var panel = new FlowPanel();
        foreach (var control in controls) panel.Children.Add(control);
        return panel;
    }
    private static StackPanel Column(params UIElement[] controls) => Arrange(Orientation.Vertical, 9, controls);
    private static StackPanel Arrange(Orientation orientation, double spacing, UIElement[] controls)
    {
        var panel = new StackPanel { Orientation = orientation, Spacing = spacing };
        foreach (var control in controls) panel.Children.Add(control);
        return panel;
    }
    private Border Card(UIElement content, Thickness? padding = null) => new()
    {
        Child = content, CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(1),
        Padding = padding ?? new Thickness(17),
        Background = cardFill,
        BorderBrush = cardStroke,
    };
    private Button Action(string title, Func<Task> work, bool primary = false)
    {
        var button = new Button { Content = title, MinHeight = 32 };
        if (primary) StyleAccent(button);
        button.Click += async (_, _) => await Run(work);
        return button;
    }
    private static ComboBox Choices(params string[] values) => new() { ItemsSource = values, SelectedIndex = 0, MinWidth = 76 };
    private static string Stamp(int ms)
    {
        var time = TimeSpan.FromMilliseconds(Math.Abs((long)ms));
        return (ms < 0 ? "−" : "") + time.ToString(time.TotalHours >= 1 ? @"hh\:mm\:ss\.fff" : @"mm\:ss\.fff");
    }

    private async Task<string?> Pick(params string[] extensions)
    {
        var picker = new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        foreach (var ext in extensions) picker.FileTypeFilter.Add(ext);
        return (await picker.PickSingleFileAsync())?.Path;
    }

    private async Task<bool> Confirm(string title, string text, string action)
    {
        var dialog = new ContentDialog { Title = title, Content = Caption(text), PrimaryButtonText = action,
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, XamlRoot = shell.XamlRoot };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task ImageDialog(string title, byte[] bytes)
    {
        var image = await ImageFrom(bytes);
        image.MaxWidth = 720;
        image.MaxHeight = 400;
        await new ContentDialog { Title = title, Content = image, CloseButtonText = "关闭", XamlRoot = shell.XamlRoot }.ShowAsync();
    }

    private static async Task<Image> ImageFrom(byte[] bytes)
    {
        using var stream = new InMemoryRandomAccessStream();
        using var writer = new DataWriter(stream);
        writer.WriteBytes(bytes);
        await writer.StoreAsync();
        writer.DetachStream();
        stream.Seek(0);
        var bitmap = new BitmapImage();
        await bitmap.SetSourceAsync(stream);
        return new Image { Source = bitmap, Stretch = Stretch.Uniform };
    }
}
