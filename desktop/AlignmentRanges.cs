using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LyricsStudio;

internal sealed partial class StudioWindow
{
    private string? markedRepeatId;
    private (string Id, bool Last)? pickingRepeatAnchor;
    private Action? refreshRepeatControls;

    private static string RangeLabel(int start, int end) => $"{Stamp(start)} – {Stamp(end)}";

    private async Task ExcludeSelection()
    {
        if (view is null || creating || !drawnSelection || selection is not { } span)
            throw new InvalidOperationException("请先在底部波形上拖出要排除的区间。");
        var intersects = view.Vocal.Any(v => v.StartMs < span.End && v.EndMs > span.Start);
        var note = intersects ? "选区与已确认歌词相交，已确认的字幕仍会保留。" : "此区间会从后续自动对齐中排除。";
        if (!await Confirm("排除 " + RangeLabel(span.Start, span.End) + "？", note, "排除")) return;
        await SaveExclusions([.. view.ExcludedSpans ?? [], new AudioSpan(span.Start, span.End)]);
    }

    private async Task SaveExclusions(AudioSpan[] spans)
    {
        view = await api.Request<StudioView>(Base + "/excluded-spans", HttpMethod.Put, spans);
        RenderPage();
    }

    private Border AlignmentRangesCard()
    {
        var ranges = view?.ExcludedSpans ?? [];
        var content = Column(Heading("排除区间", 21),
            Caption("在底部波形拖选前歌或需要留白的段落，然后点「排除选区」。橙色区域会跳过自动对齐。"));
        foreach (var span in ranges)
            content.Children.Add(Flow(Caption(RangeLabel(span.StartMs, span.EndMs)),
                Action("定位", () => Locate(span.StartMs, span.EndMs)),
                Action("移除", () => SaveExclusions(ranges.Where(x => x != span).ToArray()))));
        content.Children.Add(Heading("重复段字幕", 21));
        content.Children.Add(Caption("为需要出字幕的重复演唱复制已有双语歌词。在波形上标首句、末句的实际起唱点，帮助模型在搜索范围内找到正确段落。"));
        content.Children.Add(Action("追加重复歌词", AppendRepeat));
        var repeats = view?.Repeats ?? [];
        if (!repeats.Any(r => r.Id == markedRepeatId)) markedRepeatId = repeats.LastOrDefault()?.Id;
        var controls = new List<Action>();
        foreach (var repeat in repeats)
        {
            var lines = repeat.LineIds.Select(id => view!.Vocal.First(v => v.Id == id)).ToArray();
            var first = lines[0];
            var last = lines[^1];
            var status = Caption("");
            var locate = Action("定位", () =>
            {
                pickingRepeatAnchor = null;
                markedRepeatId = repeat.Id;
                UpdateRepeatWave();
                return Locate(repeat.StartMs, repeat.EndMs);
            });
            var markFirst = Action("标首句起唱", () => ArmRepeatAnchor(repeat, last: false));
            var markLast = Action("标末句起唱", () => ArmRepeatAnchor(repeat, last: true));
            if (lines.Length == 1) markLast.Visibility = Visibility.Collapsed;
            var resize = Action("用波形选区重划范围", () => ResizeRepeat(repeat));
            var align = Action("对齐此重复段", () => Align(role, repeat: repeat.Id), true);
            var inspect = Action("检查歌词", () =>
            {
                reviewFilter = ReviewFilter.All;
                SelectLine(lines.FirstOrDefault(v => v.Status != "confirmed") ?? first);
                return Go(5);
            });
            var undo = Action("撤销上次范围或锚点修改", async () =>
            {
                view = await api.Request<StudioView>($"{Base}/repeats/{repeat.Id}/undo", HttpMethod.Post);
                ShowChangedRepeat(repeat.Id);
            });
            var remove = Action("撤销追加…", () => UndoRepeatAppend(repeat));
            undo.Visibility = repeat.PreviousSettings is null ? Visibility.Collapsed : Visibility.Visible;
            remove.Visibility = repeats[^1].Id == repeat.Id && lines.All(v => v.Status != "confirmed")
                ? Visibility.Visible : Visibility.Collapsed;
            controls.Add(() =>
            {
                markFirst.IsEnabled = jobId is null && first.Status != "confirmed";
                markLast.IsEnabled = jobId is null && last.Status != "confirmed";
                resize.IsEnabled = jobId is null && drawnSelection;
                align.IsEnabled = jobId is null && lines.Any(v => v.Status != "confirmed");
                undo.IsEnabled = remove.IsEnabled = jobId is null;
                var firstMs = first.StartMs ?? repeat.FirstAnchorMs;
                var lastMs = last.StartMs ?? repeat.LastAnchorMs;
                var summary = $"首句起唱 {AnchorLabel(firstMs, first)}";
                if (lines.Length > 1) summary += $" · 末句起唱 {AnchorLabel(lastMs, last)}";
                status.Text = pickingRepeatAnchor is { } pick && pick.Id == repeat.Id
                    ? $"请在波形点一下{(pick.Last ? "末句" : "首句")}的起唱位置，按 Esc 取消。" : summary;
                status.Foreground = pickingRepeatAnchor?.Id == repeat.Id ? accentInk : mutedText;
            });
            content.Children.Add(Card(Column(
                Heading($"{RangeLabel(repeat.StartMs, repeat.EndMs)} · {lines.Length} 句", 16),
                Caption(lines.Length == 1 ? first.Ja : $"首句　{first.Ja}\n末句　{last.Ja}"), status,
                Flow(locate, markFirst, markLast, resize), Flow(align, inspect, undo, remove))));
        }
        refreshRepeatControls = () => controls.ForEach(update => update());
        UpdateRepeatWave();
        return Card(content);
    }

