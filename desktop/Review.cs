using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace LyricsStudio;

internal sealed partial class StudioWindow
{
    private enum ReviewFilter { All, Pending, Overlap }
    private ReviewFilter reviewFilter;
    private Func<VirtualKey, bool, bool, bool, Func<Task>?>? reviewShortcut;
    private sealed record Draft(int? Start, int? End, int? FadeIn = null, int? FadeOut = null);
    private readonly Dictionary<(string Line, bool Display), Draft> reviewDrafts = [];
    private readonly Dictionary<string, Candidate> chosenCandidates = [];
    private Action? refreshReviewControls;
    private bool displayTrack;
    private Draft? reviewDraft => selectedLine is { } id ? reviewDrafts.GetValueOrDefault((id, displayTrack)) : null;

    private (int Start, int End)? CurrentSpan()
    {
        if (Line is not { } line) return null;
        return ValidSpan(reviewDraft ?? BakedTime(line, LineReview, displayTrack));
    }

    private Draft BakedTime(Vocal line, Review? review, bool display)
    {
        if (display)
        {
            var time = DisplayFor(line);
            return new Draft(time?.StartMs, time?.EndMs, time?.FadeInMs, time?.FadeOutMs);
        }
        return new Draft(line.StartMs ?? review?.Suggested?.StartMs, line.EndMs ?? review?.Suggested?.EndMs);
    }

    private (int Start, int End)? ValidSpan(Draft time) =>
        time.Start is int a && time.End is int b && a >= 0 && b > a && b <= Duration ? (a, b) : null;

    private void SelectLine(Vocal lyric)
    {
        selectedLine = lyric.Id;
        UpdateTimelineHighlight();
        LocateReviewSpan();
    }

    private void LocateReviewSpan()
    {
        Pause();
        ClearRange();
        var span = CurrentSpan();
        if (span is null && !displayTrack &&
            LineReview?.Candidates.FirstOrDefault(c => c.StartMs is int a && c.EndMs is int b && b > a) is
                { StartMs: int start, EndMs: int end })
            span = (start, end);
        if (span is not { } target) return;
        wave.EnsureVisible(target.Start, target.End);
        SetRange(target.Start, target.End, start: false);
    }

