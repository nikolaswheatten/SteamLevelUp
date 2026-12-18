namespace SteamLevelUp;

public static class Xp
{
    public const int PerBadgeLevel = 100;
    public const int MaxGameBadgeLevel = 5;

    /// <summary>Сколько XP стоит переход с уровня (level-1) на level: 100 за уровни 1–10, 200 за 11–20 и т.д.</summary>
    public static int XpForSingleLevel(int level) => level <= 0 ? 0 : 100 * ((level + 9) / 10);

    /// <summary>Суммарный XP, нужный для уровня level.</summary>
    public static int TotalXpForLevel(int level)
    {
        var total = 0;
        for (var l = 1; l <= level; l++) total += XpForSingleLevel(l);
        return total;
    }

    public static int LevelForXp(int xp)
    {
        var level = 0;
        while (TotalXpForLevel(level + 1) <= xp) level++;
        return level;
    }
}
