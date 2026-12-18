namespace SteamLevelUp;

/// <summary>Одно крафтование значка: +1 уровень значка игры = +100 XP.</summary>
public sealed class PlanStep
{
    public required GameInfo Game { get; init; }
    /// <summary>Уровень значка, который получится после этого крафта (1–5).</summary>
    public required int BadgeLevel { get; init; }
    /// <summary>Карточки, которые надо докупить для этого крафта (остальные уже есть в инвентаре).</summary>
    public required List<CardInfo> ToBuy { get; init; }
    /// <summary>Цена одной карточки из ToBuy (по hash).</summary>
    public required Dictionary<string, decimal> Prices { get; init; }
    public required decimal Cost { get; init; }
    public required bool AllVerified { get; init; }
}

public sealed class Plan
{
    public List<PlanStep> Steps { get; } = new();
    public decimal Total => Steps.Sum(s => s.Cost);
    public int XpGained => Steps.Count * Xp.PerBadgeLevel;
    public bool AllVerified => Steps.All(s => s.AllVerified);
}

public enum GoalKind { Levels, Budget }

public sealed record Goal(GoalKind Kind, int BadgeLevels = 0, decimal Budget = 0);

public sealed class Planner(Dictionary<int, GameInfo> games, AccountState account, MarketPrices? market, int currency)
{
    /// <summary>
    /// Курс «локальная цена / цена каталога в USD», оценённый по уже проверенным карточкам.
    /// Нужен, чтобы сравнивать проверенные и непроверенные карточки в одной валюте.
    /// </summary>
    public decimal EstimateRate()
    {
        if (currency == 1 || market == null) return 1m;
        var ratios = new List<decimal>();
        foreach (var g in games.Values)
            foreach (var c in g.Cards)
                if (c.Usd > 0 && market.TryGet(c.Hash, out var p) && p is decimal local)
                    ratios.Add(local / c.Usd);
        if (ratios.Count == 0) return 1m;
        ratios.Sort();
        return ratios[ratios.Count / 2];
    }

    public Plan Build(Goal goal)
    {
        var rate = EstimateRate();
        var all = new List<PlanStep>();

        foreach (var g in games.Values)
        {
            if (!g.IsComplete) continue;
            var current = account.BadgeLevels.GetValueOrDefault(g.AppId);
            if (current >= Xp.MaxGameBadgeLevel) continue;

            // Цена каждой карточки в локальной валюте; null — купить нельзя.
            var price = new Dictionary<string, (decimal? Value, bool Verified)>();
            foreach (var c in g.Cards)
            {
                if (market != null && market.TryGet(c.Hash, out var p))
                    price[c.Hash] = (p, true);
                else
                    price[c.Hash] = (c.Listings > 0 ? Math.Round(c.Usd * rate, 2) : null, false);
            }

            for (var j = 1; j <= Xp.MaxGameBadgeLevel - current; j++)
            {
                // Для j-го крафта нужна ещё одна копия каждой карточки, которой в инвентаре меньше j штук.
                var toBuy = g.Cards.Where(c => account.OwnedCards.GetValueOrDefault(c.Hash) < j).ToList();
                if (toBuy.Any(c => price[c.Hash].Value is null)) break;
                all.Add(new PlanStep
                {
                    Game = g,
                    BadgeLevel = current + j,
                    ToBuy = toBuy,
                    Prices = toBuy.ToDictionary(c => c.Hash, c => price[c.Hash].Value!.Value),
                    Cost = toBuy.Sum(c => price[c.Hash].Value!.Value),
                    AllVerified = toBuy.All(c => price[c.Hash].Verified),
                });
            }
        }

        // Все крафты дают одинаковые 100 XP, поэтому самый дешёвый путь — взять самые дешёвые крафты.
        // Внутри одной игры стоимость следующего уровня не меньше предыдущего, так что порядок уровней сохраняется.
        var plan = new Plan();
        decimal spent = 0;
        foreach (var s in all.OrderBy(s => s.Cost).ThenBy(s => s.BadgeLevel).ThenBy(s => s.Game.AppId))
        {
            if (goal.Kind == GoalKind.Levels && plan.Steps.Count >= goal.BadgeLevels) break;
            if (goal.Kind == GoalKind.Budget && spent + s.Cost > goal.Budget) break;
            plan.Steps.Add(s);
            spent += s.Cost;
        }
        return plan;
    }
}
