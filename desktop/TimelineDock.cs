using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace LyricsStudio;

internal sealed partial class StudioWindow
{
    private readonly Image spectrumImage = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
    private readonly Grid spectrumPlot = new() { Height = 94 };
    private readonly TextBlock spectrumLabel = Caption("");
    private readonly Rectangle spectrumCursor = new() { Width = 1.5, HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false };
    private Border? spectrumCard;
    private bool spectrumOpen;
    private CancellationTokenSource? spectrumRequest;
    private (string Audio, int Start, int End)? spectrumTarget, spectrumShown;
    private readonly Slider volume = new() { Minimum = 0, Maximum = 100, Value = 100, StepFrequency = 1, Width = 90 };
    private readonly ToggleButton mute = new();

    private FrameworkElement PlaybackVolume()
    {
        var level = Caption("100%", 11);
        level.MinWidth = 32;
        level.Foreground = mutedText;
        level.HorizontalAlignment = HorizontalAlignment.Right;
        AutomationProperties.SetName(volume, "播放音量");
        AutomationProperties.SetName(mute, "播放静音");
        void UpdateVolume()
        {
            player.Volume = volume.Value / 100;
            player.IsMuted = mute.IsChecked == true;
            mute.Content = player.IsMuted ? "已静音" : "音量";
            ToolTipService.SetToolTip(mute, player.IsMuted ? "取消静音" : "静音");
            level.Text = $"{volume.Value:0}%";
        }
        volume.ValueChanged += (_, _) =>
        {
            if (mute.IsChecked == true) mute.IsChecked = false;
            UpdateVolume();
        };
        mute.Checked += (_, _) => UpdateVolume();
        mute.Unchecked += (_, _) => UpdateVolume();
        UpdateVolume();
        return Row(mute, volume, level);
    }

    private DisplayTime? DisplayFor(Vocal line) =>
        (line.Status == "confirmed" ? view?.Display : view?.DraftDisplay)?.FirstOrDefault(d => d.Id == line.Id);

    private void RefreshTimeline()
    {
        var cues = new List<TimelineCue>();
        if (!creating && view is { } data)
        {
            var recommendations = data.Review.ToDictionary(r => r.Id, r => r.Suggested);
            var displays = (data.DraftDisplay ?? data.Display).ToDictionary(d => d.Id);
            foreach (var row in data.Vocal)
            {
                var suggestion = recommendations.GetValueOrDefault(row.Id);
                bool confirmed = row.Status == "confirmed";
                if ((row.StartMs ?? suggestion?.StartMs) is int start && (row.EndMs ?? suggestion?.EndMs) is int end)
                    cues.Add(new TimelineCue(row.Id, start, end, false, confirmed));
                if (displays.TryGetValue(row.Id, out var display))
                    cues.Add(new TimelineCue(row.Id, display.StartMs, display.EndMs, true, confirmed));
            }
        }
        wave.SetTimeline(creating ? [] : view?.ExcludedSpans ?? [], [.. cues]);
        UpdateTimelineHighlight();
        QueueSpectrum();
    }

    private void UpdateTimelineHighlight()
    {
        var id = !creating && navigation.SelectedIndex == 5 ? selectedLine : null;
        var draft = id is not null && reviewDraft is { Start: int start, End: int end } && end > start
            ? new TimelineCue(id, start, end, displayTrack, false) : null;
        wave.Highlight(id, draft);
    }

    private void InspectCue(string id) => InspectCue(id, false);

    private void InspectCue(string id, bool display)
    {
        if (creating || view?.Vocal.FirstOrDefault(v => v.Id == id) is not { } line) return;
        if (reviewFilter != ReviewFilter.All && !PassesReviewFilter(line, OverlappingReviewLines(view))) reviewFilter = ReviewFilter.All;
        displayTrack = display && line.Status == "confirmed";
        SelectLine(line);
        if (navigation.SelectedIndex != 5) navigation.SelectedIndex = 5;
        else RenderPage();
    }

    private FrameworkElement TimelineLegend()
    {
        var legend = Flow(Caption("上轨 演唱", 11), Caption("下轨 字幕", 11),
            Caption("实色 已确认　·　浅色 自动候选　·　红色 同轨重叠　·　金色虚线 候选预览", 11));
        foreach (var label in legend.Children.OfType<TextBlock>()) label.Foreground = mutedText;
        ToolTipService.SetToolTip(legend, "点击演唱色块打开对应歌词，点击字幕轨仅移动播放头。拖动可选区间。");
        return legend;
    }

