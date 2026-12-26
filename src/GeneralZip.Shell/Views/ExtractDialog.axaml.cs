using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using GeneralZip.Shell.Core;

namespace GeneralZip.Shell.Views;

/// <summary>
/// 解压参数对话框。ShowDialogAsync 返回 ExtractOptions，null = 取消。
/// </summary>
public partial class ExtractDialog : Window
{
    private readonly IReadOnlyList<string> _archives;
    private readonly ExtractPlacement _placement;
    private TaskCompletionSource<ExtractOptions?> _tcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ExtractOptions? _result;

    public ExtractDialog()
    {
        InitializeComponent();
    }

    public ExtractDialog(IReadOnlyList<string> archives, ExtractPlacement placement) : this()
    {
        _archives = archives;
        _placement = placement;

        ArchiveInfo.Text = archives.Count == 1
            ? archives[0]
            : $"{archives.Count} 个归档";

        PasswordBox.PasswordChar = '\u2022';
        OverwriteBox.ItemsSource = new List<string> { "覆盖前询问", "直接覆盖", "跳过已存在文件", "自动重命名" };
        OverwriteBox.SelectedIndex = 0;

        // 目标目录预填：首归档的落点（here=所在目录；subdir=同名子文件夹）
        DestBox.Text = ShellPlan.DeriveExtractDestination(archives[0], placement);
        PerArchiveSubdirBox.IsChecked = placement == ExtractPlacement.Subdir;

        Opened += (_, _) => DestBox.Focus();
    }

    /// <summary>显示并等待结果（窗口关闭即完成，null = 用户取消）。</summary>
    public Task<ExtractOptions?> ShowDialogAsync()
    {
        Show();
        return _tcs.Task;
    }

    private async void OnBrowse(object? sender, RoutedEventArgs e)
    {
        var current = DestBox.Text;
        var options = new FolderPickerOpenOptions { Title = "选择解压目标文件夹", AllowMultiple = false };
        if (!string.IsNullOrEmpty(current))
        {
            var dir = Path.GetFullPath(current);
            if (Directory.Exists(dir))
            {
                options.SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(dir);
            }
        }

        var folders = await StorageProvider.OpenFolderPickerAsync(options);
        if (folders.Count > 0)
        {
            DestBox.Text = folders[0].Path.LocalPath;
        }
    }

    private void OnOk(object? sender, RoutedEventArgs e)
    {
        var dest = DestBox.Text?.Trim();
        if (string.IsNullOrEmpty(dest))
        {
            new MessageWindow("GeneralZip", "请填写解压目标文件夹").Show();
            return;
        }

        try
        {
            dest = Path.GetFullPath(dest);
        }
        catch
        {
            new MessageWindow("GeneralZip", "解压目标路径不合法").Show();
            return;
        }

        var perArchiveSubdir = PerArchiveSubdirBox.IsChecked == true;
        var overwrite = OverwriteBox.SelectedIndex switch
        {
            1 => OverwritePolicyChoice.Overwrite,
            2 => OverwritePolicyChoice.Skip,
            3 => OverwritePolicyChoice.Rename,
            _ => OverwritePolicyChoice.Ask,
        };
        var password = PasswordBox.Text;

        _result = new ExtractOptions
        {
            Archives = _archives,
            DestinationOf = perArchiveSubdir
                ? archive => ShellPlan.DeriveExtractDestination(archive, ExtractPlacement.Subdir)
                : _ => dest,
            Overwrite = overwrite,
            Password = string.IsNullOrEmpty(password) ? null : password,
        };
        Close();
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _tcs.TrySetResult(_result);
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
