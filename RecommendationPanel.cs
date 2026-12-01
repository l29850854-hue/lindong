using System.Windows;
using System.Windows.Threading;

namespace RouletteTracker;

public partial class MainWindow
{
    private DispatcherTimer? recommendationTimer;

    private void RecommendationWindow_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateRecommendationPanel();
        recommendationTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        recommendationTimer.Tick += (_, _) => UpdateRecommendationPanel();
        recommendationTimer.Start();
    }

    private void RecommendationWindow_Closed(object? sender, EventArgs e)
    {
        recommendationTimer?.Stop();
    }

    private void UpdateRecommendationPanel()
    {
        if (RecommendationText is null || db is null) return;

        var frequencies = Enumerable.Range(0, 37).ToDictionary(n => n, _ => 0);
        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT number, COUNT(*) FROM spins GROUP BY number";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var number = reader.GetInt32(0);
                if (frequencies.ContainsKey(number)) frequencies[number] = reader.GetInt32(1);
            }
        }

        var total = frequencies.Values.Sum();
        if (total == 0)
        {
            RecommendationText.Text = "还没有已记录结果。\n\n理论基准（单零欧式轮盘）：\n单个数字：1/37 = 2.70%\n任意3个数字：3/37 = 8.11%\n任意4个数字：4/37 = 10.81%\n红/黑、单双、大/小：各18/37 = 48.65%\n每打/每列：各12/37 = 32.43%";
            return;
        }

        var lines = new List<string> { $"样本量：{total} 转", "", "记录中出现最多的单号（仅回顾历史）：" };
        foreach (var item in frequencies.OrderByDescending(x => x.Value).ThenBy(x => x.Key).Take(5))
            lines.Add($"  {item.Key,2}：{item.Value,4} 次，{item.Value * 100.0 / total,5:F1}%（理论 2.70%）");

        var bets = new List<(string Name, int Hits, int Baseline)>
        {
            ("红", frequencies.Where(x => Roulette.Color(x.Key) == "Red").Sum(x => x.Value), 18),
            ("黑", frequencies.Where(x => Roulette.Color(x.Key) == "Black").Sum(x => x.Value), 18),
            ("单", frequencies.Where(x => x.Key > 0 && x.Key % 2 == 1).Sum(x => x.Value), 18),
            ("双", frequencies.Where(x => x.Key > 0 && x.Key % 2 == 0).Sum(x => x.Value), 18),
            ("小 1–18", frequencies.Where(x => x.Key is >= 1 and <= 18).Sum(x => x.Value), 18),
            ("大 19–36", frequencies.Where(x => x.Key is >= 19 and <= 36).Sum(x => x.Value), 18),
            ("1st 12", frequencies.Where(x => x.Key is >= 1 and <= 12).Sum(x => x.Value), 12),
            ("2nd 12", frequencies.Where(x => x.Key is >= 13 and <= 24).Sum(x => x.Value), 12),
            ("3rd 12", frequencies.Where(x => x.Key is >= 25 and <= 36).Sum(x => x.Value), 12),
            ("第1列", frequencies.Where(x => x.Key > 0 && x.Key % 3 == 1).Sum(x => x.Value), 12),
            ("第2列", frequencies.Where(x => x.Key > 0 && x.Key % 3 == 2).Sum(x => x.Value), 12),
            ("第3列", frequencies.Where(x => x.Key > 0 && x.Key % 3 == 0).Sum(x => x.Value), 12)
        };

        lines.Add("");
        lines.Add("外盘/打/列：按本地样本命中率排序（理论基准）：");
        foreach (var bet in bets.OrderByDescending(x => x.Hits / (double)total).ThenBy(x => x.Name).Take(6))
            lines.Add($"  {bet.Name,-7} {bet.Hits,4}/{total,-4} = {bet.Hits * 100.0 / total,5:F1}%（理论 {bet.Baseline}/37 = {bet.Baseline * 100.0 / 37:F1}%）");

        var orderedNumbers = frequencies.OrderByDescending(x => x.Value).ThenBy(x => x.Key).ToArray();
        foreach (var size in new[] { 3, 4 })
        {
            var picks = orderedNumbers.Take(size).ToArray();
            var hits = picks.Sum(x => x.Value);
            lines.Add("");
            lines.Add($"样本中频次最高的 {size} 个数字组合：{string.Join(", ", picks.Select(x => x.Key))}");
            lines.Add($"  记录命中 {hits}/{total} = {hits * 100.0 / total:F1}%（任意固定{size}个数字理论 {size}/37 = {size * 100.0 / 37:F1}%）");
        }

        lines.Add("");
        lines.Add("提示：这是历史样本排序，不代表这些选项下一转更容易出现；每个固定单号下一转仍是 1/37。样本越少，波动越大。");
        RecommendationText.Text = string.Join(Environment.NewLine, lines);
    }
}
