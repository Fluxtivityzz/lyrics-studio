using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Storage.Pickers;

namespace LyricsStudio;

internal sealed partial class StudioWindow
{
    private Button ProjectMenu()
    {
        var flyout = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        MenuFlyoutItem Item(string label, Func<Task> action)
        {
            var item = new MenuFlyoutItem { Text = label };
            item.Click += async (_, _) => await Run(action);
            flyout.Items.Add(item);
            return item;
        }
        Item("打开工程文件…", OpenProjectFile);
        var rename = Item("重命名当前工程…", RenameProject);
        var save = Item("另存为工程文件…", async () =>
        {
            if (await ConfirmExportDrafts("工程文件")) await SaveProjectFile();
        });
        flyout.Items.Add(new MenuFlyoutSeparator());
        var delete = Item("删除当前工程…", DeleteProject);
        flyout.Opening += (_, _) => rename.IsEnabled = save.IsEnabled = delete.IsEnabled = view is not null && !creating;
        return new Button { Content = "工程操作 ▾", Flyout = flyout };
    }

    private async Task NewProject()
    {
        if (!await ConfirmProjectSwitch()) return;
        view = null;
        selectedLine = null;
        reviewDrafts.Clear();
        displayTrack = manualReview = false;
        changingProjects = true;
        projects.SelectedItem = null;
        changingProjects = false;
        ResetAudio();
        PrepareNew();
    }

    private async Task<bool> ConfirmProjectSwitch()
    {
        if (view is null) return true;
        if (jobId is not null) throw new InvalidOperationException("请等待当前工程处理完成，或先取消任务。");
        bool hasDrafts = reviewDrafts.Count > 0;
        var message = hasDrafts ? $"另存工程只包含已保存的时间。关闭后将丢弃 {reviewDrafts.Count} 处未保存的编辑。" : "";
        var dialog = new ContentDialog
        {
            XamlRoot = shell.XamlRoot, Title = $"关闭「{view.Project.Name}」",
            Content = Caption("已确认的时间和工程设置已自动保存到本机。是否另存一份 .lyricsstudio 工程文件？" +
                (hasDrafts ? "\n\n" + message : "")),
            PrimaryButtonText = "另存并关闭", SecondaryButtonText = "直接关闭", CloseButtonText = "取消",
            DefaultButton = hasDrafts ? ContentDialogButton.Close : ContentDialogButton.Primary,
        };
        var result = await dialog.ShowAsync();
        return result == ContentDialogResult.Secondary ||
            (result == ContentDialogResult.Primary && await SaveProjectFile());
    }

    private async Task RenameProject()
    {
        if (view is null) return;
        var id = view.Project.Id;
        var input = new TextBox { Header = "工程名称", MaxLength = 150, Text = view.Project.Name };
        var dialog = new ContentDialog
        {
            XamlRoot = shell.XamlRoot, Title = "重命名工程", Content = input,
            PrimaryButtonText = "保存名称", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(input.Text),
        };
        input.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(input.Text);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        view = await api.Request<StudioView>(StudioClient.Studio(id), HttpMethod.Patch, new { name = input.Text.Trim() });
        await RefreshProjects(id);
        RenderPage();
        Alert("工程已重命名", view.Project.Name, InfoBarSeverity.Success);
    }

    private async Task<bool> SaveProjectFile()
    {
        if (view is null) return false;
        var project = view.Project;
        var safeName = string.Join("_", project.Name.Split(Path.GetInvalidFileNameChars())).Trim().TrimEnd('.');
        var picker = new FileSavePicker { SuggestedFileName = string.IsNullOrEmpty(safeName) ? "Lyrics Studio 工程" : safeName };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        picker.FileTypeChoices.Add("Lyrics Studio 工程", [".lyricsstudio"]);
        if (await picker.PickSaveFileAsync() is not { } target) return false;
        await WithProjectFileProgress("正在另存工程和音轨…", () => api.DownloadProject(project.Id, target.Path));
        Alert("工程文件已保存", target.Path, InfoBarSeverity.Success);
        return true;
    }

    private async Task OpenProjectFile()
    {
        if (jobId is not null) throw new InvalidOperationException("请等待当前工程处理完成，或先取消任务。");
        var path = await Pick(".lyricsstudio");
        if (path is null || !await ConfirmProjectSwitch()) return;
        await WithProjectFileProgress("正在打开工程文件…", async () =>
        {
            using var form = new MultipartFormDataContent();
            StudioClient.AddFile(form, "file", path);
            var loaded = await api.Request<ProjectItem>("/api/studio/import", HttpMethod.Post, form);
            await RefreshProjects(loaded.Id);
            await OpenProject(loaded.Id);
        });
    }

    private async Task WithProjectFileProgress(string message, Func<Task> work)
    {
        var previous = jobLabel.Text;
        var wasIndeterminate = progress.IsIndeterminate;
        jobLabel.Text = message;
        progress.IsIndeterminate = true;
        try { await work(); }
        finally
        {
            progress.IsIndeterminate = wasIndeterminate;
            jobLabel.Text = previous;
        }
    }
}
