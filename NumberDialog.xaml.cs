using System.Windows;
namespace RouletteTracker;
public partial class NumberDialog : Window
{
    public int? Number { get; private set; }
    public string Message { get => MessageText.Text; set => MessageText.Text = value; }
    public NumberDialog()
    {
        Width = 360; Height = 190; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var grid = new System.Windows.Controls.Grid { Margin = new Thickness(12) };
        MessageText = new System.Windows.Controls.TextBlock { Text = "请输入欧式轮盘号码（0–36）：", Margin = new Thickness(0, 0, 0, 8) };
        var input = new System.Windows.Controls.TextBox { Name = "NumberInput", Width = 120, Margin = new Thickness(0, 32, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        var ok = new System.Windows.Controls.Button { Content = "确认", Width = 80, Margin = new Thickness(0, 74, 90, 0), HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new System.Windows.Controls.Button { Content = "取消", Width = 80, Margin = new Thickness(0, 74, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
        ok.Click += (_, _) => { if (int.TryParse(input.Text, out var n) && n >= 0 && n <= 36) { Number = n; DialogResult = true; } else MessageBox.Show("请输入 0 到 36 的整数。"); };
        cancel.Click += (_, _) => DialogResult = false;
        grid.Children.Add(MessageText); grid.Children.Add(input); grid.Children.Add(ok); grid.Children.Add(cancel);
        Content = grid;
    }
}
