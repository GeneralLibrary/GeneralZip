using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using GeneralZip;
using GeneralZip.Shell.Core;

namespace GeneralZip.Shell.Views;

/// <summary>浏览器列表条目（绑定模型）。</summary>
public sealed class BrowserEntry : INotifyPropertyChanged
{
    private bool _isSelected;

    public required string FullName { get; init; }

    public required long Size { get; init; }

    public required long CompressedSize { get; init; }

    public required DateTimeOffset? LastWriteTime { get; init; }

    public required bool IsDirectory { get; init; }

    public required bool IsEncrypted { get; init; }

    public bool Selectable => !IsDirectory;

    public bool IsSelected
    {
        get => _isSelected && Selectable;
        set
        {
            if (_isSelected == value)
            {
                return;
            }

            _isSelected = value;
            OnPropertyChanged();
        }
    }

    /// <summary>显示名（目录条目带后缀标记）。</summary>
    public string DisplayName => IsDirectory ? FullName + "/" : FullName;

    public string SizeText => IsDirectory || Size < 0 ? "-" : UiText.FormatBytes(Size);

    public string CompressedText => IsDirectory || CompressedSize < 0 ? "-" : UiText.FormatBytes(CompressedSize);

    public string TimeText => LastWriteTime?.ToString("yyyy-MM-dd HH:mm") ?? "-";

    public string EncText => IsEncrypted ? "已加密" : "";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name!));
}

/// <summary>
/// 查看压缩包窗体（右键归档 → 查看压缩包）：条目列表 + 勾选部分条目解压到指定目录。
/// 打开即枚举条目（整包加密格式经 PasswordRequired 弹密码窗）；解压所选复用 ShellJob + ProgressWindow。
/// </summary>
public partial class ArchiveBrowserWindow : Window
{
    /// <summary>窗口数据上下文（编译绑定根）。</summary>
    public ObservableCollection<BrowserEntry> Entries { get; } = [];

    private readonly string _archivePath;
    private GeneralZipReader? _reader;

    public ArchiveBrowserWindow()
    {
        InitializeComponent();
        DataContext = this;
    }

    public ArchiveBrowserWindow(string archivePath) : this()
    {
        _archivePath = archivePath;
        ArchiveInfo.Text = archivePath;
        DestBox.Text = ShellPlan.DeriveExtractDestination(archivePath, ExtractPlacement.Subdir);
        Opened += (_, _) => _ = OpenArchiveAsync();
    }

    // ---------- 打开与填充 ----------

    private async Task OpenArchiveAsync()
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            try
            {
                var reader = GeneralZipReader.Open(
                    _archivePath,
                    configure: null,
                    initialize: r => r.PasswordRequired += OnOpenPasswordRequired);
                _reader = reader;
                tcs.TrySetResult(true);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        try
        {
            await tcs.Task;
            await Dispatcher.UIThread.InvokeAsync(PopulateList);
        }
        catch (OperationCanceledException)
        {
            await CloseWithErrorAsync("已取消");
        }
        catch (Exception ex)
        {
            // 密码放弃 / 口令错误 / 坏档
            var message = ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("口令")
                ? "未能打开归档：需要密码或口令不正确"
                : $"未能打开归档：{ex.Message}";
            await CloseWithErrorAsync(message);
        }
    }

    /// <summary>打开期间的口令询问（浏览器窗口为宿主）。</summary>
    private void OnOpenPasswordRequired(object? sender, PasswordRequiredEventArgs e)
    {
        var password = UiFlow.PromptPasswordAsync(this, e.EntryName, e.Attempt).GetAwaiter().GetResult();
        if (string.IsNullOrEmpty(password))
        {
            e.Cancel = true;
            return;
        }

        e.Password = password;
    }

    private void PopulateList()
    {
        if (_reader == null)
        {
            return;
        }

        foreach (var entry in _reader.Entries)
        {
            Entries.Add(new BrowserEntry
            {
                FullName = entry.FullName,
                Size = entry.Size,
                CompressedSize = entry.CompressedSize,
                LastWriteTime = entry.LastWriteTime,
                IsDirectory = entry.IsDirectory,
                IsEncrypted = entry.IsEncrypted,
            });
        }

        var files = Entries.Count(e => !e.IsDirectory);
        var dirs = Entries.Count - files;
        var total = Entries.Where(e => !e.IsDirectory).Sum(e => Math.Max(0, e.Size));
        var encrypted = Entries.Count(e => e.IsEncrypted);
        var format = _reader.Format.Name;
        ArchiveInfo.Text = $"{_archivePath}   ({format}，{files} 个文件 / {dirs} 个目录，{UiText.FormatBytes(total)}" +
                           (encrypted > 0 ? $"，{encrypted} 项加密" : "") + ")";
        SelectAllBox.IsChecked = false;
        EntryList.Focus();
    }

    private async Task CloseWithErrorAsync(string message)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            ArchiveInfo.Text = message;
            // 提示后自动关闭（无列表可看）
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                Close();
            };
            timer.Start();
        });
    }

    // ---------- 交互 ----------

    private void OnSelectAllClick(object? sender, RoutedEventArgs e)
    {
        var select = SelectAllBox.IsChecked == true;
        foreach (var entry in Entries)
        {
            entry.IsSelected = select;
        }
    }

    private async void OnBrowseClick(object? sender, RoutedEventArgs e)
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

    private async void OnExtractClick(object? sender, RoutedEventArgs e)
    {
        if (_reader == null)
        {
            return;
        }

        var selected = Entries.Where(en => en.IsSelected && !en.IsDirectory).Select(en => en.FullName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (selected.Count == 0)
        {
            new MessageWindow("GeneralZip", "请先勾选要解压的条目").Show();
            return;
        }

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

        var names = selected;
        var options = new ExtractOptions
        {
            Archives = [_archivePath],
            DestinationOf = _ => dest,
            Overwrite = OverwritePolicyChoice.Ask,
            EntryFilter = entry => names.Contains(entry.FullName),
        };

        // 进度窗复用 UiFlow 的统一流程（成功自动关、失败停留）
        await UiFlow.RunJobAsync("正在解压所选", (job, ct) => job.RunExtractAsync(options, ct), owner: this);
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