    private static string AnchorLabel(int? ms, Vocal line) => ms is int time
        ? Stamp(time) + (line.Status == "confirmed" ? "（已确认）" : "") : "未标记";

    private void UpdateRepeatWave()
    {
        var repeat = navigation.SelectedIndex == 4 && !creating
            ? (view?.Repeats ?? []).FirstOrDefault(r => r.Id == markedRepeatId) : null;
        wave.RepeatMarkers(repeat is null ? null : new AudioSpan(repeat.StartMs, repeat.EndMs),
            repeat is null ? null : view!.Vocal.First(v => v.Id == repeat.LineIds[0]).StartMs ?? repeat.FirstAnchorMs,
            repeat is null || repeat.LineIds.Length == 1 ? null : view!.Vocal.First(v => v.Id == repeat.LineIds[^1]).StartMs ?? repeat.LastAnchorMs,
            repeat is not null && pickingRepeatAnchor?.Id == repeat.Id);
        refreshRepeatControls?.Invoke();
    }

    private Task ArmRepeatAnchor(RepeatSpan repeat, bool last)
    {
        Pause();
        bool switchRepeat = markedRepeatId != repeat.Id;
        markedRepeatId = repeat.Id;
        pickingRepeatAnchor = (repeat.Id, last);
        if (switchRepeat) wave.Reveal(repeat.StartMs, repeat.EndMs);
        UpdateRepeatWave();
        return Task.CompletedTask;
    }

    private async Task SeekOrSetRepeatAnchor(int ms)
    {
        if (pickingRepeatAnchor is not { } pick) { SeekFromUser(ms); return; }
        await Run(async () =>
        {
            var repeat = view!.Repeats!.First(r => r.Id == pick.Id);
            await SaveRepeatSettings(repeat, repeat.StartMs, repeat.EndMs,
                pick.Last ? repeat.FirstAnchorMs : ms, pick.Last ? ms : repeat.LastAnchorMs);
            SeekFromUser(ms);
        });
    }

