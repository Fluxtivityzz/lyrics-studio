using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;

namespace LyricsStudio;

internal record ProjectItem(string Id, string Name)
{
    public override string ToString() => $"{Name}  ·  {Id}";
}
internal record PresetItem(string Id, string Name)
{
    public override string ToString() => Name;
}
internal record StyleSource(string Template, string JaStyle = "", string ZhStyle = "");
internal record AudioItem(string AssetId, int DurationMs, bool Available);
internal record Calibration(bool Confirmed, int UserShiftMs);
internal record Project(string Id, string Name, string Mode, Calibration Calibration);
internal record Anchor(int Ms, string Kind);
internal record Issue(string Message);
internal record Detail(Dictionary<string, AudioItem> Audio, Dictionary<string, Anchor> EffectiveStarts,
    Issue[] CalibrationIssues, string? ModeNotice);
internal record Vocal(string Id, string Ja, string Zh, int? StartMs, int? EndMs, string Status, bool Locked);
internal record DisplayTime(string Id, int StartMs, int EndMs, int FadeInMs, int FadeOutMs, bool Manual = false);
internal record Candidate(string Model, string AudioRole, int? StartMs, int? EndMs, string Status,
    string[] Issues, string? Crosscheck, string ResultId, bool LatestRerun = false)
{
    private string Label => Model.Contains("mms-300m", StringComparison.OrdinalIgnoreCase)
        ? Model.Contains("后验") ? "日语 MMS（CTC 后验）" : "日语 MMS"
        : Model.Contains("Qwen", StringComparison.OrdinalIgnoreCase) ? "Qwen3" : Model;

    public override string ToString() => $"{Label}  ·  {(AudioRole == "vocals" ? "人声" : "原音")}  ·  " +
        $"{StartMs?.ToString() ?? "—"} – {EndMs?.ToString() ?? "—"} ms";
}
internal record Review(string Id, Candidate[] Candidates, int? OnsetSpreadMs, Candidate? Suggested);
internal record Segment(string Id, string Surface, string? Reading, bool Uncertain, bool Confirmed, string[] Candidates);
internal record AudioSpan(int StartMs, int EndMs);
internal record RepeatSpan(string Id, int StartMs, int EndMs, string[] LineIds,
    int? FirstAnchorMs, int? LastAnchorMs, AudioSpan? PreviousSettings);
internal record StudioView(Project Project, Detail View, Vocal[] Vocal, DisplayTime[] Display,
    Review[] Review, string[] LrcWarnings, Dictionary<string, Segment[]> Readings,
    AudioSpan[]? ExcludedSpans, RepeatSpan[]? Repeats, DisplayTime[]? DraftDisplay);
internal record ExportCheck(int ExportedLines, int TotalLines, ExportIssue[] Issues);
internal record ExportIssue(string LineId, int LineNumber, string Kind, string Detail, string Track, int? StartMs, int? EndMs);
internal record Peaks(float[] Mins, float[] Maxs, int DurationMs);
internal record Job(string Id, string Kind, string Status, double Progress, string Message, string? Error)
{
    public bool Active => Status is "queued" or "running";
    public JobOutput? Output { get; init; }
}
internal record JobOutput(string? ResultId = null, string? LineId = null);

