using System.Text.Json;

namespace SteamLevelUp;

public sealed class AccountState
{
    public string SteamId64 { get; init; } = "";
    public int Level { get; init; }
    public int Xp { get; init; }

    /// <summary>appid → уровень обычного (не металлического) значка игры.</summary>
    public Dictionary<int, int> BadgeLevels { get; init; } = new();

    /// <summary>market_hash_name обычной карточки → сколько штук в инвентаре.</summary>
    public Dictionary<string, int> OwnedCards { get; init; } = new();

    public static AccountState Empty(int level) => new() { Level = level, Xp = SteamLevelUp.Xp.TotalXpForLevel(level) };
}

public static class SteamAccount
{
    public static async Task<string> ResolveSteamIdAsync(string apiKey, string idOrVanity)
    {
        idOrVanity = idOrVanity.Trim().TrimEnd('/');
        // Разрешаем вставить ссылку на профиль целиком.
        var slash = idOrVanity.LastIndexOf('/');
        if (slash >= 0) idOrVanity = idOrVanity[(slash + 1)..];

        if (idOrVanity.Length == 17 && idOrVanity.All(char.IsDigit))
            return idOrVanity;

        var url = $"https://api.steampowered.com/ISteamUser/ResolveVanityURL/v1/?key={apiKey}&vanityurl={Uri.EscapeDataString(idOrVanity)}";
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(url));
        var r = doc.RootElement.GetProperty("response");
        if (r.GetProperty("success").GetInt32() != 1)
            throw new InvalidOperationException($"Не удалось найти профиль «{idOrVanity}».");
        return r.GetProperty("steamid").GetString()!;
    }

    /// <summary>Читает аккаунт по сессии из QR-входа или, если её нет, по API-ключу из конфига.</summary>
    public static async Task<AccountState> LoadAsync(Config cfg, SteamSession? session)
    {
        string steamId, auth, cookie;
        if (session != null)
        {
            steamId = session.SteamId64;
            auth = "access_token=" + Uri.EscapeDataString(session.AccessToken);
            cookie = session.LoginSecureCookie;
        }
        else
        {
            steamId = await ResolveSteamIdAsync(cfg.SteamApiKey, cfg.SteamId);
            auth = "key=" + cfg.SteamApiKey;
            cookie = cfg.SteamLoginSecure;
        }

        var url = $"https://api.steampowered.com/IPlayerService/GetBadges/v1/?{auth}&steamid={steamId}";
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(url));
        var r = doc.RootElement.GetProperty("response");
        if (!r.TryGetProperty("player_level", out var lvl))
            throw new InvalidOperationException(session != null
                ? "Steam не отдал значки по сессии. Попробуйте войти заново: --login"
                : "Steam не отдал значки: профиль или «Сведения об игре» скрыты, либо неверный API-ключ.");

        var badges = new Dictionary<int, int>();
        if (r.TryGetProperty("badges", out var arr))
        {
            foreach (var b in arr.EnumerateArray())
            {
                if (!b.TryGetProperty("appid", out var app)) continue;          // значки сообщества
                var foil = b.TryGetProperty("border_color", out var bc) && bc.GetInt32() != 0;
                if (foil) continue;
                badges[app.GetInt32()] = b.GetProperty("level").GetInt32();
            }
        }

        var owned = await LoadInventoryCardsAsync(steamId, cookie);

        return new AccountState
        {
            SteamId64 = steamId,
            Level = lvl.GetInt32(),
            Xp = r.GetProperty("player_xp").GetInt32(),
            BadgeLevels = badges,
            OwnedCards = owned,
        };
    }

    /// <summary>Обычные коллекционные карточки из инвентаря Steam (appid 753, context 6).</summary>
    public static async Task<Dictionary<string, int>> LoadInventoryCardsAsync(string steamId, string loginSecure)
    {
        var headers = new Dictionary<string, string>();
        if (!string.IsNullOrWhiteSpace(loginSecure))
            headers["Cookie"] = "steamLoginSecure=" + loginSecure;

        var owned = new Dictionary<string, int>();
        string? startAfter = null;
        for (var page = 0; page < 100; page++)
        {
            var url = $"https://steamcommunity.com/inventory/{steamId}/753/6?l=english&count=2000"
                      + (startAfter != null ? "&start_assetid=" + startAfter : "");
            string json;
            try
            {
                json = await Http.GetStringAsync(url, headers);
            }
            catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                throw new InvalidOperationException("Инвентарь закрыт. Откройте его или укажите SteamLoginSecure в конфиге.");
            }

            if (json == "null") break; // пустой инвентарь
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("assets", out var assets)) break;

            var cardClass = new Dictionary<string, string>(); // classid_instanceid → hash
            foreach (var d in root.GetProperty("descriptions").EnumerateArray())
            {
                if (!IsRegularCard(d)) continue;
                var key = d.GetProperty("classid").GetString() + "_" + d.GetProperty("instanceid").GetString();
                cardClass[key] = d.GetProperty("market_hash_name").GetString()!;
            }

            foreach (var a in assets.EnumerateArray())
            {
                var key = a.GetProperty("classid").GetString() + "_" + a.GetProperty("instanceid").GetString();
                if (!cardClass.TryGetValue(key, out var hash)) continue;
                var amount = int.TryParse(a.GetProperty("amount").GetString(), out var n) ? n : 1;
                owned[hash] = owned.GetValueOrDefault(hash) + amount;
            }

            if (root.TryGetProperty("more_items", out var more) && more.ValueKind == JsonValueKind.Number && more.GetInt32() == 1
                && root.TryGetProperty("last_assetid", out var last))
            {
                startAfter = last.GetString();
                await Task.Delay(1500);
            }
            else break;
        }
        return owned;
    }

    private static bool IsRegularCard(JsonElement d)
    {
        if (!d.TryGetProperty("tags", out var tags)) return false;
        bool card = false, regular = false;
        foreach (var t in tags.EnumerateArray())
        {
            var cat = t.GetProperty("category").GetString();
            var name = t.GetProperty("internal_name").GetString();
            if (cat == "item_class" && name == "item_class_2") card = true;
            if (cat == "cardborder" && name == "cardborder_0") regular = true;
        }
        return card && regular && d.TryGetProperty("market_hash_name", out _);
    }
}
