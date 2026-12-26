using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace GeneralZip.Shell.Views;

/// <summary>简单消息框（参数错误 / 信息展示）。</summary>
public partial class MessageWindow : Window
{
    public MessageWindow()
    {
        InitializeComponent();
    }

    public MessageWindow(string title, string message) : this()
    {
        TitleText.Text = title;
        MessageText.Text = message;
        Activated += (_, _) => OkButton.Focus();
    }

    private void OnOk(object? sender, RoutedEventArgs e) => Close();

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
