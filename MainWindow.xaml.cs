using Microsoft.Data.Sqlite;
using Microsoft.Win32;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;

namespace RouletteTracker;

public partial class MainWindow : Window
{
    private readonly string dataFile;
    private readonly SqliteConnection db;
    private int? selectedNumber;

    public MainWindow()
    {
        InitializeComponent();
        dataFile = Path.Combine(AppContext.BaseDirectory, "roulette.db");
        db = new SqliteConnection($"Data Source={dataFile}");
        db.Open();
        Execute("CREATE TABLE IF NOT EXISTS spins (id INTEGER PRIMARY KEY AUTOINCREMENT, number INTEGER NOT NULL, created_at TEXT NOT NULL)");
        RefreshStats();
    }

    private void Execute(string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private void AddSpin(int number)
    {
        using var command = db.CreateCommand();
        command.CommandText = "INSERT INTO spins(number, created_at) VALUES($n,$t)";
        command.Parameters.AddWithValue("$n", number);
        command.Parameters.AddWithValue("$t", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
        RefreshStats();
    }

    private void AddButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new NumberDialog();
        dialog.Owner = this;
        if (dialog.ShowDialog() == true && dialog.Number is int number)
            AddSpin(number);
    }

    private void SelectRegionButton_Click(object sender, RoutedEventArgs e)
        => StatusText.Text = "区域选择功能：下一版将提供屏幕坐标框选器。当前可先使用手动添加。";

    private void CaptureButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new NumberDialog { Message = "屏幕识别预览尚未校准，请确认识别到的号码：" };
        dialog.Owner = this;
        if (dialog.ShowDialog() == true && dialog.Number is int number)
        {
            AddSpin(number);
            StatusText.Text = $"已确认并记录号码 {number}";
        }
    }

    private void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "CSV 文件 (*.csv)|*.csv", FileName = "roulette.csv" };
        if (dialog.ShowDialog() != true) return;
        var rows = new List<string> { "spin,number,color,odd_even,small_big,dozen,column,created_at" };
        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT id,number,created_at FROM spins ORDER BY id";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var n = reader.GetInt32(1);
                rows.Add($"{reader.GetInt32(0)},{n},{Roulette.Color(n)},{Roulette.OddEven(n)},{Roulette.SmallBig(n)},{Roulette.Dozen(n)},{Roulette.Column(n)},{reader.GetString(2)}");
            }
        }
        File.WriteAllLines(dialog.FileName, rows, new UTF8Encoding(true));
        StatusText.Text = "已导出到 " + dialog.FileName;
    }

    private void RefreshStats()
    {
        var numbers = new List<int>();
        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT number FROM spins ORDER BY id";
            using var reader = command.ExecuteReader();
            while (reader.Read()) numbers.Add(reader.GetInt32(0));
        }

        var counts = Enumerable.Range(0, 37).ToDictionary(n => n, n => 0);
        foreach (var n in numbers) counts[n]++;
        var red = numbers.Count(n => Roulette.Color(n) == "Red");
        var black = numbers.Count(n => Roulette.Color(n) == "Black");
        var zero = counts[0];
        var hot = counts.Where(x => x.Value > 0).OrderByDescending(x => x.Value).ThenBy(x => x.Key).Take(5);
        RecentList.Items.Clear();
        foreach (var n in numbers.TakeLast(20).Reverse()) RecentList.Items.Add(n.ToString("00") + "  " + Roulette.Color(n));
        TotalsText.Text = $"转数：{numbers.Count}\n红：{red}  黑：{black}  0：{zero}\n" +
            "热门出现：" + string.Join(", ", hot.Select(x => $"{x.Key}:{x.Value}"));
    }
}
