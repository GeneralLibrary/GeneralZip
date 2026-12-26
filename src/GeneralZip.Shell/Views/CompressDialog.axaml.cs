using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using GeneralZip;
using GeneralZip.Abstractions;
using GeneralZip.Formats.Codecs;
using GeneralZip.Shell.Core;

namespace GeneralZip.Shell.Views;

/// <summary>
/// 7-Zip 风格「添加到压缩包」参数对话框。ShowDialogAsync 返回 CompressOptions，null = 取消。
/// </summary>
public partial class CompressDialog : Window
{
    private sealed record FormatItem(string Name, string Extension)
    {
        public override string ToString() => $"{Name}  ({Extension})";
    }

    private readonly IReadOnlyList<string> _sources;
    private TaskCompletionSource<CompressOptions?> _tcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CompressOptions? _result;

    public CompressDialog()
    {
        InitializeComponent();
    }

    public CompressDialog(IReadOnlyList<string> sources) : this()
    {
        _sources = sources;

        // 加密口令默认掩码
        PasswordBox.PasswordChar = '\u2022';
        PasswordBox2.PasswordChar = '\u2022';

        // 更新方式
        UpdateBox.ItemsSource = new List<string> { "添加并替换文件", "添加到已有归档（追加）" };
        UpdateBox.SelectedIndex = 0;

        // 加密算法（ZIP 可用；7z 只需口令；其余格式整组禁用）
        AlgorithmBox.ItemsSource = new List<string> { "不加密", "WinZipAES256", "WinZipAES128", "SM4-GM", "ZipCrypto" };
        AlgorithmBox.SelectedIndex = 0;

        // 可写格式（RAR 等只读格式自动排除）
        var formats = GeneralZipFormatRegistry.Default.Snapshot()
            .Where(f => f.Info.CanWrite)
            .Select(f => new FormatItem(f.Info.Name, f.Info.Extensions[0]))
            .ToList();
        FormatBox.ItemsSource = formats;
        FormatBox.SelectedIndex = formats.FindIndex(f => f.Extension == ".zip") is >= 0 and var i ? i : 0;

        // 压缩等级
        LevelBox.ItemsSource = new List<string> { "存储", "最快", "标准", "最大压缩" };
        LevelBox.SelectedIndex = 2;

        // 压缩方法（仅 ZIP）
        MethodBox.ItemsSource = new List<string> { "自动", "Deflate", "BZip2", "Zstd", "Lzma" };

        ThreadsBox.Value = Math.Clamp(Environment.ProcessorCount, 1, 128);

        ArchiveBox.Text = ShellPlan.DeriveDefaultArchivePath(sources, CurrentFormat()?.Extension ?? ".zip");
        Opened += (_, _) => ArchiveBox.Focus();
    }

    /// <summary>显示并等待结果（窗口关闭即完成，null = 用户取消）。</summary>
    public Task<CompressOptions?> ShowDialogAsync()
    {
        Show();
        return _tcs.Task;
    }

    private FormatItem? CurrentFormat() => FormatBox.SelectedItem as FormatItem;

    private void OnFormatChanged(object? sender, SelectionChangedEventArgs e)
    {
        var format = CurrentFormat();
        if (format == null || ArchiveBox == null)
        {
            return;
        }

        // 压缩包路径扩展名随格式联动
        var current = ArchiveBox.Text;
        if (!string.IsNullOrEmpty(current))
        {
            try
            {
                var dir = Path.GetDirectoryName(current) ?? string.Empty;
                var stem = ShellPlan.StripArchiveExtension(Path.GetFileName(current));
                if (stem.Length == 0)
                {
                    stem = Path.GetFileNameWithoutExtension(current);
                }

                ArchiveBox.Text = Path.Combine(dir, stem + format.Extension);
            }
            catch
            {
                // 路径异常时保留原文本
            }
        }

        // 压缩方法仅 ZIP 有意义
        var isZip = format.Name == "ZIP";
        MethodBox.IsEnabled = isZip;
        // 加密：ZIP 用算法下拉；7z 只需口令；其余格式整组禁用（新布局无分组 Border，逐控件控制）
        var registryFormat = GeneralZipFormatRegistry.Default.FindByName(format.Name);
        var canEncrypt = registryFormat?.Info.CanWriteEncrypted ?? false;
        PasswordBox.IsEnabled = canEncrypt;
        PasswordBox2.IsEnabled = canEncrypt;
        ShowPasswordBox.IsEnabled = canEncrypt;
        var is7z = format.Name == "7Z";
        AlgorithmBox.IsVisible = !is7z;
        AlgorithmLabel.IsVisible = !is7z;
        SevenZipNote.IsVisible = is7z;
    }