    private async Task ResizeRepeat(RepeatSpan repeat)
    {
        if (!drawnSelection || selection is not { } area)
            throw new InvalidOperationException("请先在波形上拖选新的搜索范围。");
        int? Keep(int? ms) => ms >= area.Start && ms < area.End ? ms : null;
        var first = Keep(repeat.FirstAnchorMs);
        var last = Keep(repeat.LastAnchorMs);
        if ((first != repeat.FirstAnchorMs || last != repeat.LastAnchorMs) &&
            !await Confirm("重划重复段范围？", "落在新选区外的锚点会清除，可以撤销本次修改。", "重划")) return;
        await SaveRepeatSettings(repeat, area.Start, area.End, first, last);
    }

    private async Task SaveRepeatSettings(RepeatSpan repeat, int start, int end, int? first, int? last)
    {
        view = await api.Request<StudioView>($"{Base}/repeats/{repeat.Id}", HttpMethod.Put,
            new { start_ms = start, end_ms = end, first_anchor_ms = first, last_anchor_ms = last });
        ShowChangedRepeat(repeat.Id);
    }

    private void ShowChangedRepeat(string id)
    {
        markedRepeatId = id;
        pickingRepeatAnchor = null;
        RenderPage();
    }

    private async Task UndoRepeatAppend(RepeatSpan repeat)
    {
        if (!await Confirm("撤销追加重复段？", "该段尚未确认的歌词、候选和时间草稿会移出工程。", "撤销追加")) return;
        view = await api.Request<StudioView>($"{Base}/repeats/{repeat.Id}", HttpMethod.Delete);
        foreach (string id in repeat.LineIds)
        {
            reviewDrafts.Remove((id, false));
            reviewDrafts.Remove((id, true));
            chosenCandidates.Remove(id);
        }
        if (repeat.LineIds.Contains(selectedLine)) selectedLine = null;
        ClearRange();
        ShowChangedRepeat(view.Repeats?.LastOrDefault()?.Id ?? "");
    }

    private Task Locate(int start, int end)
    {
        Pause();
        SetRange(start, end, start: false, reveal: true);
        return Task.CompletedTask;
    }

    private async Task AppendRepeat()
    {
        if (view?.Vocal is not { Length: > 0 } lyrics) return;
        var latest = Math.Max(lyrics.Max(v => v.EndMs ?? 0), view.Repeats?.Max(r => (int?)r.EndMs) ?? 0);
        var labels = lyrics.Select((v, i) => $"{i + 1}. {v.Ja}").ToArray();
        var first = Choices(labels);
        first.Header = "复制歌词从";
        first.SelectedIndex = Math.Max(0, lyrics.Length - 8);
        first.MaxWidth = 360;
        var last = Choices(labels);
        last.Header = "复制到（含此句）";
        last.SelectedIndex = lyrics.Length - 1;
        last.MaxWidth = 360;
        var start = Number("对齐起点（ms）", selection is { } s && s.Start >= latest ? s.Start : Math.Max(position, latest), Duration);
        var end = Number("对齐终点（ms）", selection is { } e && e.Start >= latest ? e.End : Duration, Duration);
        var dialog = new ContentDialog
        {
            Title = "追加重复歌词", Content = Column(first, last, Flow(start, end)),
            PrimaryButtonText = "追加", CloseButtonText = "取消", XamlRoot = shell.XamlRoot,
        };
        dialog.PrimaryButtonClick += (_, args) => args.Cancel = first.SelectedIndex > last.SelectedIndex ||
            first.SelectedIndex < 0 || last.SelectedIndex < 0 || double.IsNaN(start.Value) || double.IsNaN(end.Value) ||
            start.Value < latest || end.Value <= start.Value;
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var ids = lyrics[first.SelectedIndex..(last.SelectedIndex + 1)].Select(v => v.Id).ToArray();
        view = await api.Request<StudioView>(Base + "/repeats", HttpMethod.Post,
            new { line_ids = ids, start_ms = (int)start.Value, end_ms = (int)end.Value });
        var repeat = view.Repeats![^1];
        ShowChangedRepeat(repeat.Id);
        await Locate(repeat.StartMs, repeat.EndMs);
        Alert("歌词已追加", "可以标记首句和末句起唱，再点「对齐此重复段」。", InfoBarSeverity.Success);
    }
}
