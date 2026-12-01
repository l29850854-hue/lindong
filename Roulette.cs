namespace RouletteTracker;
public static class Roulette
{
    private static readonly HashSet<int> Red = new() { 1,3,5,7,9,12,14,16,18,19,21,23,25,27,30,32,34,36 };
    public static string Color(int n) => n == 0 ? "Green" : Red.Contains(n) ? "Red" : "Black";
    public static string OddEven(int n) => n == 0 ? "Zero" : n % 2 == 0 ? "Even" : "Odd";
    public static string SmallBig(int n) => n == 0 ? "Zero" : n <= 18 ? "Small" : "Big";
    public static string Dozen(int n) => n == 0 ? "Zero" : n <= 12 ? "1st" : n <= 24 ? "2nd" : "3rd";
    public static string Column(int n) => n == 0 ? "Zero" : n % 3 == 1 ? "1st" : n % 3 == 2 ? "2nd" : "3rd";
}
