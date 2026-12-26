using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace GeneralZip.Shell.Views;

/// <summary>
/// 解压口令询问窗（PasswordRequired 事件应答）。ShowDialog&lt;string?&gt; 的结果：
/// 非空 = 提供的口令；null = 放弃（触发 PasswordRequiredException）。
/// </summary>
public partial class PasswordWindow : Window
{
    public PasswordWindow()
    {
        InitializeComponent();
    }

    public PasswordWindow(string? entryName, int attempt) : this()
    {
        InfoText.Text = attempt > 1
            ? $"口令不正确或缺失（第 {attempt} 次尝试）。\n{entryName ?? "该归档已加密，请输入口令："}"
            : (entryName != null
                ? $"条目已加密，请输入口令：\n{entryName}"
                : "该归档已加密，请输入口令：");
        Opened += (_, _) => PasswordBox.Focus();
    }

    private void OnOk(object? sender, RoutedEventArgs e)
    {
        var password = PasswordBox.Text;
        Close(string.IsNullOrEmpty(password) ? null : password);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
