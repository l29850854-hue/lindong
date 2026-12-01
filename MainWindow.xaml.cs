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

    private sealed record OcrRead(int Number, float Confidence, int Votes);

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

        captureTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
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
            ocr.DefaultPageSegMode = PageSegMode.SingleLine;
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
            StatusText.Text = "区域已保存。确保完整号码都在框内，并在左右各留少量空白。";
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
        StatusText.Text = "自动识别中；多种图像增强和跨帧投票确认结果。";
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
            ProcessRecognition(read?.Number, read?.Confidence ?? 0f, read?.Votes ?? 0);
        }
        catch (Exception ex)
        {
            StatusText.Text = "屏幕识别错误：" + ex.Message;
        }
        finally { captureBusy = false; }
    }

    // Ensemble image-specific variants; never invent missing leading digits. Every
    // accepted value must have independent preprocessing agreement and temporal stability.
    private OcrRead? RecognizeWithThresholdVoting(Bitmap source)
    {
        var reads = new List<(int Number, float Confidence, int Variant)>();
        var variants = new int?[] { null, 105, 135, 165, 195, -1, -2 };
        for (var variantIndex = 0; variantIndex < variants.Length; variantIndex++)
        {
            using var prepared = PrepareOcrImage(source, variants[variantIndex]);
            using var stream = new MemoryStream();
            prepared.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
            using var pix = Pix.LoadFromMemory(stream.ToArray());
            foreach (var mode in new[] { PageSegMode.SingleLine, PageSegMode.SingleWord })
            {
                using var page = ocr!.Process(pix, mode);
                var text = NormalizeOcrText(page.GetText());
                if (text.Length is >= 1 and <= 2 && int.TryParse(text, out var number) && number is >= 0 and <= 36)
                    reads.Add((number, page.GetMeanConfidence(), variantIndex));
            }
        }

        // A preprocessing variant contributes at most one vote, even if both PSM modes agree.
        var variantVotes = reads.GroupBy(x => x.Number)
            .Select(g => new
            {
                Number = g.Key,
                Votes = g.Select(x => x.Variant).Distinct().Count(),
                Confidence = g.GroupBy(x => x.Variant).Average(v => v.Max(x => x.Confidence))
            })
            .OrderByDescending(x => x.Votes)
            .ThenByDescending(x => x.Confidence)
            .ToArray();

        if (variantVotes.Length == 0) return null;
        var best = variantVotes[0];
        var secondVotes = variantVotes.Length > 1 ? variantVotes[1].Votes : 0;
        // Reject ties and weak single-frame guesses rather than converting a read of 7 to 17.
        if (best.Votes < 3 || best.Votes - secondVotes < 2 || best.Confidence < 0.55f) return null;
        return new OcrRead(best.Number, (float)best.Confidence, best.Votes);
    }

    private static string NormalizeOcrText(string? raw)
    {
        var text = (raw ?? string.Empty).Trim()
            .Replace('I', '1').Replace('i', '1').Replace('l', '1').Replace('|', '1')
            .Replace('O', '0').Replace('o', '0');
        return Regex.Replace(text, "[^0-9]", string.Empty);
    }

    // threshold -1 selects cream/gold foreground by color; -2 uses Otsu thresholding.
    private static Bitmap PrepareOcrImage(Bitmap source, int? threshold)
    {
        const int scale = 5;
        const int padding = 18;
        var width = Math.Max(1, source.Width * scale);
        var height = Math.Max(1, source.Height * scale);
        using var enlarged = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(enlarged))
        {
            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            graphics.DrawImage(source, new Rectangle(0, 0, width, height));
        }

        var histogram = new int[256];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var p = enlarged.GetPixel(x, y);
            var gray = (int)(0.299 * p.R + 0.587 * p.G + 0.114 * p.B);
            histogram[gray]++;
        }
        var otsu = GetOtsuThreshold(histogram, width * height);
        var result = new Bitmap(width + padding * 2, height + padding * 2, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(result)) graphics.Clear(Color.White);

        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var p = enlarged.GetPixel(x, y);
            var gray = (int)(0.299 * p.R + 0.587 * p.G + 0.114 * p.B);
            int value;
            if (threshold == -1)
            {
                // Cream digits on red/green/dark tiles: suppress colored background.
                var foreground = p.R >= 165 && p.G >= 125 && p.B >= 55 && p.R - p.G < 115 && p.G - p.B > 12;
                value = foreground ? 0 : 255;
            }
            else
            {
                var cutoff = threshold == -2 ? otsu : threshold ?? -1;
                value = cutoff < 0 ? 255 - gray : gray >= cutoff ? 0 : 255;
            }
            result.SetPixel(x + padding, y + padding, Color.FromArgb(value, value, value));
        }
        return result;
    }

    private static int GetOtsuThreshold(int[] histogram, int total)
    {
        long totalWeighted = 0;
        for (var i = 0; i < histogram.Length; i++) totalWeighted += (long)i * histogram[i];
        long backgroundWeighted = 0;
        var backgroundCount = 0;
        double bestVariance = -1;
        var bestThreshold = 128;
        for (var threshold = 0; threshold < histogram.Length; threshold++)
        {
            backgroundCount += histogram[threshold];
            if (backgroundCount == 0) continue;
            var foregroundCount = total - backgroundCount;
            if (foregroundCount == 0) break;
            backgroundWeighted += (long)threshold * histogram[threshold];
            var meanBackground = backgroundWeighted / (double)backgroundCount;
            var meanForeground = (totalWeighted - backgroundWeighted) / (double)foregroundCount;
            var variance = (double)backgroundCount * foregroundCount * Math.Pow(meanBackground - meanForeground, 2);
            if (variance > bestVariance) { bestVariance = variance; bestThreshold = threshold; }
        }
        return bestThreshold;
    }

    private void ProcessRecognition(int? number, float confidence, int votes)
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
            StatusText.Text = $"候选 {valueText}（图像方案 {votes}/7，置信度 {confidence:P0}，连续帧 {candidateFrames}）";

        // No high-confidence shortcut: require repeated stable readings to prevent a
        // transient partial crop (e.g. 17 read as 7) from being recorded immediately.
        if (candidateFrames >= 2 && confidence >= 0.55f && armed && captureTimer.IsEnabled)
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
