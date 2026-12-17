namespace Cerebrum.Core.Contracts;

public static class GameDayCalculator
{
    public const int DaysPerSeason = 3;
    public const int SeasonsPerYear = 4;

    public static double ComputeInGameDay(WorldContext world)
    {
        ArgumentNullException.ThrowIfNull(world);

        int seasonIndex = (world.Season ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "spring" => 0,
            "summer" => 1,
            "autumn" or "fall" => 2,
            "winter" => 3,
            _ => 0
        };

        int yearOffset = Math.Max(0, world.Year - 1) * SeasonsPerYear * DaysPerSeason;
        int dayOffset = Math.Max(0, world.Day - 1);
        return yearOffset + (seasonIndex * DaysPerSeason) + dayOffset + 1;
    }
}