    private void OnShowPasswordChanged(object? sender, RoutedEventArgs e)
    {
        var ch = ShowPasswordBox.IsChecked == true ? '\0' : '\u2022';
        PasswordBox.PasswordChar = ch;
        PasswordBox2.PasswordChar = ch;
    }

    private async void OnBrowse(object? sender, RoutedEventArgs e)
    {
        var current = ArchiveBox.Text;
        var options = new FilePickerSaveOptions
        {
            Title = "选择压缩包保存位置",
            SuggestedFileName = string.IsNullOrEmpty(current) ? "Archive.zip" : Path.GetFileName(current),
        };
        if (!string.IsNullOrEmpty(current))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(current));
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                options.SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(dir);
            }
        }

        var file = await StorageProvider.SaveFilePickerAsync(options);
        if (file != null)
        {
            ArchiveBox.Text = file.Path.LocalPath;
        }
    }

    private void OnOk(object? sender, RoutedEventArgs e)
    {
        if (!TryBuildOptions(out var options, out var error))
        {
            new MessageWindow("GeneralZip", error).Show();
            return;
        }

        _result = options;
        Close();
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _tcs.TrySetResult(_result);
    }

    private bool TryBuildOptions(out CompressOptions? options, out string error)
    {
        options = null;

        var archive = ArchiveBox.Text?.Trim();
        if (string.IsNullOrEmpty(archive))
        {
            error = "请填写压缩包路径";
            return false;
        }

        try
        {
            archive = Path.GetFullPath(archive);
        }
        catch
        {
            error = "压缩包路径不合法";
            return false;
        }

        if (string.IsNullOrEmpty(Path.GetFileName(archive)))
        {
            error = "压缩包路径缺少文件名";
            return false;
        }

        var format = CurrentFormat();
        if (format == null)
        {
            error = "请选择压缩格式";
            return false;
        }

        if (!archive.EndsWith(format.Extension, StringComparison.OrdinalIgnoreCase))
        {
            archive += format.Extension;
        }

        long volumeBytes;
        try
        {
            volumeBytes = ShellPlan.ParseSizeBytes(VolumeBox.Text ?? string.Empty);
        }
        catch (FormatException)
        {
            error = "分卷大小无法识别（支持纯字节或 K/M/G 后缀，如 100M）";
            return false;
        }

        var password = PasswordBox.Text;
        var password2 = PasswordBox2.Text;
        if (!string.IsNullOrEmpty(password) && password != password2)
        {
            error = "两次输入的密码不一致";
            return false;
        }

        string? algorithm = null;
        if (!string.IsNullOrEmpty(password))
        {
            algorithm = AlgorithmBox.SelectedItem as string;
            if (string.IsNullOrEmpty(algorithm) || algorithm == "不加密")
            {
                algorithm = "WinZipAES256"; // 已输入口令但未选算法 → 默认 WinZipAES256
            }
        }

        var registryFormat = GeneralZipFormatRegistry.Default.FindByName(format.Name);
        if (!string.IsNullOrEmpty(password) && registryFormat is { Info.CanWriteEncrypted: false })
        {
            error = $"格式 {format.Name} 不支持加密";
            return false;
        }

        var isSingleFile = registryFormat is SingleFileCodecFormat;
        if (isSingleFile && (_sources.Count > 1 || _sources.Any(Directory.Exists)))
        {
            error = $"格式 {format.Name} 为单文件压缩，仅支持选择一个文件";
            return false;
        }

        var threads = (int)Math.Clamp(ThreadsBox.Value ?? 1, 1, 128);
        var level = LevelBox.SelectedIndex switch
        {
            0 => CompressionLevelChoice.NoCompression,
            1 => CompressionLevelChoice.Fastest,
            3 => CompressionLevelChoice.SmallestSize,
            _ => CompressionLevelChoice.Optimal,
        };
        var method = MethodBox.SelectedIndex switch
        {
            1 => ZipCompressionMethodChoice.Deflate,
            2 => ZipCompressionMethodChoice.BZip2,
            3 => ZipCompressionMethodChoice.Zstd,
            4 => ZipCompressionMethodChoice.Lzma,
            _ => ZipCompressionMethodChoice.Auto,
        };

        options = new CompressOptions
        {
            ArchivePath = archive,
            Sources = _sources,
            Level = level,
            Method = method,
            Threads = threads,
            VolumeBytes = volumeBytes,
            AppendIfExists = UpdateBox.SelectedIndex == 1 && File.Exists(archive),
            DeleteSourceAfter = DeleteSourceBox.IsChecked == true,
            Password = string.IsNullOrEmpty(password) ? null : password,
            EncryptionAlgorithm = algorithm,
        };
        error = string.Empty;
        return true;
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
