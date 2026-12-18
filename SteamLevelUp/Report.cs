using System.Globalization;
using System.Text;

namespace SteamLevelUp;

public static class Report
{
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

    public static string Money(decimal v, int currency) => currency switch
    {
        1 => "$" + v.ToString("0.00", CultureInfo.InvariantCulture),
        2 => "£" + v.ToString("0.00", CultureInfo.InvariantCulture),
        3 => v.ToString("0.00", Ru) + " €",
        5 => v.ToString("0.00", Ru) + " ₽",
        18 => v.ToString("0.00", Ru) + " ₴",
        37 => v.ToString("0.00", Ru) + " ₸",
        _ => v.ToString("0.00", Ru) + $" (валюта {currency})",
    };

    /// <summary>Крафты, сгруппированные по игре: игра → уровни значка с … по …, сколько каких карточек купить.</summary>
    public sealed record GameGroup(GameInfo Game, int FromLevel, int ToLevel, Dictionary<CardInfo, int> Buy, decimal Cost, bool Verified);

    public static List<GameGroup> Group(Plan plan) =>
        plan.Steps
            .GroupBy(s => s.Game.AppId)
            .Select(g =>
            {
                var buy = new Dictionary<CardInfo, int>();
                foreach (var s in g)
                    foreach (var c in s.ToBuy)
                        buy[c] = buy.GetValueOrDefault(c) + 1;
                return new GameGroup(g.First().Game, g.Min(s => s.BadgeLevel) - 1, g.Max(s => s.BadgeLevel),
                    buy, g.Sum(s => s.Cost), g.All(s => s.AllVerified));
            })
            .OrderBy(g => g.Cost / (g.ToLevel - g.FromLevel))
            .ToList();

    private const string MultiBuyBase = "https://steamcommunity.com/market/multibuy?appid=753";

    /// <summary>
    /// Предел длины одной ссылки мультипокупки. Проверено: Steam принимает адреса примерно до 3750 символов,
    /// длиннее (~3950) отвечает 502. Берём с запасом.
    /// </summary>
    public const int MaxMultiBuyUrlLength = 3000;

    public static string MultiBuyUrl(GameGroup g) => MultiBuyUrls(g.Buy).Single();

    /// <summary>
    /// Ссылки мультипокупки на весь список карточек. Если одна ссылка выходит длиннее предела,
    /// список делится на несколько ссылок, не разрывая карточки одной игры.
    /// </summary>
    public static List<string> MultiBuyUrls(IEnumerable<KeyValuePair<CardInfo, int>> buy)
    {
        var parts = buy
            .GroupBy(kv => kv.Key.Hash.Split('-', 2)[0])
            .Select(g => string.Concat(g.OrderBy(kv => kv.Key.Name)
                .Select(kv => $"&items[]={Uri.EscapeDataString(kv.Key.Hash)}&qty[]={kv.Value}")))
            .ToList();

        var urls = new List<string>();
        var sb = new StringBuilder(MultiBuyBase);
        foreach (var p in parts)
        {
            if (sb.Length > MultiBuyBase.Length && sb.Length + p.Length > MaxMultiBuyUrlLength)
            {
                urls.Add(sb.ToString());
                sb.Clear().Append(MultiBuyBase);
            }
            sb.Append(p);
        }
        if (sb.Length > MultiBuyBase.Length) urls.Add(sb.ToString());
        return urls;
    }

    /// <summary>Все карточки плана разом: одинаковые карточки из разных шагов складываются.</summary>
    public static Dictionary<CardInfo, int> AllToBuy(IEnumerable<GameGroup> groups)
    {
        var all = new Dictionary<CardInfo, int>();
        foreach (var g in groups)
            foreach (var (c, q) in g.Buy)
                all[c] = all.GetValueOrDefault(c) + q;
        return all;
    }

    public static string BadgeUrl(string steamId, int appid) =>
        string.IsNullOrEmpty(steamId)
            ? $"https://steamcommunity.com/my/gamecards/{appid}/"
            : $"https://steamcommunity.com/profiles/{steamId}/gamecards/{appid}/";

