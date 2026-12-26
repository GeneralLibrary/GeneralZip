using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using GeneralZip.Abstractions;
using GeneralZip.Shell.Core;

namespace GeneralZip.Shell.Views;

/// <summary>
/// 覆盖确认窗（OverwriteQuery 事件应答）。ShowDialog&lt;OverwriteDecision&gt; 返回动作 + 是否记忆为全部。
/// </summary>
public partial class OverwriteWindow : Window
{
    public OverwriteWindow()
    {
        InitializeComponent();
    }

    public OverwriteWindow(string entryName, string targetPath, long size, DateTimeOffset? lastWriteTime) : this()
    {
        EntryText.Text = $"条目: {entryName}";
        TargetText.Text = $"目标: {targetPath}";
        var sizeText = size >= 0 ? $"{size:N0} 字节" : "大小未知";
        var timeText = lastWriteTime.HasValue ? $"，{lastWriteTime:yyyy-MM-dd HH:mm}" : "";
        MetaText.Text = $"{sizeText}{timeText}";
    }

    private void Finish(OverwriteAction action, bool applyToAll = false)
        => Close(new OverwriteDecision(action, applyToAll));

    private void OnYesAll(object? sender, RoutedEventArgs e) => Finish(OverwriteAction.Overwrite, applyToAll: true);

    private void OnYes(object? sender, RoutedEventArgs e) => Finish(OverwriteAction.Overwrite);

    private void OnNo(object? sender, RoutedEventArgs e) => Finish(OverwriteAction.Skip);

    private void OnNoAll(object? sender, RoutedEventArgs e) => Finish(OverwriteAction.Skip, applyToAll: true);

    private void OnCancel(object? sender, RoutedEventArgs e) => Finish(OverwriteAction.Abort);

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
