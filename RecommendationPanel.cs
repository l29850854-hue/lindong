using System.Windows;
using System.Windows.Threading;

namespace RouletteTracker;

public partial class MainWindow
{
    private DispatcherTimer? recommendationTimer;
    private const int MinimumComparableRuns = 5;
    private const int CombinationWindow = 100;

    private sealed record ResultRow(int Number, string Color, string Size, string Parity, string Dozen, string Column);

    private void RecommendationWindow_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateHistoryPanels();
        recommendationTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        recommendationTimer.Tick += (_, _) => UpdateHistoryPanels();
        recommendationTimer.Start();
    }

    private void RecommendationWindow_Closed(object? sender, EventArgs e) => recommendationTimer?.Stop();

    private void UpdateHistoryPanels()
    {
        if (RecommendationText is null || RoadText is null || CombinationText is null || db is null) return;

        var results = new List<ResultRow>();
        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT number FROM spins ORDER BY id";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var n = reader.GetInt32(0);
                if (n is < 0 or > 36) continue;
                results.Add(new ResultRow(n, Roulette.Color(n), n == 0 ? "0" : n <= 18 ? "小" : "大",
                    n == 0 ? "0" : n % 2 == 0 ? "双" : "单",
                    n == 0 ? "0" : n <= 12 ? "1st" : n <= 24 ? "2nd" : "3rd",
                    n == 0 ? "0" : n % 3 == 1 ? "第1列" : n % 3 == 2 ? "第2列" : "第3列"));
            }
        }

        UpdateRoad(results);
        UpdateConditionalReference(results);
        UpdateCombinationFrequencies(results);
    }

    private void UpdateRoad(IReadOnlyList<ResultRow> results)
    {
        if (results.Count == 0)
        {
            RoadText.Text = "暂无结果。开始记录后，这里会显示最近 100 转的红/黑/0、大/小/0、单/双/0 路单。";
            return;
        }

        var recent = results.TakeLast(100).ToArray();
        RoadText.Text = $"转数（红/黑/0）： {string.Join("  ", recent.Select(x => x.Color == "Red" ? "红" : x.Color == "Black" ? "黑" : "0"))}{Environment.NewLine}" +
            $"大/小/0：       {string.Join("  ", recent.Select(x => x.Size))}{Environment.NewLine}" +
            $"单/双/0：       {string.Join("  ", recent.Select(x => x.Parity))}{Environment.NewLine}" +
            $"1st/2nd/3rd/0： {string.Join("  ", recent.Select(x => x.Dozen))}{Environment.NewLine}" +
            $"列/0：           {string.Join("  ", recent.Select(x => x.Column))}";
    }

    private void UpdateConditionalReference(IReadOnlyList<ResultRow> results)
    {
        if (results.Count == 0)
        {
            RecommendationText.Text = "还没有结果。记录至少 5 次与当前连段长度相同的历史连段后，才会显示对应的历史后续分布。";
            return;
        }

        var lines = new List<string> { $"总样本：{results.Count} 转；参考最近连段后的历史结果。", "" };
        AddConditionalLine(lines, "红/黑/0", results.Select(x => x.Color == "Red" ? "红" : x.Color == "Black" ? "黑" : "0").ToArray());
        AddConditionalLine(lines, "大/小/0", results.Select(x => x.Size).ToArray());
        AddConditionalLine(lines, "单/双/0", results.Select(x => x.Parity).ToArray());
        AddConditionalLine(lines, "1st/2nd/3rd/0", results.Select(x => x.Dozen).ToArray());
        AddConditionalLine(lines, "第1/2/3列/0", results.Select(x => x.Column).ToArray());
        lines.Add("");
        lines.Add("解读：这里只报告相似历史连段之后实际出现过什么，不把‘连开后该反转’当成规律。公平轮盘中连开不会改变下一转理论概率；若相似样本少于 5 次，会明确标注样本不足。");
        RecommendationText.Text = string.Join(Environment.NewLine, lines);
    }

    private static void AddConditionalLine(List<string> lines, string title, string[] sequence)
    {
        var current = sequence[^1];
        var runLength = 1;
        for (var i = sequence.Length - 2; i >= 0 && sequence[i] == current; i--) runLength++;

        var nextCounts = new Dictionary<string, int>();
        // Each earlier maximal run is one comparable observation; count the outcome after it.
        for (var start = 0; start < sequence.Length - 1;)
        {
            var end = start + 1;
            while (end < sequence.Length && sequence[end] == sequence[start]) end++;
            var length = end - start;
            if (length == runLength && end < sequence.Length)
            {
                var next = sequence[end];
                nextCounts[next] = nextCounts.GetValueOrDefault(next) + 1;
            }
            start = end;
        }

        var observations = nextCounts.Values.Sum();
        if (observations < MinimumComparableRuns)
        {
            lines.Add($"{title,-13} 当前连开 {current} × {runLength}；相同长度的历史连段仅 {observations} 次，样本不足，不给出方向。");
            return;
        }

        var top = nextCounts.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal).First();
        lines.Add($"{title,-13} 当前 {current} 连开 {runLength} 次；历史同长度连段后，{top.Key} 最多：{top.Value}/{observations} ({top.Value * 100.0 / observations:F1}%)。仅为历史样本排序，不代表下一转更可能。");
    }

    private void UpdateCombinationFrequencies(IReadOnlyList<ResultRow> results)
    {
        if (results.Count == 0)
        {
            CombinationText.Text = "暂无已记录结果。";
            return;
        }

        var sample = results.TakeLast(CombinationWindow).Select(x => x.Number).ToArray();
        var streets = Enumerable.Range(0, 12)
            .Select(row => new[] { row * 3 + 1, row * 3 + 2, row * 3 + 3 })
            .Select(numbers => (Numbers: numbers, Hits: sample.Count(n => numbers.Contains(n))))
            .OrderByDescending(x => x.Hits).ThenBy(x => x.Numbers[0]).Take(3).ToArray();

        var corners = new List<(int[] Numbers, int Hits)>();
        for (var row = 0; row < 11; row++)
        for (var col = 0; col < 2; col++)
        {
            var first = row * 3 + col + 1;
            var numbers = new[] { first, first + 1, first + 3, first + 4 };
            corners.Add((numbers, sample.Count(n => numbers.Contains(n))));
        }
        var topCorners = corners.OrderByDescending(x => x.Hits).ThenBy(x => x.Numbers[0]).Take(3).ToArray();

        var lines = new List<string> { $"最近 {sample.Length} 转（最多取 {CombinationWindow} 转）街注频次最高：" };
        lines.AddRange(streets.Select(x => $"  {string.Join("–", x.Numbers)}：{x.Hits} 次 ({x.Hits * 100.0 / sample.Length:F1}%)"));
        lines.Add("");
        lines.Add("四数角注频次最高：");
        lines.AddRange(topCorners.Select(x => $"  {string.Join(", ", x.Numbers)}：{x.Hits} 次 ({x.Hits * 100.0 / sample.Length:F1}%)"));
        lines.Add("");
        lines.Add("这些是最近样本中命中次数较多的组合，组合不是‘相邻轮盘轮序’预测；下一转固定 3/4 个号码的理论命中率仍分别为 3/37 (8.11%)、4/37 (10.81%)，且包含 0 时号码格规则以实际游戏为准。");
        CombinationText.Text = string.Join(Environment.NewLine, lines);
    }
}
