using System.Collections.Concurrent;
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
    private readonly ConcurrentQueue<Bitmap> pendingFrames = new();
    private TesseractEngine? ocr;
    private ScreenRegion? region;
    private string? candidateText;
    private int candidateFrames;
    private DateTime noNumberSince = DateTime.UtcNow;
    private DateTime lastPreviewAt = DateTime.MinValue;
    private bool armed = true;
    private bool shuttingDown;
    private int queuedFrameCount;
    private Task? recognitionWorker;
    private readonly object workerLock = new();

    private const int CaptureIntervalMs = 50;
    private const int MaximumQueuedFrames = 4;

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

        captureTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(CaptureIntervalMs) };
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
            StatusText.Text = "区域已保存。请框住完整号码，四周留少量空白，不要带入边框。";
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
        StatusText.Text = "自动识别中（目标每秒采样约 20 次）；号码需多阈值及连续帧确认。";
    }

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        captureTimer.Stop();
        StartButton.IsEnabled = ocr is not null && region is not null;
        StopButton.IsEnabled = false;
        StatusText.Text = "自动识别已停止。";
    }

    private void CaptureTimer_Tick(object? sender, EventArgs e) => CaptureOnce();

    // Capture stays on the UI dispatcher, but OCR runs on one worker. A small bounded
    // queue favors fresh frames and keeps short-lived result badges from being missed.
    private void CaptureOnce()
    {
        if (shuttingDown || region is null || ocr is null) return;
        Bitmap? bitmap = null;
        try
        {
            var bounds = Forms.Screen.PrimaryScreen?.Bounds ?? Rectangle.Empty;
            var r = new Rectangle(region.X, region.Y, region.Width, region.Height);
            r.Intersect(bounds);
            if (r.Width < 2 || r.Height < 2) return;

            bitmap = new Bitmap(r.Width, r.Height, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(bitmap))
                graphics.CopyFromScreen(r.Location, System.Drawing.Point.Empty, r.Size, CopyPixelOperation.SourceCopy);

            // Refresh the preview less often; encoding a preview on every 50 ms tick
            // would waste time that is better spent sampling the screen.
            if (DateTime.UtcNow - lastPreviewAt >= TimeSpan.FromMilliseconds(250))
            {
                using var previewStream = new MemoryStream();
                bitmap.Save(previewStream, System.Drawing.Imaging.ImageFormat.Png);
                previewStream.Position = 0;
                PreviewImage.Source = BitmapFrame.Create(previewStream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                lastPreviewAt = DateTime.UtcNow;
            }

            EnqueueFrame(bitmap);
            bitmap = null; // ownership transferred to the OCR queue
        }
        catch (Exception ex)
        {
            StatusText.Text = "屏幕捕获错误：" + ex.Message;
        }
        finally { bitmap?.Dispose(); }
    }

    private void EnqueueFrame(Bitmap frame)
    {
        // Bound memory and latency if OCR is slower than the screen sampling rate.
        while (Volatile.Read(ref queuedFrameCount) >= MaximumQueuedFrames && pendingFrames.TryDequeue(out var stale))
        {
            Interlocked.Decrement(ref queuedFrameCount);
            stale.Dispose();
        }

        pendingFrames.Enqueue(frame);
        Interlocked.Increment(ref queuedFrameCount);
        lock (workerLock)
        {
            if (recognitionWorker is null || recognitionWorker.IsCompleted)
                recognitionWorker = Task.Run(ProcessFrameQueueAsync);
        }
    }

    private async Task ProcessFrameQueueAsync()
    {
        while (true)
        {
            if (!pendingFrames.TryDequeue(out var frame))
            {
                lock (workerLock)
                {
                    if (pendingFrames.IsEmpty)
                    {
                        recognitionWorker = null;
                        return;
                    }
                }
                continue;
            }

            Interlocked.Decrement(ref queuedFrameCount);
            using (frame)
            {
                try
                {
                    var read = RecognizeWithThresholdVoting(frame);
                    await Dispatcher.InvokeAsync(() => ProcessRecognition(read?.Number, read?.Confidence ?? 0f, read?.Votes ?? 0));
                }
                catch (Exception ex)
                {
                    await Dispatcher.InvokeAsync(() => StatusText.Text = "OCR 识别错误：" + ex.Message);
                }
            }
        }
    }

    // Try several polarity-normalized threshold images. This is especially helpful
    // for narrow glyphs such as 1, which can otherwise be mistaken for 7.
    private OcrRead? RecognizeWithThresholdVoting(Bitmap source)
    {
        var reads = new List<OcrRead>();
        foreach (var threshold in new int?[] { null, 110, 140, 170, 200 })
        {
            using var prepared = PrepareOcrImage(source, threshold);
            using var stream = new MemoryStream();
            prepared.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
            using var pix = Pix.LoadFromMemory(stream.ToArray());
            using var page = ocr!.Process(pix, PageSegMode.SingleWord);
            var text = (page.GetText() ?? string.Empty).Trim();
            // Some fonts yield I/l for the narrow digit 1 despite the OCR whitelist.
            text = text.Replace('I', '1').Replace('i', '1').Replace('l', '1').Replace('|', '1').Replace('O', '0').Replace('o', '0');
            var digits = Regex.Replace(text, "[^0-9]", string.Empty);
            if (digits.Length is >= 1 and <= 2 && int.TryParse(digits, out var number) && number is >= 0 and <= 36)
                reads.Add(new OcrRead(number, page.GetMeanConfidence(), 1));
        }

        var winner = reads.GroupBy(x => x.Number)
            .Select(g => new { Number = g.Key, Count = g.Count(), Confidence = g.Average(x => x.Confidence) })
            .OrderByDescending(x => x.Count)
            .ThenByDescending(x => x.Confidence)
            .FirstOrDefault();
        // Require independent preprocessing variants to agree unless one read is exceptionally clear.
        if (winner is null || (winner.Count < 2 && winner.Confidence < 0.92f)) return null;
        return new OcrRead(winner.Number, (float)winner.Confidence, winner.Count);
    }

    private static Bitmap PrepareOcrImage(Bitmap source, int? threshold)
    {
        const int scale = 6;
        const int padding = 12;
        var width = source.Width * scale;
        var height = source.Height * scale;
        using var enlarged = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(enlarged))
        {
            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            graphics.DrawImage(source, new Rectangle(0, 0, width, height));
        }

        var result = new Bitmap(width + padding * 2, height + padding * 2, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(result)) graphics.Clear(Color.White);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var pixel = enlarged.GetPixel(x, y);
            var gray = (int)(0.299 * pixel.R + 0.587 * pixel.G + 0.114 * pixel.B);
            // The game badge uses pale digits on a darker tile; invert to dark ink on white.
            var value = threshold is int cutoff ? (gray >= cutoff ? 0 : 255) : 255 - gray;
            result.SetPixel(x + padding, y + padding, Color.FromArgb(value, value, value));
        }
        return result;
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
            StatusText.Text = $"识别候选：{valueText}（置信度 {confidence:P0}，图像方案一致 {votes}/5，连续采样 {candidateFrames}）";

        // For ambiguous glyphs like 1/7, wait for a second captured frame unless
        // all preprocessing variants agree at very high confidence.
        if ((candidateFrames >= 2 || (votes >= 5 && confidence >= 0.95f)) && armed && captureTimer.IsEnabled)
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

    protected override async void OnClosed(EventArgs e)
    {
        shuttingDown = true;
        captureTimer.Stop();
        while (pendingFrames.TryDequeue(out var frame))
        {
            Interlocked.Decrement(ref queuedFrameCount);
            frame.Dispose();
        }

        Task? worker;
        lock (workerLock) worker = recognitionWorker;
        if (worker is not null)
        {
            try { await worker; }
            catch { /* shutdown cleanup should continue even if a pending OCR frame failed */ }
        }

        ocr?.Dispose();
        db.Dispose();
        base.OnClosed(e);
    }
}
