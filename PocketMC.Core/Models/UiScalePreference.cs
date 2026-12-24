namespace PocketMC.Core.Models;

public static class UiScalePreference
{
    public static IReadOnlyList<int> Options { get; } = Array.AsReadOnly(new[] { 75, 100, 125, 150, 175, 200 });

    public static int Normalize(int value) =>
        value is <= 0 ? 100 : Options.MinBy(percent => Math.Abs((long)percent - value));
}
