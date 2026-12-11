using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using WinRT.Interop;

namespace LyricsStudio;

internal sealed partial class StudioWindow
{
    private sealed record Placement(int X, int Y, int Width, int Height, uint Dpi, bool Maximized,
        string? Theme = null, double Volume = 100, bool Muted = false)
    {
        [JsonIgnore]
        public bool IsValid => Width is > 0 and <= 32768 && Height is > 0 and <= 32768 &&
            X is >= -131072 and <= 131072 && Y is >= -131072 and <= 131072 && Dpi is >= 48 and <= 768;
    }

    private Placement? placement;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    private uint WindowDpi
    {
        get
        {
            uint dpi = GetDpiForWindow(WindowNative.GetWindowHandle(this));
            return dpi == 0 ? 96u : dpi;
        }
    }
    private static int Pixels(int logical, uint dpi) => (int)Math.Round(logical * dpi / 96d);

    private void RestoreWindowPlacement()
    {
        Placement? saved = null;
        try
        {
            saved = JsonSerializer.Deserialize<Placement>(File.ReadAllText(api.WindowSettingsPath));
            if (saved?.IsValid != true) saved = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        shell.RequestedTheme = saved?.Theme switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        volume.Value = Math.Clamp(saved?.Volume ?? 100, 0, 100);
        mute.IsChecked = saved?.Muted == true;

        var display = saved is null
            ? DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary)
            : DisplayArea.GetFromRect(new RectInt32(saved.X, saved.Y, saved.Width, saved.Height), DisplayAreaFallback.Primary);
        var work = display.WorkArea;
        int left = display.OuterBounds.X + work.X;
        int top = display.OuterBounds.Y + work.Y;
        var current = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        if (current.DisplayId != display.DisplayId)
        {
            // Move the hidden window onto the target display before reading its scale.
            AppWindow.Move(new PointInt32(left, top));
        }

        uint dpi = WindowDpi;
        int width = saved is null
            ? Math.Min(Pixels(1320, dpi), work.Width * 94 / 100)
            : (int)Math.Round(saved.Width * (double)dpi / saved.Dpi);
        int height = saved is null
            ? Math.Min(Pixels(890, dpi), work.Height * 94 / 100)
            : (int)Math.Round(saved.Height * (double)dpi / saved.Dpi);
        width = Math.Clamp(width, Math.Min(Pixels(650, dpi), work.Width), work.Width);
        height = Math.Clamp(height, Math.Min(Pixels(450, dpi), work.Height), work.Height);
        int x = Math.Clamp(saved?.X ?? left + (work.Width - width) / 2, left, left + work.Width - width);
        int y = Math.Clamp(saved?.Y ?? top + (work.Height - height) / 2, top, top + work.Height - height);
        AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
        placement = new Placement(x, y, width, height, dpi, saved?.Maximized == true);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = Math.Min(Pixels(650, dpi), work.Width);
            presenter.PreferredMinimumHeight = Math.Min(Pixels(450, dpi), work.Height);
            if (placement.Maximized) presenter.Maximize();
        }
        AppWindow.Changed += (_, args) =>
        {
            if (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange) TrackWindowPlacement();
        };
    }

    private void TrackWindowPlacement()
    {
        if (closed || AppWindow.Presenter is not OverlappedPresenter presenter) return;
        switch (presenter.State)
        {
            case OverlappedPresenterState.Restored:
                var bounds = AppWindow.Size;
                var point = AppWindow.Position;
                placement = new Placement(point.X, point.Y, bounds.Width, bounds.Height, WindowDpi, false);
                break;
            case OverlappedPresenterState.Maximized when placement is not null:
                placement = placement with { Maximized = true };
                break;
        }
    }

    private void SaveWindowPlacement()
    {
        if (placement?.IsValid != true) return;
        string path = api.WindowSettingsPath;
        string staged = path + "." + Environment.ProcessId + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(staged, JsonSerializer.Serialize(placement with
            {
                Theme = shell.RequestedTheme.ToString(), Volume = volume.Value, Muted = mute.IsChecked == true,
            }));
            File.Move(staged, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine(ex.Message);
        }
    }
}