    public static void PrintConsole(Plan plan, AccountState acc, int targetLevel, int currency)
    {
        var groups = Group(plan);
        var newXp = acc.Xp + plan.XpGained;
        var newLevel = Xp.LevelForXp(newXp);

        Console.WriteLine();
        Console.WriteLine($"Сейчас: уровень {acc.Level}, {acc.Xp} XP. Значков игр в работе: {acc.BadgeLevels.Count}, обычных карточек в инвентаре: {acc.OwnedCards.Values.Sum()}.");
        if (targetLevel > acc.Level)
            Console.WriteLine($"Цель: уровень {targetLevel} — нужно {Xp.TotalXpForLevel(targetLevel) - acc.Xp} XP.");
        Console.WriteLine();

        if (plan.Steps.Count == 0)
        {
            Console.WriteLine("План пуст: под заданные условия ничего не нашлось.");
            return;
        }

        const int nameW = 38;
        Console.WriteLine($"{"#",3}  {"Игра",-nameW} {"Значок",7} {"Карточек",9} {"Стоимость",14}  ");
        Console.WriteLine(new string('─', 3 + 2 + nameW + 1 + 7 + 1 + 9 + 1 + 14 + 3));
        var i = 0;
        foreach (var g in groups)
        {
            i++;
            var name = g.Game.Name.Length > nameW ? g.Game.Name[..(nameW - 1)] + "…" : g.Game.Name;
            var cost = g.Cost == 0 ? "бесплатно" : Money(g.Cost, currency);
            var mark = g.Verified ? "" : " ≈";
            Console.WriteLine($"{i,3}  {name,-nameW} {g.FromLevel + "→" + g.ToLevel,7} {g.Buy.Values.Sum(),9} {cost,14}{mark}");
        }
        Console.WriteLine(new string('─', 3 + 2 + nameW + 1 + 7 + 1 + 9 + 1 + 14 + 3));

        var free = plan.Steps.Count(s => s.Cost == 0);
        Console.WriteLine($"Итого: {plan.Steps.Count} крафтов (+{plan.XpGained} XP) за {Money(plan.Total, currency)}" +
                          (free > 0 ? $", из них {free} — из уже имеющихся карточек" : "") + ".");
        Console.WriteLine($"Уровень после крафта: {acc.Level} → {newLevel} ({newXp} XP, до следующего {Xp.TotalXpForLevel(newLevel + 1) - newXp} XP).");
        Console.WriteLine($"Средняя цена 100 XP: {Money(plan.Total / plan.Steps.Count, currency)}.");
        if (!plan.AllVerified)
            Console.WriteLine("≈ — цена оценена по каталогу в USD и не проверена на рынке Steam (кончился лимит запросов).");
    }

    public static void WriteMarkdown(string path, Plan plan, AccountState acc, int currency, DateTimeOffset catalogTime)
    {
        var groups = Group(plan);
        var sb = new StringBuilder();
        sb.AppendLine($"# План прокачки уровня Steam");
        sb.AppendLine();
        sb.AppendLine($"Составлен {DateTime.Now:dd.MM.yyyy HH:mm}, каталог цен от {catalogTime.ToLocalTime():dd.MM.yyyy HH:mm}.");
        sb.AppendLine($"Уровень {acc.Level} → {Xp.LevelForXp(acc.Xp + plan.XpGained)}: {plan.Steps.Count} крафтов, +{plan.XpGained} XP, **{Money(plan.Total, currency)}**.");
        sb.AppendLine();
        sb.AppendLine("Цены — минимальная цена одной карточки на рынке. При покупке нескольких копий одной карточки часть может оказаться дороже.");
        sb.AppendLine("Кнопка «Купить всё» открывает мультипокупку Steam: проверьте цены перед подтверждением.");
        sb.AppendLine();

        var all = AllToBuy(groups);
        if (all.Count > 0)
        {
            var urls = MultiBuyUrls(all);
            var total = Money(plan.Total, currency);
            if (urls.Count == 1)
                sb.AppendLine($"## [🛒 Купить весь план одной ссылкой]({urls[0]}) — {all.Values.Sum()} карточек, ~{total}");
            else
            {
                sb.AppendLine($"## Купить весь план: {all.Values.Sum()} карточек, ~{total}");
                sb.AppendLine();
                sb.AppendLine("План слишком большой для одной ссылки, поэтому он разбит на части:");
                sb.AppendLine();
                for (var k = 0; k < urls.Count; k++)
                    sb.AppendLine($"- [🛒 Часть {k + 1} из {urls.Count}]({urls[k]})");
            }
            sb.AppendLine();
            sb.AppendLine("После покупки скрафтите значки по ссылкам «Значок» в таблице ниже.");
            sb.AppendLine();
        }
        sb.AppendLine("| # | Игра | Значок | Карточек | Стоимость | Купить | Скрафтить |");
        sb.AppendLine("|---|---|---|---|---|---|---|");
        var i = 0;
        foreach (var g in groups)
        {
            i++;
            var cost = g.Cost == 0 ? "бесплатно" : Money(g.Cost, currency) + (g.Verified ? "" : " ≈");
            var buy = g.Buy.Count == 0 ? "—" : $"[Купить всё]({MultiBuyUrl(g)})";
            sb.AppendLine($"| {i} | {Escape(g.Game.Name)} ({g.Game.AppId}) | {g.FromLevel}→{g.ToLevel} | {g.Buy.Values.Sum()} | {cost} | {buy} | [Значок]({BadgeUrl(acc.SteamId64, g.Game.AppId)}) |");
        }
        sb.AppendLine();
        sb.AppendLine("## Карточки по играм");
        foreach (var g in groups.Where(g => g.Buy.Count > 0))
        {
            sb.AppendLine();
            sb.AppendLine($"**{Escape(g.Game.Name)}**, значок {g.FromLevel}→{g.ToLevel}");
            foreach (var (c, qty) in g.Buy.OrderBy(kv => kv.Key.Name))
                sb.AppendLine($"- [{Escape(c.Name)}](https://steamcommunity.com/market/listings/753/{Uri.EscapeDataString(c.Hash)}) × {qty}");
        }
        File.WriteAllText(path, sb.ToString());
    }

    /// <summary>Тот же план в HTML: открывается в браузере, ссылки кликабельны.</summary>
    public static void WriteHtml(string path, Plan plan, AccountState acc, int currency, DateTimeOffset catalogTime)
    {
        static string H(string s) => System.Net.WebUtility.HtmlEncode(s);
        var groups = Group(plan);
        var all = AllToBuy(groups);
        var sb = new StringBuilder();
        sb.Append("""
            <!DOCTYPE html><html lang="ru"><head><meta charset="utf-8"><title>План прокачки Steam</title>
            <style>
            body{font:15px/1.5 system-ui,sans-serif;background:#1b2838;color:#c7d5e0;max-width:1000px;margin:24px auto;padding:0 16px}
            h1{color:#fff;font-weight:600}a{color:#66c0f4}table{border-collapse:collapse;width:100%;margin:16px 0}
            th,td{padding:6px 10px;border-bottom:1px solid #2a475e;text-align:left}th{color:#8f98a0;font-weight:500}
            td.num{text-align:right;font-variant-numeric:tabular-nums}.btn{display:inline-block;padding:6px 14px;margin:4px 6px 4px 0;
            background:#5c7e10;color:#fff;text-decoration:none;border-radius:3px}.muted{color:#8f98a0}
            </style></head><body>
            """);
        sb.Append($"<h1>План прокачки уровня Steam</h1>");
        sb.Append($"<p>Уровень {acc.Level} → {Xp.LevelForXp(acc.Xp + plan.XpGained)}: {plan.Steps.Count} крафтов, +{plan.XpGained} XP, <b>{H(Money(plan.Total, currency))}</b>.<br>");
        sb.Append($"<span class=muted>Составлен {DateTime.Now:dd.MM.yyyy HH:mm}, каталог цен от {catalogTime.ToLocalTime():dd.MM.yyyy HH:mm}. Перед подтверждением покупки сверьте сумму в Steam.</span></p>");
        if (all.Count > 0)
        {
            var urls = MultiBuyUrls(all);
            sb.Append("<p>");
            for (var k = 0; k < urls.Count; k++)
                sb.Append($"<a class=btn href=\"{H(urls[k])}\" target=_blank>🛒 Купить весь план{(urls.Count > 1 ? $" — часть {k + 1} из {urls.Count}" : "")}</a>");
            sb.Append("</p>");
        }
        sb.Append("<table><tr><th>#</th><th>Игра</th><th>Значок</th><th class=num>Карточек</th><th class=num>Стоимость</th><th></th><th></th></tr>");
        var i = 0;
        foreach (var g in groups)
        {
            i++;
            var cost = g.Cost == 0 ? "бесплатно" : Money(g.Cost, currency) + (g.Verified ? "" : " ≈");
            var buy = g.Buy.Count == 0 ? "" : $"<a href=\"{H(MultiBuyUrl(g))}\" target=_blank>Купить</a>";
            sb.Append($"<tr><td>{i}</td><td>{H(g.Game.Name)}</td><td>{g.FromLevel}→{g.ToLevel}</td><td class=num>{g.Buy.Values.Sum()}</td>" +
                      $"<td class=num>{H(cost)}</td><td>{buy}</td><td><a href=\"{H(BadgeUrl(acc.SteamId64, g.Game.AppId))}\" target=_blank>Значок</a></td></tr>");
        }
        sb.Append("</table></body></html>");
        File.WriteAllText(path, sb.ToString());
    }

    public static void WriteCsv(string path, Plan plan, int currency)
    {
        var sb = new StringBuilder("appid;game;badge_level;card;market_hash_name;price;verified\n");
        foreach (var s in plan.Steps)
            foreach (var c in s.ToBuy)
                sb.Append($"{s.Game.AppId};{Csv(s.Game.Name)};{s.BadgeLevel};{Csv(c.Name)};{Csv(c.Hash)};")
                  .Append(s.Prices[c.Hash].ToString(CultureInfo.InvariantCulture))
                  .Append($";{s.AllVerified}\n");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
    }

    private static string Escape(string s) => s.Replace("|", "\\|");
    private static string Csv(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
}
