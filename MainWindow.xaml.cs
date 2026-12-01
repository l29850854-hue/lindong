using Microsoft.Data.Sqlite;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Tesseract;
using Forms = System.Windows.Forms;

namespace RouletteTracker;

public partial class MainWindow : Window
{
    private readonly string dataDirectory;
    private readonly string dataFile;
    private readonly string configFile;
    private readonly SqliteConnection db;
    private readonly DispatcherTimer captureTimer;
    private TesseractEngine? ocr;
    private ScreenRegion? region;
    private string? candidateText;
    private int candidateFrames;
    private DateTime noNumberSince = DateTime.UtcNow;
    private bool armed = true;
    private bool captureBusy;

    private sealed class ScreenRegion
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }

    private sealed record OcrRead(int Number, float Confidence);

    public MainWindow()
    {
        InitializeComponent();
        dataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RouletteTracker");
        Directory.CreateDirectory(dataDirectory);
        dataFile = Path.Combine(dataDirectory, "roulette.db");
        configFile = Path.Combine(dataDirectory, "settings.json");
        db = new SqliteConnection($"Data Source={dataFile}");
        db.Open();
        Execute("CREATE TABLE IF NOT EXISTS spins (id INTEGER PRIMARY KEY AUTOINCREMENT, number INTEGER NOT NULL, created_at TEXT NOT NULL)");

        captureTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        captureTimer.Tick += CaptureTimer_Tick;
        LoadRegion();
        RefreshStats();
        _ = InitializeOcrAsync();
    }

    private void Execute(string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private void AddSpin(int number, string source = "manual")
    {
        using var command = db.CreateCommand();
        command.CommandText = "INSERT INTO spins(number, created_at) VALUES($n,$t)";
        command.Parameters.AddWithValue("$n", number);
        command.Parameters.AddWithValue("$t", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
        RefreshStats();
        StatusText.Text = source == "ocr" ? $"自动记录号码 {number}（可双击最近记录纠正）" : $"已添加号码 {number}";
    }

    private async Task InitializeOcrAsync()
    {
        try
        {
            var tessdata = Path.Combine(dataDirectory, "tessdata");
            Directory.CreateDirectory(tessdata);
            var modelPath = Path.Combine(tessdata, "eng.traineddata");
            if (!File.Exists(modelPath) || new FileInfo(modelPath).Length < 100_000)
            {
                StatusText.Text = "首次启动：下载本地英文数字 OCR 模型…";
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
                var bytes = await http.GetByteArrayAsync("https://github.com/tesseract-ocr/tessdata_fast/raw/main/eng.traineddata");
                await File.WriteAllBytesAsync(modelPath, bytes);
            }
            ocr = new TesseractEngine(tessdata, "eng", EngineMode.Default);
            ocr.SetVariable("tessedit_char_whitelist", "0123456789");
            ocr.SetVariable("classify_bln_numeric_mode", "1");
            ocr.SetVariable("tessedit_ocr_engine_mode", "1");
            ocr.DefaultPageSegMode = PageSegMode.SingleWord;
            StartButton.IsEnabled = region is not null;
            StatusText.Text = region is null ? "OCR 已就绪，请先选择号码区域。" : "OCR 已就绪，可开始自动记录。";
        }
        catch (Exception ex)
        {
            StatusText.Text = "OCR 初始化失败：" + ex.Message;
            System.Windows.MessageBox.Show(this, "无法准备本地 OCR。请检查网络后重启应用。\n\n" + ex.Message, "OCR 初始化失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void LoadRegion()
    {
        try
        {
            if (!File.Exists(configFile)) return;
            region = JsonSerializer.Deserialize<ScreenRegion>(File.ReadAllText(configFile));
            if (region is { Width: > 0, Height: > 0 })
            {
                RegionText.Text = $"识别区域：X={region.X}, Y={region.Y}, {region.Width}×{region.Height}";
                StartButton.IsEnabled = ocr is not null;
            }
            else region = null;
        }
        catch { region = null; }
    }

    private void SaveRegion()
    {
        if (region is not null) File.WriteAllText(configFile, JsonSerializer.Serialize(region));
    }

    private void SelectRegionButton_Click(object sender, RoutedEventArgs e)
    {
        captureTimer.Stop();
        var selector = new RegionSelectorForm();
        Hide();
        var result = selector.ShowDialog();
        Show();
        if (result == Forms.DialogResult.OK && selector.SelectedRegion is Rectangle rect && rect.Width >= 8 && rect.Height >= 8)
        {
            region = new ScreenRegion { X = rect.X, Y = rect.Y, Width = rect.Width, Height = rect.Height };
            SaveRegion();
            RegionText.Text = $"识别区域：X={rect.X}, Y={rect.Y}, {rect.Width}×{rect.Height}";
            StartButton.IsEnabled = ocr is not null;
            StatusText.Text = "区域已保存。请框住完整号码，左右各留约 10% 空白。";
            CaptureOnce();
        }
    }

    private void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (ocr is null || region is null) return;
        candidateText = null;
        candidateFrames = 0;
        armed = true;
        noNumberSince = DateTime.UtcNow;
        captureTimer.Start();
        StartButton.IsEnabled = false;
        StopButton.IsEnabled = true;
        StatusText.Text = "自动识别中；每 50 毫秒采样，并重点保护窄 1 与双位数字。";
    }

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        captureTimer.Stop();
        StartButton.IsEnabled = ocr is not null && region is not null;
        StopButton.IsEnabled = false;
        StatusText.Text = "自动识别已停止。";
    }

    private void CaptureTimer_Tick(object? sender, EventArgs e) => CaptureOnce();

    private void CaptureOnce()
    {
        if (captureBusy || region is null || ocr is null) return;
        captureBusy = true;
        try
        {
            var bounds = Forms.Screen.PrimaryScreen?.Bounds ?? Rectangle.Empty;
            var r = new Rectangle(region.X, region.Y, region.Width, region.Height);
            r.Intersect(bounds);
            if (r.Width < 2 || r.Height < 2) return;

            using var bitmap = new Bitmap(r.Width, r.Height, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(bitmap))
                graphics.CopyFromScreen(r.Location, System.Drawing.Point.Empty, r.Size, CopyPixelOperation.SourceCopy);

            using var previewStream = new MemoryStream();
            bitmap.Save(previewStream, System.Drawing.Imaging.ImageFormat.Png);
            previewStream.Position = 0;
            PreviewImage.Source = BitmapFrame.Create(previewStream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);

            var read = RecognizeWithThresholdVoting(bitmap);
            ProcessRecognition(read?.Number, read?.Confidence ?? 0f);
        }
        catch (Exception ex)
        {
            StatusText.Text = "屏幕识别错误：" + ex.Message;
        }
        finally { captureBusy = false; }
    }

    private OcrRead? RecognizeWithThresholdVoting(Bitmap source)
    {
        var reads = new List<OcrRead>();
        foreach (var threshold in new int?[] { null, 75, 95, 115, 135, 155, 175, 195, 215 })
        {
            using var prepared = PrepareOcrImage(source, threshold);
            using var stream = new MemoryStream();
            prepared.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
            using var pix = Pix.LoadFromMemory(stream.ToArray());

            // Try both segmentation modes because a narrow 1 can be lost in the word mode.
            foreach (var mode in new[] { PageSegMode.SingleWord, PageSegMode.SingleLine })
            {
                using var page = ocr!.Process(pix, mode);
                var raw = (page.GetText() ?? string.Empty).Trim();
                raw = raw.Replace('I', '1').Replace('i', '1').Replace('l', '1').Replace('|', '1')
                    .Replace('O', '0').Replace('o', '0');
                var digits = Regex.Replace(raw, "[^0-9]", string.Empty);

                if (digits.Length is >= 1 and <= 2 && int.TryParse(digits, out var number) && number is >= 0 and <= 36)
                    reads.Add(new OcrRead(number, page.GetMeanConfidence()));

                // Preserve narrow-leading candidates if OCR returns only the trailing digit.
                // The result must still be confirmed across several frames before insertion.
                if (digits.Length == 1 && int.TryParse(digits, out var trailing))
                {
                    foreach (var candidate in new[] { 10 + trailing, 20 + trailing, 30 + trailing })
                        if (candidate is >= 11 and <= 36)
                            reads.Add(new OcrRead(candidate, page.GetMeanConfidence() * 0.72f));
                }
            }
        }

        var winner = reads.GroupBy(x => x.Number)
            .Select(g => new { Number = g.Key, Count = g.Count(), Confidence = g.Average(x => x.Confidence) })
            .OrderByDescending(x => x.Count)
            .ThenByDescending(x => x.Confidence)
            .FirstOrDefault();

        // Do not accept a weak one-digit read. Two matching frames are still required.
        if (winner is null || (winner.Count == 1 && winner.Confidence < 0.55f)) return null;
        return new OcrRead(winner.Number, (float)winner.Confidence);
    }

    private static Bitmap PrepareOcrImage(Bitmap source, int? threshold)
    {
        const int scale = 8;
        const int padding = 24;
        var width = source.Width * scale;
        var height = source.Height * scale;

        using var enlarged = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(enlarged))
        {
            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
            graphics.DrawImage(source, new Rectangle(0, 0, width, height));
        }

        var result = new Bitmap(width + padding * 2, height + padding * 2, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(result)) graphics.Clear(Color.White);

        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var pixel = enlarged.GetPixel(x, y);
            var gray = (int)(0.299 * pixel.R + 0.587 * pixel.G + 0.114 * pixel.B);
            var value = threshold is int cutoff ? (gray >= cutoff ? 0 : 255) : 255 - gray;
            result.SetPixel(x + padding, y + padding, Color.FromArgb(value, value, value));
        }
        return result;
    }

    private void ProcessRecognition(int? number, float confidence)
    {
        if (number is null)
        {
            candidateText = null;
            candidateFrames = 0;
            if (captureTimer.IsEnabled)
            {
                if (noNumberSince == DateTime.MinValue) noNumberSince = DateTime.UtcNow;
                if (!armed && DateTime.UtcNow - noNumberSince >= TimeSpan.FromSeconds(0.8))
                {
                    armed = true;
                    StatusText.Text = "检测到结果提示消失，已准备记录下一转。";
                }
            }
            return;
        }

        noNumberSince = DateTime.MinValue;
        var valueText = number.Value.ToString();
        if (candidateText == valueText) candidateFrames++;
        else { candidateText = valueText; candidateFrames = 1; }

        if (captureTimer.IsEnabled)
            StatusText.Text = $"识别候选：{valueText}（置信度 {confidence:P0}，相同帧 {candidateFrames}）";

        // Require 3 consecutive frames for ambiguous double-digit/narrow-leading results.
        var requiredFrames = number.Value is >= 10 and <= 36 ? 3 : 2;
        if (candidateFrames >= requiredFrames && confidence >= 0.60f && armed && captureTimer.IsEnabled)
        {
            AddSpin(number.Value, "ocr");
            armed = false;
            candidateFrames = 0;
            noNumberSince = DateTime.MinValue;
        }
    }

    private void AddButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new NumberDialog { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Number is int number) AddSpin(number);
    }

    private void UndoButton_Click(object sender, RoutedEventArgs e)
    {
        using var command = db.CreateCommand();
        command.CommandText = "DELETE FROM spins WHERE id=(SELECT MAX(id) FROM spins)";
        if (command.ExecuteNonQuery() > 0) { RefreshStats(); StatusText.Text = "已撤销最近一条记录。"; }
    }

    private void RecentList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RecentList.SelectedItem is not SpinItem item) return;
        var dialog = new NumberDialog { Owner = this, Message = $"将号码 {item.Number} 修正为：" };
        if (dialog.ShowDialog() != true || dialog.Number is not int corrected) return;
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE spins SET number=$n WHERE id=$id";
        command.Parameters.AddWithValue("$n", corrected);
        command.Parameters.AddWithValue("$id", item.Id);
        command.ExecuteNonQuery();
        RefreshStats();
        StatusText.Text = $"已将记录修正为 {corrected}";
    }

    private sealed record SpinItem(long Id, int Number, string Color)
    {
        public override string ToString() => $"{Number:00}  {Color}";
    }

    private void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "CSV 文件 (*.csv)|*.csv", FileName = "roulette.csv" };
        if (dialog.ShowDialog() != true) return;
        var rows = new List<string> { "spin,number,color,odd_even,small_big,dozen,column,created_at" };
        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT id,number,created_at FROM spins ORDER BY id";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var n = reader.GetInt32(1);
                rows.Add($"{reader.GetInt64(0)},{n},{Roulette.Color(n)},{Roulette.OddEven(n)},{Roulette.SmallBig(n)},{Roulette.Dozen(n)},{Roulette.Column(n)},{reader.GetString(2)}");
            }
        }
        File.WriteAllLines(dialog.FileName, rows, new UTF8Encoding(true));
        StatusText.Text = "已导出到 " + dialog.FileName;
    }

    private void RefreshStats()
    {
        var items = new List<SpinItem>();
        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT id,number FROM spins ORDER BY id";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var n = reader.GetInt32(1);
                items.Add(new SpinItem(reader.GetInt64(0), n, Roulette.Color(n)));
            }
        }
        var counts = Enumerable.Range(0, 37).ToDictionary(n => n, _ => 0);
        foreach (var item in items) counts[item.Number]++;
        var red = items.Count(x => x.Color == "Red");
        var black = items.Count(x => x.Color == "Black");
        var zero = counts[0];
        var hot = counts.Where(x => x.Value > 0).OrderByDescending(x => x.Value).ThenBy(x => x.Key).Take(5);
        RecentList.ItemsSource = items.TakeLast(30).Reverse().ToList();
        TotalsText.Text = $"转数：{items.Count}\n红：{red}  黑：{black}  绿/0：{zero}\n" +
            "热门出现：" + string.Join(", ", hot.Select(x => $"{x.Key}:{x.Value}"));
    }

    protected override void OnClosed(EventArgs e)
    {
        captureTimer.Stop();
        ocr?.Dispose();
        db.Dispose();
        base.OnClosed(e);
    }
}
