using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using GeneralZip.Shell.Core;

namespace GeneralZip.Shell.Views;

/// <summary>
/// 压缩/解压进度窗：订阅 ShellJob 事件（库回调线程触发，调度到 UI）；
/// 成功约 1.5 秒自动关闭，有失败/取消则停留展示结果。
/// </summary>
public partial class ProgressWindow : Window
{
    private readonly ShellJob _job;
    private readonly CancellationTokenSource _cts;
    private readonly TaskCompletionSource _closedTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DispatcherTimer? _autoCloseTimer;
    private bool _finished;

    public ProgressWindow()
    {
        InitializeComponent();
    }

    public ProgressWindow(ShellJob job, CancellationTokenSource cts, string operation)
    {
        InitializeComponent();
        Title = $"GeneralZip — {operation}";
        OperationText.Text = operation;
        _job = job;
        _cts = cts;

        job.Progress += OnJobProgress;
        job.ArchiveChanged += OnArchiveChanged;
        Closing += OnWindowClosing;
        Closed += (_, _) =>
        {
            job.Progress -= OnJobProgress;
            job.ArchiveChanged -= OnArchiveChanged;
            _autoCloseTimer?.Stop();
            _closedTcs.TrySetResult();
        };
    }

    /// <summary>窗口关闭信号（UiFlow 等待其结束后收尾）。</summary>
    public Task ClosedAwait => _closedTcs.Task;

    /// <summary>任务结束回填（UI 线程调用）。成功自动关，失败/取消停留展示。</summary>
    public void Complete(ShellJobResult result)
    {
        if (_finished)
        {
            return;
        }

        _finished = true;
        Bar.IsIndeterminate = false;
        Bar.Value = 0;
        CancelButton.IsVisible = false;
        CloseButton.IsVisible = true;

        if (result.Cancelled)
        {
            StatusText.Text = "已取消";
        }
        else if (result.Failures.Count > 0)
        {
            StatusText.Text = $"完成，但有 {result.Failures.Count} 项失败：";
            var lines = new List<string>();
            foreach (var failure in result.Failures)
            {
                lines.Add(string.IsNullOrEmpty(failure.Entry)
                    ? $"{failure.Archive}: {failure.Message}"
                    : $"{failure.Archive} :: {failure.Entry}: {failure.Message}");
            }

            FailureList.ItemsSource = lines;
            FailureList.IsVisible = true;
        }
        else
        {
            StatusText.Text = "完成";
            _autoCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            _autoCloseTimer.Tick += (_, _) =>
            {
                _autoCloseTimer.Stop();
                Close();
            };
            _autoCloseTimer.Start();
        }
    }

    private void OnJobProgress(ArchiveProgress progress)
        => Dispatcher.UIThread.Post(() => UpdateProgress(progress));

    private void OnArchiveChanged(string archivePath, int index, int total)
        => Dispatcher.UIThread.Post(() =>
        {
            ArchiveText.Text = total > 1 ? $"{archivePath}  ({index}/{total})" : archivePath;
            Bar.IsIndeterminate = true;
            CurrentEntryText.Text = string.Empty;
            StatsText.Text = string.Empty;
        });

    private void UpdateProgress(ArchiveProgress progress)
    {
        if (_finished)
        {
            return;
        }

        if (progress.Percent is { } percent)
        {
            Bar.IsIndeterminate = false;
            Bar.Value = percent;
        }

        CurrentEntryText.Text = progress.CurrentEntry ?? string.Empty;

        var speed = progress.BytesPerSecond is { } bps ? $"{UiText.FormatBytes(bps)}/s" : "";
        var eta = progress.Eta is { } etaValue ? $"  剩余 {etaValue:hh\\:mm\\:ss}" : "";
        var entries = progress.EntriesTotal is { } total
            ? $"  {progress.EntriesCompleted}/{total} 项"
            : "";
        StatsText.Text = $"{speed}{eta}{entries}";
    }

    private void OnCancel(object? sender, RoutedEventArgs e)
    {
        if (_finished)
        {
            return;
        }

        CancelButton.IsEnabled = false;
        _cts.Cancel();
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        // 用户点标题栏 X：未结束时视作取消
        if (!_finished)
        {
            _cts.Cancel();
        }
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}

/// <summary>界面文本小工具。</summary>
internal static class UiText
{
    public static string FormatBytes(double bytes) => bytes switch
    {
        >= 1024 * 1024 * 1024 => $"{bytes / 1024 / 1024 / 1024:F2} GB",
        >= 1024 * 1024 => $"{bytes / 1024 / 1024:F1} MB",
        >= 1024 => $"{bytes / 1024:F0} KB",
        _ => $"{bytes:F0} B",
    };
}
