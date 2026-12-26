using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using GeneralZip.Abstractions;
using GeneralZip.Shell.Core;
using GeneralZip.Shell.Views;

namespace GeneralZip.Shell;

/// <summary>
/// 右键入口 UI 编排：注册表命令行 → 参数对话框（压缩/解压）→ 进度窗；
/// 期间口令/覆盖询问以进度窗为宿主弹模态窗。
/// </summary>
internal static class UiFlow
{
    /// <summary>Program.Main 在 UI 启动前赋值。</summary>
    internal static LaunchRequest? Request { get; set; }

    /// <summary>口令/覆盖弹窗的宿主（进度窗）。</summary>
    private static Window? _promptOwner;

    internal static async Task RunAsync(IClassicDesktopStyleApplicationLifetime desktop, LaunchRequest request)
    {
        try
        {
            if (request.Error is not null)
            {
                await ShowMessageAsync("GeneralZip", request.Error);
                return;
            }

            var paths = request.Paths.Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
            if (paths.Count == 0)
            {
                await ShowMessageAsync("GeneralZip", "所选路径不存在或已失效");
                return;
            }

            switch (request.Mode)
            {
                case ShellMode.Compress:
                    await RunCompressAsync(paths);
                    break;
                case ShellMode.Extract:
                    await RunExtractAsync(paths, request.Placement, request.ShowDialog);
                    break;
                case ShellMode.Browse:
                    await RunBrowseAsync(paths);
                    break;
                default:
                    await ShowMessageAsync("GeneralZip", $"不支持的模式: {request.Mode}");
                    break;
            }
        }
        finally
        {
            desktop.Shutdown();
        }
    }

    // ---------- 压缩流 ----------

    private static async Task RunCompressAsync(List<string> paths)
    {
        var dialog = new CompressDialog(paths);
        var options = await dialog.ShowDialogAsync();
        if (options == null)
        {
            return;
        }

        await RunJobAsync("正在压缩", (job, ct) => job.RunCompressAsync(options, ct));
    }

    // ---------- 浏览流 ----------

    /// <summary>查看压缩包：每个归档开一个浏览器窗（非模态并行），全部关闭后应用退出。</summary>
    private static async Task RunBrowseAsync(List<string> archives)
    {
        var closedTasks = new List<Task>();
        foreach (var archive in archives)
        {
            var browser = new ArchiveBrowserWindow(archive);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.Closed += (_, _) => closed.TrySetResult();
            closedTasks.Add(closed.Task);
            browser.Show();
        }

        await Task.WhenAll(closedTasks);
    }

    // ---------- 解压流 ----------

    private static async Task RunExtractAsync(List<string> archives, ExtractPlacement placement, bool showDialog)
    {
        ExtractOptions options;
        if (showDialog)
        {
            var dialog = new ExtractDialog(archives, placement);
            options = await dialog.ShowDialogAsync();
            if (options == null)
            {
                return;
            }
        }
        else
        {
            // 快捷入口：解压到当前文件夹 / 解压到同名文件夹；覆盖前询问
            options = new ExtractOptions
            {
                Archives = archives,
                DestinationOf = archive => ShellPlan.DeriveExtractDestination(archive, placement),
                Overwrite = OverwritePolicyChoice.Ask,
            };
        }

        await RunJobAsync("正在解压", (job, ct) => job.RunExtractAsync(options, ct));
    }

    // ---------- 进度窗 + 交互弹窗 ----------

    internal static async Task RunJobAsync(
        string title,
        Func<ShellJob, CancellationToken, Task<ShellJobResult>> start,
        Window? owner = null)
    {
        var cts = new CancellationTokenSource();
        var job = new ShellJob(new ShellJobInteractions
        {
            ResolvePasswordAsync = PromptPasswordOnUiAsync,
            ResolveOverwriteAsync = PromptOverwriteOnUiAsync,
        });

        var progress = new ProgressWindow(job, cts, title);
        _promptOwner = progress;
        var closedAwait = progress.ClosedAwait;
        if (owner is null)
        {
            progress.Show();
        }
        else
        {
            progress.Show(owner);
        }

        var jobTask = Task.Run(() => start(job, cts.Token));
        _ = jobTask.ContinueWith(
            t => progress.Complete(t.IsFaulted
                ? FailedResult(t.Exception?.GetBaseException().Message ?? "未知错误")
                : t.Result),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.FromCurrentSynchronizationContext());

        await closedAwait;
        try
        {
            await jobTask;
        }
        catch
        {
            // 结果已通过 Complete 呈现
        }
    }

    private static ShellJobResult FailedResult(string message)
    {
        var result = new ShellJobResult();
        result.Failures.Add(new JobFailure("-", null, message));
        return result;
    }

    /// <summary>指定宿主窗口的口令询问（浏览器打开归档期间使用）。</summary>
    internal static Task<string?> PromptPasswordAsync(Window owner, string? entryName, int attempt)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Dispatcher.UIThread.InvokeAsync(async () =>
        {
            try
            {
                var win = new PasswordWindow(entryName, attempt);
                tcs.SetResult(await win.ShowDialog<string?>(owner));
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        return tcs.Task;
    }

    private static Task<string?> PromptPasswordOnUiAsync(string? entryName, int attempt)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Dispatcher.UIThread.InvokeAsync(async () =>
        {
            try
            {
                var owner = _promptOwner;
                if (owner == null)
                {
                    tcs.SetResult(null);
                    return;
                }

                var win = new PasswordWindow(entryName, attempt);
                tcs.SetResult(await win.ShowDialog<string?>(owner));
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        return tcs.Task;
    }

    private static Task<OverwriteDecision> PromptOverwriteOnUiAsync(
        string entryName, string targetPath, long size, DateTimeOffset? lastWriteTime)
    {
        var tcs = new TaskCompletionSource<OverwriteDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Dispatcher.UIThread.InvokeAsync(async () =>
        {
            try
            {
                var owner = _promptOwner;
                if (owner == null)
                {
                    tcs.SetResult(new OverwriteDecision(OverwriteAction.Skip));
                    return;
                }

                var win = new OverwriteWindow(entryName, targetPath, size, lastWriteTime);
                tcs.SetResult(await win.ShowDialog<OverwriteDecision>(owner));
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        return tcs.Task;
    }

    private static Task ShowMessageAsync(string title, string message)
    {
        var win = new MessageWindow(title, message);
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        win.Closed += (_, _) => tcs.TrySetResult();
        win.Show();
        return tcs.Task;
    }
}