internal sealed class StudioClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };
    private readonly HttpClient http;
    private readonly string root;
    private readonly string workspace;
    private readonly string port;
    private readonly string python;
    private readonly bool portable;
    private Process? worker;

    public StudioClient()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !System.IO.File.Exists(Path.Combine(folder.FullName, "pyproject.toml")))
            folder = folder.Parent;
        root = folder?.FullName ?? throw new InvalidOperationException("请从 Lyrics Studio 项目内启动。");
        python = Path.Combine(root, "runtime", "python", "python.exe");
        portable = System.IO.File.Exists(python);
        if (!portable) python = Path.Combine(root, ".venv-cuda", "Scripts", "python.exe");
        workspace = Environment.GetEnvironmentVariable("LYRICS_STUDIO_WORKSPACE") ?? Path.Combine(root, "work", "projects");
        port = Environment.GetEnvironmentVariable("LYRICS_STUDIO_PORT") ?? (portable ? LocalPort() : "8789");
        if (!int.TryParse(port, out int portNumber) || portNumber is < 1024 or > 65535)
            throw new InvalidOperationException("本地工作进程端口无效。");
        http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromMinutes(12),
        };
    }

    private static string LocalPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    internal string WindowSettingsPath => Path.Combine(root, "work", "desktop-window.json");
    public Uri UriFor(string path) => new(http.BaseAddress!, path);
    public static string Studio(string id) => $"/api/studio/{id}";
    public static string Audio(string id, string asset) => $"/api/projects/{id}/audio/{asset}";

    public async Task StartAsync()
    {
        if (await AvailableAsync()) return;
        if (!System.IO.File.Exists(python)) throw new InvalidOperationException("Python 运行环境缺失，请完整解压安装包或按源码指南部署。");
        var start = new ProcessStartInfo(python) { WorkingDirectory = root, CreateNoWindow = true, UseShellExecute = false };
        if (portable)
        {
            start.Environment.Remove("PYTHONHOME");
            start.Environment.Remove("PYTHONPATH");
            start.Environment["PYTHONNOUSERSITE"] = "1";
            start.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
            var bin = Path.Combine(root, "runtime", "ffmpeg", "bin");
            start.Environment["KARA_ALIGN_FFMPEG"] = Path.Combine(bin, "ffmpeg.exe");
            start.Environment.TryGetValue("PATH", out var inheritedPath);
            start.Environment["PATH"] = bin + Path.PathSeparator + inheritedPath;
        }
        foreach (var value in new[] { "-m", "kara_align.cli", "serve", "--host", "127.0.0.1", "--port", port, "--root", workspace })
            start.ArgumentList.Add(value);
        start.Environment["KARA_ALIGN_HOME"] = Path.Combine(root, ".kara_align");
        start.Environment["KARA_ALIGN_MODELS"] = Path.Combine(root, "models");
        start.Environment["KARA_ALIGN_FONTS"] = Path.Combine(root, "models", "fonts");
        start.Environment["HF_HOME"] = Path.Combine(root, ".kara_align", "huggingface");
        foreach (var key in new[] { "HF_HUB_OFFLINE", "HF_HUB_DISABLE_TELEMETRY", "TRANSFORMERS_OFFLINE", "LYRICS_STUDIO", "LYRICS_STUDIO_DESKTOP", "PYTHONUTF8" })
            start.Environment[key] = "1";
        worker = Process.Start(start) ?? throw new InvalidOperationException("无法启动本地对齐进程。");
        for (int attempt = 0; attempt < 100 && !worker.HasExited; attempt++)
        {
            await Task.Delay(300);
            if (await AvailableAsync()) return;
        }
        throw new InvalidOperationException($"无法启动本地对齐进程。请检查 Python 环境以及端口 {port}。");
    }

    private async Task<bool> AvailableAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            using var response = await http.GetAsync("/api/studio/presets", timeout.Token);
            if (response.IsSuccessStatusCode) return true;
            using var old = await http.GetAsync("/api/studio", timeout.Token);
            if (old.IsSuccessStatusCode)
                throw new InvalidOperationException("当前端口运行着旧版 Lyrics Studio。请关闭旧版窗口及启动终端，再启动桌面版。");
            return false;
        }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) { return false; }
    }

    public async Task<T> Request<T>(string path, HttpMethod? method = null, object? body = null, CancellationToken cancellation = default)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        request.Content = body is HttpContent content ? content : body is null ? null : JsonContent.Create(body, options: Json);
        using var response = await http.SendAsync(request, cancellation);
        await Check(response);
        return (await response.Content.ReadFromJsonAsync<T>(Json, cancellation))!;
    }

    public async Task<(byte[] Bytes, string? Name)> File(string path, object? body = null, CancellationToken cancellation = default)
    {
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        using var response = await http.SendAsync(request, cancellation);
        await Check(response);
        return (await response.Content.ReadAsByteArrayAsync(cancellation), response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
    }

    public async Task DownloadProject(string id, string target)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        using var response = await http.GetAsync($"/api/studio/{id}/project-file", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        await Check(response);
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, $".lyricsstudio-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = System.IO.File.Create(temporary))
                await response.Content.CopyToAsync(stream, timeout.Token);
            System.IO.File.Move(temporary, target, overwrite: true);
        }
        finally { System.IO.File.Delete(temporary); }
    }

    private static async Task Check(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        var message = $"本地工作进程返回 HTTP {(int)response.StatusCode}。";
        if (response.StatusCode is >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError)
        {
            try
            {
                using var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                if (data.RootElement.ValueKind == JsonValueKind.Object && data.RootElement.TryGetProperty("detail", out var detail))
                    message = detail.ValueKind == JsonValueKind.String ? detail.GetString()! : detail.ToString();
            }
            catch (JsonException) { }
        }
        throw new InvalidOperationException(message);
    }

    public static void AddFile(MultipartFormDataContent form, string field, string path) =>
        form.Add(new StreamContent(System.IO.File.OpenRead(path)), field, Path.GetFileName(path));

    public void Dispose()
    {
        if (worker is { HasExited: false }) worker.Kill(entireProcessTree: true);
        worker?.Dispose();
        http.Dispose();
    }
}
