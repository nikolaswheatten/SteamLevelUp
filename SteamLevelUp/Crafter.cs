using System.Security.Cryptography;
using System.Text.Json;

namespace SteamLevelUp;

/// <summary>Значок, для которого в инвентаре уже есть полные наборы карточек.</summary>
public sealed record CraftJob(GameInfo Game, int CurrentLevel, int Levels);

/// <summary>
/// Крафт значков тем же запросом, что и кнопка «Создать значок» на сайте Steam:
/// POST /profiles/&lt;id&gt;/ajaxcraftbadge/ (appid, series, border_color, levels, sessionid).
/// </summary>
public static class Crafter
{
    /// <summary>Сколько уровней каждого значка можно скрафтить из карточек, которые уже лежат в инвентаре.</summary>
    public static (List<CraftJob> Jobs, List<int> UnknownSets) FindCraftable(Dictionary<int, GameInfo> games, AccountState acc)
    {
        var jobs = new List<CraftJob>();
        var unknown = new List<int>();

        var appsWithCards = acc.OwnedCards.Keys
            .Select(h => int.TryParse(h.Split('-', 2)[0], out var a) ? a : 0)
            .Where(a => a > 0)
            .Distinct();

        foreach (var appid in appsWithCards)
        {
            // Состав набора берём из каталога: без него нельзя понять, все ли карточки на руках.
            if (!games.TryGetValue(appid, out var g) || !g.IsComplete)
            {
                unknown.Add(appid);
                continue;
            }
            var current = acc.BadgeLevels.GetValueOrDefault(appid);
            var sets = g.Cards.Min(c => acc.OwnedCards.GetValueOrDefault(c.Hash));
            var levels = Math.Min(sets, Xp.MaxGameBadgeLevel - current);
            if (levels > 0) jobs.Add(new CraftJob(g, current, levels));
        }
        return (jobs.OrderBy(j => j.Game.Name, StringComparer.OrdinalIgnoreCase).ToList(), unknown);
    }

    /// <summary>Крафтит значок сразу на нужное число уровней. Возвращает null при успехе или текст ошибки.</summary>
    public static async Task<string?> CraftAsync(string steamId64, string loginSecureCookie, CraftJob job)
    {
        // sessionid — защита от CSRF: Steam сверяет значение из cookie и из формы, оно может быть любым.
        var sessionId = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        var profile = $"https://steamcommunity.com/profiles/{steamId64}";

        using var req = new HttpRequestMessage(HttpMethod.Post, profile + "/ajaxcraftbadge/")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["appid"] = job.Game.AppId.ToString(),
                ["series"] = "1",
                ["border_color"] = "0",
                ["levels"] = job.Levels.ToString(),
                ["sessionid"] = sessionId,
            }),
        };
        req.Headers.TryAddWithoutValidation("Cookie", $"steamLoginSecure={loginSecureCookie}; sessionid={sessionId}");
        req.Headers.Referrer = new Uri($"{profile}/gamecards/{job.Game.AppId}/");
        req.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        req.Headers.TryAddWithoutValidation("Origin", "https://steamcommunity.com");

        try
        {
            using var resp = await Http.Client.SendAsync(req);
            var body = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
                return $"HTTP {(int)resp.StatusCode}";
            try
            {
                using var doc = JsonDocument.Parse(body);
                var ok = doc.RootElement.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.Number && s.GetInt32() == 1;
                return ok ? null : "Steam отказал (success=" + (s.ValueKind == JsonValueKind.Undefined ? "?" : s.ToString()) + ")";
            }
            catch (JsonException)
            {
                return "Steam вернул не JSON: возможно, сессия устарела (--logout, затем --login)";
            }
        }
        catch (HttpRequestException e)
        {
            return "сеть: " + e.Message;
        }
    }

    /// <summary>Крафтит значки по очереди без вопросов. Возвращает (скрафчено уровней, ошибок).</summary>
    public static async Task<(int Done, int Failed)> CraftJobsAsync(IEnumerable<CraftJob> jobs, string steamId64, string loginSecureCookie, Action<string> log)
    {
        int done = 0, failed = 0;
        foreach (var j in jobs)
        {
            var err = await CraftAsync(steamId64, loginSecureCookie, j);
            if (err == null)
            {
                done += j.Levels;
                log($"✓ {j.Game.Name}: значок {j.CurrentLevel}→{j.CurrentLevel + j.Levels}");
            }
            else
            {
                failed++;
                log($"✗ {j.Game.Name}: {err}");
            }
            await Task.Delay(1200); // не спешим, как и при ручном крафте
        }
        return (done, failed);
    }

    public static async Task<int> RunAsync(Dictionary<int, GameInfo> games, AccountState acc, string loginSecureCookie, bool assumeYes, Action<string> log)
    {
        var (jobs, unknown) = FindCraftable(games, acc);

        Console.WriteLine();
        if (unknown.Count > 0)
            log($"Пропускаю игр: {unknown.Count} — их состава набора нет в каталоге (например, appid {string.Join(", ", unknown.Take(5))}).");
        if (jobs.Count == 0)
        {
            Console.WriteLine("Готовых к крафту значков нет: ни для одной игры не набран полный комплект карточек.");
            return 0;
        }

        var total = jobs.Sum(j => j.Levels);
        Console.WriteLine($"Можно скрафтить из имеющихся карточек: {jobs.Count} значков, {total} уровней, +{total * Xp.PerBadgeLevel} XP.");
        Console.WriteLine();
        foreach (var j in jobs)
            Console.WriteLine($"  {j.Game.Name} ({j.Game.AppId}): {j.CurrentLevel}→{j.CurrentLevel + j.Levels}");
        Console.WriteLine();
        Console.WriteLine("Крафт необратим: карточки будут израсходованы.");

        if (!assumeYes)
        {
            Console.Write("Скрафтить всё? [y/N]: ");
            var answer = Console.ReadLine()?.Trim().ToLowerInvariant();
            if (answer is not ("y" or "yes" or "д" or "да"))
            {
                Console.WriteLine("Отменено, ничего не скрафчено.");
                return 0;
            }
        }

        var (done, failed) = await CraftJobsAsync(jobs, acc.SteamId64, loginSecureCookie, log);
        var newXp = acc.Xp + done * Xp.PerBadgeLevel;
        Console.WriteLine();
        Console.WriteLine($"Скрафчено уровней: {done} (+{done * Xp.PerBadgeLevel} XP), ошибок: {failed}. " +
                          $"Уровень: {acc.Level} → {Xp.LevelForXp(newXp)}.");
        return failed == 0 ? 0 : 4;
    }
}
