using System.Windows;
using WpfButton = System.Windows.Controls.Button;
using WpfGrid = System.Windows.Controls.Grid;
using WpfTextBlock = System.Windows.Controls.TextBlock;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace RouletteTracker;

public partial class NumberDialog : Window
{
    private readonly WpfTextBlock messageText;

    public int? Number { get; private set; }
    public string Message
    {
        get => messageText.Text;
        set => messageText.Text = value;
    }

    public NumberDialog()
    {
        Title = "输入号码";
        Width = 360;
        Height = 190;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;

        var grid = new WpfGrid { Margin = new Thickness(12) };
        messageText = new WpfTextBlock
        {
            Text = "请输入欧式轮盘号码（0–36）：",
            Margin = new Thickness(0, 0, 0, 8)
        };
        var input = new WpfTextBox
        {
            Width = 120,
            Margin = new Thickness(0, 32, 0, 0),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left
        };
        var ok = new WpfButton
        {
            Content = "确认",
            Width = 80,
            Margin = new Thickness(0, 74, 90, 0),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right
        };
        var cancel = new WpfButton
        {
            Content = "取消",
            Width = 80,
            Margin = new Thickness(0, 74, 0, 0),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right
        };

        ok.Click += (_, _) =>
        {
            if (int.TryParse(input.Text, out var number) && number is >= 0 and <= 36)
            {
                Number = number;
                DialogResult = true;
            }
            else
            {
                System.Windows.MessageBox.Show(this, "请输入 0 到 36 的整数。", "号码无效", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        cancel.Click += (_, _) => DialogResult = false;

        grid.Children.Add(messageText);
        grid.Children.Add(input);
        grid.Children.Add(ok);
        grid.Children.Add(cancel);
        Content = grid;
    }
}