    private void ReviewPage()
    {
        var data = view!;
        var overlaps = OverlappingReviewLines(data);
        var visible = data.Vocal.Where(v => PassesReviewFilter(v, overlaps)).ToArray();
        var done = data.Vocal.Count(v => v.Status == "confirmed");
        var nextPending = Action("下一待复核句", () => { AdvanceReview(); return Task.CompletedTask; });
        void UpdateNextPending() => nextPending.IsEnabled = visible.Any(v => v.Id != selectedLine && v.Status != "confirmed");
        UpdateNextPending();
        var filter = Choices("全部歌词", "仅待复核", "仅重叠");
        filter.SelectedIndex = (int)reviewFilter;
        AutomationProperties.SetName(filter, "人工检查筛选");
        filter.SelectionChanged += (_, _) =>
        {
            if (filter.SelectedIndex < 0 || filter.SelectedIndex == (int)reviewFilter) return;
            reviewFilter = (ReviewFilter)filter.SelectedIndex;
            RenderPage();
        };
        page.Children.Add(Flow(Heading(done < data.Vocal.Length ? $"待复核 {data.Vocal.Length - done} / {data.Vocal.Length} 句"
            : $"已复核全部 {done} 句", 19), filter, nextPending));
        var shortcutHelp = Caption("空格 播放/暂停　L 循环本句　C 试听候选　V 填入候选　I / O 设起点 / 终点\nA / D 微调起点　J / K 微调终点（10 ms，按住 Shift 为 1 ms）　Ctrl+Enter 确认并到下一句", 12);
        shortcutHelp.Foreground = mutedText;
        page.Children.Add(shortcutHelp);
        if (visible.Length == 0)
        {
            page.Children.Add(Card(Caption(reviewFilter == ReviewFilter.Overlap ? "当前没有同轨时间重叠。" : "当前没有待复核歌词。")));
            return;
        }
        if (!visible.Any(v => v.Id == selectedLine))
        {
            SelectLine(visible[0]);
            UpdateNextPending();
        }
        var table = new Grid { ColumnSpacing = 14, RowSpacing = 14 };
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4, GridUnitType.Star) });
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6, GridUnitType.Star) });
        table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var list = new ListView { MinHeight = 280, MaxHeight = 440, SelectionMode = ListViewSelectionMode.Single };
        for (int i = 0; i < data.Vocal.Length; i++)
        {
            var row = data.Vocal[i];
            if (!PassesReviewFilter(row, overlaps)) continue;
            var reason = data.Review.FirstOrDefault(r => r.Id == row.Id);
            var status = row.Locked ? "已锁定" : row.Status == "confirmed" ? "已确认" : reason?.Suggested is not null ? "待复核 · 有推荐" :
                reason?.Candidates.Any(c => c.StartMs is not null && c.EndMs is not null) == true ? "待复核 · 请试听候选" : "待复核 · 无可用候选";
            if (overlaps.Contains(row.Id)) status += " · 时间重叠";
            var translation = Caption(row.Zh);
            translation.Foreground = mutedText;
            var state = Caption(status, 12);
            state.Foreground = row.Status == "confirmed" ? mutedText : accentInk;
            var lyrics = Column(Caption($"{i + 1:D2}   {row.Ja}", 15), translation, state);
            lyrics.Spacing = 4;
            var item = new ListViewItem { Padding = new Thickness(20, 9, 10, 9), Content = lyrics,
                HorizontalContentAlignment = HorizontalAlignment.Stretch };
            StyleSelection(item);
            list.Items.Add(item);
        }
        list.SelectedIndex = Array.FindIndex(visible, v => v.Id == selectedLine);
        list.Loaded += (_, _) =>
        {
            if (list.SelectedItem is not ListViewItem item) return;
            list.ScrollIntoView(item);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (list.IsLoaded && navigation.SelectedIndex == 5 && ReferenceEquals(list.SelectedItem, item) &&
                    !item.Focus(FocusState.Programmatic)) list.Focus(FocusState.Programmatic);
            });
        };
        table.Children.Add(Card(list, new Thickness(6)));
        var editor = new StackPanel { Spacing = 10 };
        var panel = Card(editor);
        Grid.SetColumn(panel, 1);
        table.Children.Add(panel);
        table.SizeChanged += (_, e) =>
        {
            bool stacked = e.NewSize.Width < 750;
            table.ColumnDefinitions[1].Width = stacked ? new GridLength(0) : new GridLength(6, GridUnitType.Star);
            table.ColumnSpacing = stacked ? 0 : 14;
            Grid.SetColumn(panel, stacked ? 0 : 1);
            Grid.SetRow(panel, stacked ? 1 : 0);
            list.MinHeight = stacked ? 160 : 280;
            list.MaxHeight = stacked ? 240 : 440;
        };
        page.Children.Add(table);
        PopulateEditor(editor);
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedIndex < 0) return;
            SelectLine(visible[list.SelectedIndex]);
            PopulateEditor(editor);
            UpdateNextPending();
        };
    }

    private void PopulateEditor(StackPanel editor)
    {
        reviewShortcut = null;
        editor.Children.Clear();
        wave.PreviewCandidate(null);
        if (Line is not { } vocal) return;
        editor.Children.Add(Heading(vocal.Ja, 19));
        editor.Children.Add(Caption(vocal.Zh, 15));
        var review = LineReview;
        var options = review?.Candidates ?? [];
        if (review?.Suggested is { } adjusted && adjusted.Issues.Contains("overlap_adjusted"))
            options = [adjusted, .. options];
        static (string Model, string AudioRole, int? Start, int? End) CandidateKey(Candidate candidate) =>
            (candidate.Model, candidate.AudioRole, candidate.StartMs, candidate.EndMs);
        options = options.GroupBy(CandidateKey)
            .Select(group => group.FirstOrDefault(candidate => candidate.LatestRerun) ?? group.First())
            .ToArray();
        var candidateHeading = Heading("多模型候选", 14);
        var candidates = new ListView
        {
            MaxHeight = 144,
            SelectionMode = ListViewSelectionMode.Single,
            IsItemClickEnabled = true,
            Padding = new Thickness(4),
            Background = chromeFill,
            BorderBrush = cardStroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
        };
        AutomationProperties.SetLabeledBy(candidates, candidateHeading);
        foreach (var candidate in options)
        {
            var label = (candidate.LatestRerun ? "本次重跑 · " : "") + candidate;
            var item = new ListViewItem
            {
                Content = Caption(label), Tag = candidate, MinHeight = 32,
                Padding = new Thickness(18, 5, 10, 5),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetName(item, label);
            ToolTipService.SetToolTip(item, candidate.Model);
            StyleSelection(item);
            candidates.Items.Add(item);
        }
        var preferred = chosenCandidates.GetValueOrDefault(vocal.Id) ?? review?.Suggested;
        var match = preferred is null ? null : options.FirstOrDefault(c => CandidateKey(c) == CandidateKey(preferred));
        candidates.SelectedIndex = Array.IndexOf(options, match ?? options.FirstOrDefault(c => c.StartMs is int a && c.EndMs > a)
            ?? options.FirstOrDefault());
        candidates.Loaded += (_, _) => { if (candidates.SelectedItem is { } item) candidates.ScrollIntoView(item); };
        Candidate? SelectedCandidate() => (candidates.SelectedItem as ListViewItem)?.Tag as Candidate;
        void PreviewCandidate(Candidate? candidate, bool focus = false)
        {
            if (!displayTrack)
                wave.PreviewCandidate(candidate is { StartMs: int a, EndMs: int b } && b > a ? (a, b) : null, focus);
        }
        var details = Caption("");
        details.Foreground = mutedText;
        var audition = Action("试听候选", () =>
        {
            return SelectedCandidate() is { StartMs: int a, EndMs: int b } c && b > a
                ? Audition(c.AudioRole, a, b) : Task.CompletedTask;
        });
        Task UseSelectedCandidate()
        {
            if (SelectedCandidate() is not { StartMs: int a, EndMs: int b } || b <= a)
                return Task.CompletedTask;
            displayTrack = false;
            var time = new Draft(a, b);
            if (time == BakedTime(vocal, review, false)) reviewDrafts.Remove((vocal.Id, false));
            else reviewDrafts[(vocal.Id, false)] = time;
            SelectLine(vocal);
            PopulateEditor(editor);
            return Task.CompletedTask;
        }
        var useCandidate = Action("填入演唱时间", UseSelectedCandidate);
        void CandidateDetails()
        {
            var spread = review?.OnsetSpreadMs is int ms && ms > 0 ? $"模型起唱差 {ms} ms" : null;
            var item = SelectedCandidate();
            details.Text = item is not null
                ? string.Join(" · ", new[] { spread, item.Crosscheck is not null ? "波形与模型一致" : null }
                    .OfType<string>().Concat(item.Issues.Select(IssueName)).Distinct())
                : "暂无模型候选，可在波形上拖选本句的演唱区间。";
            details.Visibility = details.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            bool timed = item is { StartMs: int a, EndMs: int b } && b > a;
            audition.IsEnabled = timed;
            useCandidate.IsEnabled = timed && !vocal.Locked;
        }
        candidates.SelectionChanged += (_, _) =>
        {
            if (SelectedCandidate() is { } candidate) chosenCandidates[vocal.Id] = candidate;
            CandidateDetails();
            PreviewCandidate(SelectedCandidate(), focus: true);
        };
        candidates.ItemClick += (_, e) => PreviewCandidate((e.ClickedItem as ListViewItem)?.Tag as Candidate, focus: true);
        CandidateDetails();
        PreviewCandidate(SelectedCandidate());
        var rerun = Action("重跑本句", () => Align(role, vocal.Id,
            window: drawnSelection && selection is { } area ? new AudioSpan(area.Start, area.End) : null));
        ToolTipService.SetToolTip(rerun, "邻句占用本句时，先在底部波形拖出本句实际出现的范围，再重跑。");
        var candidateGroup = options.Length > 0
            ? Column(candidateHeading, candidates, Flow(audition, useCandidate), details)
            : Column(candidateHeading, details);
        candidateGroup.Spacing = 6;
        if (!displayTrack) editor.Children.Add(candidateGroup);

        var track = Action(displayTrack ? "返回演唱时间" : "调整字幕显示时间", () =>
        {
            displayTrack = !displayTrack;
            UpdateTimelineHighlight();
            PopulateEditor(editor);
            return Task.CompletedTask;
        });
        track.IsEnabled = displayTrack || vocal.Status == "confirmed";
        editor.Children.Add(Flow(Heading(displayTrack ? "字幕显示时间" : "实际演唱时间", 14), track));
        var fallback = BakedTime(vocal, review, displayTrack);
        var draft = reviewDraft ?? fallback;
        var editingDisplay = displayTrack;
        var start = Number("开始（ms）", draft.Start, Duration);
        var end = Number("结束（ms）", draft.End, Duration);
        var fadeIn = Number("淡入时长（ms）", draft.FadeIn, Duration);
        var fadeOut = Number("淡出时长（ms）", draft.FadeOut, Duration);
        bool editable = displayTrack ? vocal.Status == "confirmed" : !vocal.Locked;
        foreach (var field in new[] { start, end, fadeIn, fadeOut }) field.IsEnabled = editable;
        int? Value(NumberBox box) => double.IsNaN(box.Value) ? null : (int)box.Value;
        Draft ReadTime() => new(Value(start), Value(end), Value(fadeIn), Value(fadeOut));
        editor.Children.Add(displayTrack ? Flow(start, end, fadeIn, fadeOut) : Flow(start, end));
        if (editingDisplay)
        {
            var fadeHelp = Caption("淡入从字幕开始时算起，淡出在字幕结束时完成。0 ms 表示立即显示或消失。自动淡入最多 120 ms，按起唱前的可用空隙缩短。", 12);
            fadeHelp.Foreground = mutedText;
            editor.Children.Add(fadeHelp);
        }
        var setStart = Action("播放头设为起点", () => { start.Value = position; return Task.CompletedTask; });
        var setEnd = Action("播放头设为终点", () => { end.Value = position; return Task.CompletedTask; });
        var applyRange = Action("填入波形选区", () =>
        {
            if (selection is not { } chosen) throw new InvalidOperationException("先在底部波形中拖动选出一个区间。");
            start.Value = chosen.Start;
            end.Value = chosen.End;
            return Task.CompletedTask;
        });
        setStart.IsEnabled = setEnd.IsEnabled = editable;
        editor.Children.Add(Flow(setStart, setEnd, applyRange));

        object SelectedTime()
        {
            if (Value(start) is not int s || Value(end) is not int e || e <= s)
                throw new InvalidOperationException("请填写有效的起止时间，结束须晚于开始。");
            if (editingDisplay) return new { start_ms = s, end_ms = e, fade_in_ms = Value(fadeIn) ?? 0, fade_out_ms = Value(fadeOut) ?? 0 };
            return new { start_ms = s, end_ms = e };
        }

        bool pending = vocal.Status != "confirmed";
        async Task SaveReviewTime(bool advance)
        {
            if (!await ConfirmTimingOverlap(vocal.Id, editingDisplay, ReadTime())) return;
            await SaveTime(vocal.Id, editingDisplay ? "display" : "vocal", SelectedTime());
            if (navigation.SelectedIndex == 5 && Line?.Id == vocal.Id && !editingDisplay && advance) AdvanceReview();
            else RenderPage();
        }
        var save = Action(displayTrack ? "保存字幕时间" : pending ? "确认并到下一句" : "保存演唱时间", () => SaveReviewTime(pending), true);
        var lockButton = Action(vocal.Locked ? "解锁本句" : pending ? "确认并锁定" : "锁定本句", async () =>
        {
            if (!vocal.Locked && reviewDrafts.ContainsKey((vocal.Id, false)) &&
                !await ConfirmTimingOverlap(vocal.Id, false, ReadTime())) return;
            object time = vocal.Locked ? new { start_ms = vocal.StartMs, end_ms = vocal.EndMs } : SelectedTime();
            await SaveTime(vocal.Id, "vocal", time, !vocal.Locked);
            RenderPage();
        });
        var clear = Action(displayTrack ? "恢复自动显示时间" : "退回待复核", async () =>
        {
            if (!editingDisplay && !await Confirm("退回待复核？", "本句已保存的演唱时间及手动字幕时间将被清除。", "退回待复核")) return;
            await SaveTime(vocal.Id, editingDisplay ? "display" : "vocal", null);
            if (Line?.Id == vocal.Id) LocateReviewSpan();
            RenderPage();
        });
        var undo = Action("撤销本句编辑", () =>
        {
            reviewDrafts.Remove((vocal.Id, editingDisplay));
            UpdateTimelineHighlight();
            LocateReviewSpan();
            PopulateEditor(editor);
            return Task.CompletedTask;
        });
        var state = Caption("");
        editor.Children.Add(state);
        var preview = Action("ASS 预览", PreviewLine);
        var listen = Action("循环试听本句", () => CurrentSpan() is { } span ? Audition(role, span.Start, span.End) : Task.CompletedTask);
        var zoom = Action("聚焦本句", () => { if (CurrentSpan() is { } span) wave.Reveal(span.Start, span.End); return Task.CompletedTask; });
        editor.Children.Add(displayTrack ? Flow(save, clear, undo) : Flow(save, lockButton, clear, undo));
        editor.Children.Add(displayTrack ? Flow(preview) : Flow(rerun, preview, listen, zoom));

        void UpdateControls()
        {
            var value = ReadTime();
            var span = ValidSpan(value);
            bool dirty = reviewDrafts.ContainsKey((vocal.Id, editingDisplay));
            bool fadesValid = !editingDisplay || (span is { } t && (value.FadeIn ?? 0) + (value.FadeOut ?? 0) <= t.End - t.Start);
            bool overlaps = span is { } interval && ReviewOverlaps(vocal.Id, editingDisplay, interval);
            save.IsEnabled = jobId is null && editable && span is not null && fadesValid && (pending || dirty);
            lockButton.IsEnabled = jobId is null && (vocal.Locked || (!editingDisplay && span is not null));
            clear.IsEnabled = jobId is null && editable && !pending && (!editingDisplay || DisplayFor(vocal)?.Manual == true);
            applyRange.IsEnabled = editable && drawnSelection;
            undo.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
            rerun.IsEnabled = jobId is null && !vocal.Locked;
            rerun.Content = drawnSelection ? "在波形选区内重跑" : "重跑本句";
            listen.IsEnabled = zoom.IsEnabled = span is not null;
            preview.IsEnabled = span is not null && fadesValid;
            state.Text = vocal.Locked && !editingDisplay ? overlaps ? "本句与邻句的演唱区间重叠，解锁后可手动调整。" : "本句的演唱时间已锁定。"
                : !editable && editingDisplay ? "请先确认本句的演唱时间，再调整字幕显示。"
                : span is null ? "在波形中拖选后填入，或手动输入起止时间。"
                : !fadesValid ? "淡入和淡出之和不能超过字幕显示时长。"
                : overlaps && !editingDisplay ? "演唱区间与邻句重叠。可拖选本句的实际范围后重跑。"
                : overlaps ? "这段字幕与其他歌词的显示时间重叠。"
                : dirty ? "本句有未保存的时间编辑。" : "";
            state.Foreground = overlaps || (span is not null && !fadesValid) ? accentInk : mutedText;
            state.Visibility = state.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        foreach (var field in new[] { start, end, fadeIn, fadeOut })
            field.ValueChanged += (_, _) =>
            {
                var value = ReadTime();
                var key = (vocal.Id, editingDisplay);
                if (value == fallback) reviewDrafts.Remove(key);
                else reviewDrafts[key] = value;
                UpdateTimelineHighlight();
                UpdateControls();
            };
        refreshReviewControls = UpdateControls;
        UpdateControls();
        reviewShortcut = (key, shift, control, repeat) =>
        {
            if (control)
                return key == VirtualKey.Enter && !repeat && !editingDisplay && save.IsEnabled ? () => SaveReviewTime(true) : null;
            if (key == VirtualKey.C && audition.IsEnabled && SelectedCandidate() is { StartMs: int a, EndMs: int b } candidate)
                return repeat ? null : () => Audition(candidate.AudioRole, a, b);
            if (key == VirtualKey.L && CurrentSpan() is { } interval)
                return repeat ? null : () =>
                {
                    if (looping && selection == interval) { SetLooping(false); Pause(); return Task.CompletedTask; }
                    return Audition(role, interval.Start, interval.End);
                };
            if (!editable || editingDisplay || jobId is not null) return null;
            int step = shift ? 1 : 10;
            return key switch
            {
                VirtualKey.V when !repeat && useCandidate.IsEnabled => UseSelectedCandidate,
                VirtualKey.I when !repeat => () => SetBoundary(start, position),
                VirtualKey.O when !repeat => () => SetBoundary(end, position),
                VirtualKey.A when Value(start) is int ms => () => Nudge(start, ms - step, 0, (Value(end) ?? Duration) - 1),
                VirtualKey.D when Value(start) is int ms => () => Nudge(start, ms + step, 0, (Value(end) ?? Duration) - 1),
                VirtualKey.J when Value(end) is int ms => () => Nudge(end, ms - step, (Value(start) ?? 0) + 1, Duration),
                VirtualKey.K when Value(end) is int ms => () => Nudge(end, ms + step, (Value(start) ?? 0) + 1, Duration),
                _ => null,
            };
        };

        static Task SetBoundary(NumberBox field, int ms)
        {
            field.Value = ms;
            return Task.CompletedTask;
        }
        static Task Nudge(NumberBox field, int ms, int min, int max) => min <= max
            ? SetBoundary(field, Math.Clamp(ms, min, max)) : Task.CompletedTask;
    }

    private void FinishLineAlignment(string lineId, string resultId)
    {
        var row = view?.Review.FirstOrDefault(r => r.Id == lineId);
        bool FromRun(Candidate c) => c.ResultId == resultId || c.ResultId == resultId + "-posterior" || c.ResultId == resultId + "-qwen";
        var suggested = row?.Suggested;
        var candidate = suggested is not null && FromRun(suggested) ? suggested : row?.Candidates.FirstOrDefault(c =>
            FromRun(c) && c.Status == "ok" && c.StartMs is int a && c.EndMs > a);
        if (candidate is { StartMs: int start, EndMs: int end })
        {
            chosenCandidates[lineId] = candidate;
            bool hitsConfirmed = view?.Vocal.Any(v => v.Id != lineId && v.Status == "confirmed" &&
                v.StartMs < end && v.EndMs > start) == true;
            var help = hitsConfirmed ? "新候选与已确认的邻句重叠。请先试听，再分别校对两句。"
                : "试听后可填入演唱时间，再确认保存。";
            Alert("本句重跑完成", $"新候选 {RangeLabel(start, end)}。{help}",
                hitsConfirmed ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
        }
        else Alert("本句仍需复核", "这次重跑没有得到可用时间。可在波形上拖出本句实际出现的区间再试。", InfoBarSeverity.Warning);
        RenderPage();
        if (!displayTrack && navigation.SelectedIndex == 5 && selectedLine == lineId &&
            candidate is { StartMs: int a, EndMs: int b } && b > a)
            wave.PreviewCandidate((a, b), focus: true);
    }

    private static string IssueName(string code) => code switch
    {
        "low_confidence" => "置信度低", "order_conflict" => "歌词顺序冲突", "boundary_conflict" => "边界冲突",
        "qwen_window_edge" => "接近模型窗口边缘", "model_boundary_disagreement" => "模型边界不一致",
        "repeat_needs_listening" => "重复段时间需试听确认", "overlap_adjusted" => "已调整与邻句重叠的边界",
        "short_unit" => "部分音节过短", "long_unit" => "部分音节过长", "weak_unit" => "部分音节信号弱",
        "line_overlap" or "unit_overlap" => "时间重叠", "line_gap" or "token_gap" => "演唱中间有时间间隙",
        "line_incomplete" or "low_coverage" => "部分歌词未匹配", "anchor_deviation" => "与参考时间偏差较大",
        "unstable_boundary" => "起止时间不稳定", "window_edge" => "接近对齐窗口边缘",
        "decode_failed" or "illegal_interval" => "没有可靠的起止时间",
        "outside_alignment_range" => "超出对齐区间", _ => "候选需试听核对",
    };

    private Task<bool> ConfirmTimingOverlap(string lineId, bool display, Draft time) =>
        ValidSpan(time) is { } span && ReviewOverlaps(lineId, display, span, confirmedOnly: true)
            ? Confirm("时间区间重叠", display ? "这句的显示时间与另一句已确认歌词的字幕重叠。" :
                "这句的演唱时间与另一句已确认的演唱时间重叠。", "仍然保存")
            : Task.FromResult(true);

    private bool ReviewOverlaps(string lineId, bool display, (int Start, int End) span, bool confirmedOnly = false)
    {
        if (view is not { } data) return false;
        bool Intersects(int? start, int? end) => start < span.End && end > span.Start;
        return display
            ? (confirmedOnly ? data.Display : data.DraftDisplay ?? data.Display).Any(d => d.Id != lineId && Intersects(d.StartMs, d.EndMs))
            : data.Vocal.Any(v => v.Id != lineId && (v.Status == "confirmed"
                ? Intersects(v.StartMs, v.EndMs)
                : !confirmedOnly && data.Review.Any(r => r.Id == v.Id && Intersects(r.Suggested?.StartMs, r.Suggested?.EndMs))));
    }

    private async Task Audition(string source, int start, int end)
    {
        if (view?.View.Audio.GetValueOrDefault(source)?.Available != true)
            throw new InvalidOperationException("该候选的音轨不可用。");
        await LoadAudio(source);
        wave.EnsureVisible(start, end);
        SetRange(start, end, start: true);
    }

    private async Task SaveTime(string lineId, string track, object? time, bool? locked = null)
    {
        var key = (lineId, track == "display");
        var submitted = reviewDrafts.GetValueOrDefault(key);
        view = await api.Request<StudioView>($"{Base}/lines/{lineId}", HttpMethod.Put, new { track, time, locked });
        if (reviewDrafts.GetValueOrDefault(key) == submitted) reviewDrafts.Remove(key);
        if (track == "vocal" && time is null) reviewDrafts.Remove((lineId, true));
    }

    private HashSet<string> OverlappingReviewLines(StudioView data)
    {
        var overlaps = new HashSet<string>();
        var suggested = data.Review.ToDictionary(row => row.Id, row => row.Suggested);
        var vocals = data.Vocal.Select(line => (line.Id,
            ValidSpan(reviewDrafts.GetValueOrDefault((line.Id, false)) ?? new Draft(
                line.StartMs ?? suggested.GetValueOrDefault(line.Id)?.StartMs,
                line.EndMs ?? suggested.GetValueOrDefault(line.Id)?.EndMs))));
        var subtitles = (data.DraftDisplay ?? data.Display).Select(row => (row.Id,
            ValidSpan(reviewDrafts.GetValueOrDefault((row.Id, true)) ?? new Draft(row.StartMs, row.EndMs))));
        Collect(vocals);
        Collect(subtitles);
        return overlaps;

        void Collect(IEnumerable<(string Id, (int Start, int End)? Span)> spans)
        {
            int lastEnd = 0;
            string lastId = "";
            foreach (var row in spans.Where(x => x.Span.HasValue).OrderBy(x => x.Span!.Value.Start))
            {
                var span = row.Span!.Value;
                if (span.Start < lastEnd) { overlaps.Add(row.Id); overlaps.Add(lastId); }
                if (span.End > lastEnd) { lastEnd = span.End; lastId = row.Id; }
            }
        }
    }

    private bool PassesReviewFilter(Vocal line, HashSet<string> overlaps) => reviewFilter switch
    {
        ReviewFilter.Pending => line.Status != "confirmed",
        ReviewFilter.Overlap => overlaps.Contains(line.Id),
        _ => true,
    };

    private void AdvanceReview()
    {
        var data = view!;
        var items = data.Vocal;
        var index = Array.FindIndex(items, x => x.Id == selectedLine);
        var overlaps = reviewFilter == ReviewFilter.Overlap ? OverlappingReviewLines(data) : [];
        var next = items.Skip(index + 1).Concat(items.Take(Math.Max(0, index)))
            .FirstOrDefault(x => x.Status != "confirmed" && PassesReviewFilter(x, overlaps));
        if (next is not null)
        {
            displayTrack = false;
            SelectLine(next);
        }
        else if (items.All(x => x.Status == "confirmed"))
        {
            Pause();
            SetLooping(false);
            Alert("人工检查完成", "可以在导出页面另存 final.ass。", InfoBarSeverity.Success);
        }
        RenderPage();
    }

    private async Task PreviewLine()
    {
        if (Line is not { } vocal || CurrentSpan() is not { } span)
            throw new InvalidOperationException("请先选择有可用时间的歌词。");
        var time = reviewDraft ?? BakedTime(vocal, LineReview, displayTrack);
        var display = DisplayFor(vocal);
        var mid = span.Start + (span.End - span.Start) / 2;
        var path = $"{Base}/preview.png";
        if (displayTrack && (reviewDraft is not null || vocal.Status != "confirmed"))
            path += $"?ms={mid}&line_id={vocal.Id}&start={span.Start}&end={span.End}&fade_in={time.FadeIn ?? 0}&fade_out={time.FadeOut ?? 0}";
        else if (display is null || vocal.Status != "confirmed" || reviewDraft is not null)
            path += $"?ms={mid}&line_id={vocal.Id}&start={span.Start}&end={span.End}";
        else
            path += $"?ms={display.StartMs + (display.EndMs - display.StartMs) / 2}&line_id={vocal.Id}&start={display.StartMs}&end={display.EndMs}&fade_in={display.FadeInMs}&fade_out={display.FadeOutMs}";
        await ImageDialog("ASS 预览 · libass", (await api.File(path)).Bytes);
    }
}
