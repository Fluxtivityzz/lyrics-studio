using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;

internal static class LyricsStudioLauncher
{
    [STAThread]
    private static int Main()
    {
        string root = AppDomain.CurrentDomain.BaseDirectory;
        string application = Path.Combine(root, "desktop", "bin", "app", "LyricsStudio.exe");
        try
        {
            if (!File.Exists(application))
                throw new FileNotFoundException("桌面程序缺失。请在项目目录中运行 desktop\\Build.ps1 重新生成。", application);

            var start = new ProcessStartInfo(application) { WorkingDirectory = root, UseShellExecute = false };
            using (var process = Process.Start(start))
            {
                if (process == null) throw new InvalidOperationException("无法启动桌面程序。");
            }
            return 0;
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lyrics Studio", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}
