using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LyricsStudio;

internal sealed partial class StudioWindow
{
    private Border ExportCheckCard(StudioView data, CheckBox only)
    {
        var status = Caption("正在检查本次 ASS 导出…");
        status.Foreground = mutedText;
        var entries = new StackPanel { Spacing = 5 };
        var issues = new ScrollViewer
        {
            Content = entries, MaxHeight = 360, Visibility = Visibility.Collapsed,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        AutomationProperties.SetName(issues, "导出前检查结果");

        var card = Card(Column(Heading("导出前检查", 21), status, issues));
        CancellationTokenSource? pending = null;
        async Task RefreshCheck()
        {
            pending?.Cancel();
            using var request = new CancellationTokenSource();
            pending = request;
            status.Text = "正在检查本次 ASS 导出…";
            issues.Visibility = Visibility.Collapsed;
            entries.Children.Clear();
            try
            {
                var include = only.IsChecked == true ? "false" : "true";
                var report = await api.Request<ExportCheck>($"/api/studio/{data.Project.Id}/export-check?include_candidates={include}",
                    cancellation: request.Token);
                if (request.IsCancellationRequested) return;
                var lyrics = data.Vocal.ToDictionary(line => line.Id);
                foreach (var issue in report.Issues)
                {
                    if (!lyrics.TryGetValue(issue.LineId, out var line)) continue;
                    var label = issue.Kind switch
                    {
                        "missing" => "漏句",
                        "overlap" => "时间重叠",
                        "short" => "显示太短",
                        "reading" => "可能来不及读完",
                        _ => "时间提示",
                    };
                    var title = $"第 {issue.LineNumber} 句 · {label} · {line.Ja}";
                    var detail = Caption(issue.Detail, 12);
                    detail.Foreground = mutedText;
                    var body = Column(Caption(title, 14), detail);
                    body.Spacing = 3;
                    var item = new Button
                    {
                        Content = body, HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Padding = new Thickness(12, 7, 12, 7),
                    };
                    AutomationProperties.SetName(item, $"{title}。{issue.Detail} 打开人工检查");
                    item.Click += (_, _) => OpenExportIssue(issue);
                    entries.Children.Add(item);
                }
                string count = $"本次将导出 {report.ExportedLines} / {report.TotalLines} 句。";
                status.Text = entries.Children.Count == 0 ? $"{count} 未发现时间提示。"
                    : $"{count} 有 {entries.Children.Count} 项提示，点击可定位。";
                issues.Visibility = entries.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            }
            catch (Exception ex)
            {
                if (!request.IsCancellationRequested) status.Text = $"暂时无法检查，可继续导出。{ex.Message}";
            }
            finally
            {
                if (ReferenceEquals(pending, request)) pending = null;
            }
        }
        card.Loaded += async (_, _) => await RefreshCheck();
        card.Unloaded += (_, _) => pending?.Cancel();
        only.Checked += async (_, _) => { if (card.IsLoaded) await RefreshCheck(); };
        only.Unchecked += async (_, _) => { if (card.IsLoaded) await RefreshCheck(); };
        return card;
    }

    private void OpenExportIssue(ExportIssue issue)
    {
        InspectCue(issue.LineId, issue.Track == "display");
        if (navigation.SelectedIndex != 5 || selectedLine != issue.LineId || issue.StartMs is not int start) return;
        if (issue.EndMs is int end && Math.Min(end, Duration) > start)
            SetRange(start, Math.Min(end, Duration), start: false, reveal: true);
        else
        {
            ClearRange();
            wave.Reveal(start, start);
            Seek(start);
        }
    }
}
