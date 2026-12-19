namespace MacExplorer.Views;

public partial class MainWindow
{
    private StorageManagerWindow? _storageManagerWindow;

    /// <summary>打开整机存储空间管理窗口（单实例，复用已打开的窗口）。</summary>
    internal void OpenStorageManager()
    {
        if (_storageManagerWindow is { } existing)
        {
            if (existing.WindowState == Avalonia.Controls.WindowState.Minimized)
                existing.WindowState = Avalonia.Controls.WindowState.Normal;
            existing.Activate();
            return;
        }

        var window = new StorageManagerWindow();
        _storageManagerWindow = window;
        window.Closed += (_, _) => _storageManagerWindow = null;
        window.OpenTrashRequested += () =>
        {
            if (_vm?.FileList is { } fileList)
                _ = fileList.NavigateToCommand.ExecuteAsync(fileList.TrashPath);
        };
        window.Show(this);
    }
}