    private Border SpectrumPanel()
    {
        spectrumLabel.Foreground = mutedText;
        spectrumPlot.Background = canvasFill;
        spectrumCursor.Fill = new SolidColorBrush(PaletteColor(0xFFB382));
        spectrumCursor.Visibility = Visibility.Collapsed;
        spectrumPlot.Children.Add(spectrumImage);
        spectrumPlot.Children.Add(spectrumCursor);
        spectrumPlot.SizeChanged += (_, _) => UpdateSpectrumCursor(false);
        spectrumPlot.PointerPressed += (_, e) =>
        {
            if (spectrumShown is not { } span || spectrumPlot.ActualWidth <= 0) return;
            var x = Math.Clamp(e.GetCurrentPoint(spectrumPlot).Position.X / spectrumPlot.ActualWidth, 0, 1);
            SeekFromUser(span.Start + (int)Math.Round((span.End - span.Start) * x));
            e.Handled = true;
        };
        ToolTipService.SetToolTip(spectrumPlot, "单击频谱定位播放头。");
        var content = Column(spectrumLabel, spectrumPlot);
        content.Spacing = 6;
        var panel = Card(content, new Thickness(10, 6, 10, 8));
        panel.Margin = new Thickness(12, 0, 12, 8);
        panel.Visibility = Visibility.Collapsed;
        return spectrumCard = panel;
    }

    private Task ToggleSpectrum()
    {
        if (creating || audioKey is null) throw new InvalidOperationException("请先打开音频项目。");
        spectrumOpen = !spectrumOpen;
        QueueSpectrum();
        return Task.CompletedTask;
    }

    private void QueueSpectrum()
    {
        if (spectrumCard is null || closed) return;
        if (!spectrumOpen || creating || projectId is null || audioKey is null || Duration == 0)
        {
            spectrumCard.Visibility = Visibility.Collapsed;
            spectrumRequest?.Cancel();
            spectrumTarget = spectrumShown = null;
            spectrumImage.Source = null;
            return;
        }
        spectrumCard.Visibility = Visibility.Visible;
        var start = Math.Clamp(wave.VisibleStart, 0, Duration - 1);
        var end = Math.Clamp(wave.VisibleEnd, start + 1, Duration);
        if (end - start > 30000)
        {
            if (spectrumTarget is { } pending && pending.Audio == audioKey && pending.Start >= start && pending.End <= end &&
                pending.Start <= position && position < pending.End) return;
            start = Math.Clamp(position - 15000, start, end - 30000);
            end = start + 30000;
        }
        var target = (audioKey, start, end);
        if (spectrumTarget == target) return;
        spectrumTarget = target;
        spectrumRequest?.Cancel();
        var request = new CancellationTokenSource();
        spectrumRequest = request;
        _ = LoadSpectrum(target, $"{Base}/spectrum.png?role={role}&start={start}&end={end}", request);
    }

    private async Task LoadSpectrum((string Audio, int Start, int End) target, string route, CancellationTokenSource request)
    {
        try
        {
            await Task.Delay(160, request.Token);
            spectrumShown = null;
            spectrumImage.Source = null;
            UpdateSpectrumCursor(false);
            spectrumLabel.Text = $"频谱 · 正在加载 {Stamp(target.Start)} – {Stamp(target.End)}";
            var image = await ImageFrom((await api.File(route, cancellation: request.Token)).Bytes);
            if (request.IsCancellationRequested || closed) return;
            spectrumImage.Source = image.Source;
            spectrumShown = target;
            spectrumLabel.Text = $"频谱 · {(role == "vocals" ? "分离人声" : "原音轨")}  {Stamp(target.Start)} – {Stamp(target.End)}";
            UpdateSpectrumCursor(false);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) when (!closed && !request.IsCancellationRequested)
        {
            spectrumLabel.Text = $"频谱加载失败 · {error.Message}";
        }
        finally
        {
            if (spectrumRequest == request) spectrumRequest = null;
            request.Dispose();
        }
    }

    private void UpdateSpectrumCursor(bool follow = true)
    {
        if (!spectrumOpen || spectrumCard?.Visibility != Visibility.Visible) return;
        var visible = spectrumShown is { } span && position >= span.Start && position <= span.End;
        spectrumCursor.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible && spectrumShown is { } shown)
        {
            spectrumCursor.Margin = new Thickness(Math.Max(0, spectrumPlot.ActualWidth - spectrumCursor.Width) *
                (position - shown.Start) / (shown.End - shown.Start), 0, 0, 0);
        }
        if (follow && spectrumTarget is { } target && position >= wave.VisibleStart && position < wave.VisibleEnd &&
            (position < target.Start || position >= target.End))
            QueueSpectrum();
    }
}
