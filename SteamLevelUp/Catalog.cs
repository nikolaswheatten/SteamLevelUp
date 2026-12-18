using System.IO.Compression;
using System.Text.Json;

namespace SteamLevelUp;

public sealed record CardInfo(string Hash, string Name, decimal Usd, int Listings);

public sealed class GameInfo
{
    public int AppId { get; init; }
    public string Name { get; init; } = "";
    public List<CardInfo> Cards { get; } = new();

    /// <summary>Когда SteamT отдельно перепроверял полный состав набора (0 — никогда).</summary>
    public long VerifiedMs { get; init; }

    /// <summary>Размер набора по данным SteamCardExchange.</summary>
    public int? SceSetSize { get; set; }

    /// <summary>Знаем ли мы все карточки набора (иначе цена набора занижена).</summary>
    public bool IsComplete => Cards.Count >= 5 && (SceSetSize is int n ? Cards.Count == n : VerifiedMs > 0);
}

/// <summary>
/// Каталог цен карточек из сторонних источников, чтобы не опрашивать весь рынок Steam:
///  • SteamT-Data (github.com/SNOYP/SteamT-Data) — минимальная цена каждой карточки в USD, обновление ~20 мин;
///  • SteamCardExchange — размер набора каждой игры (проверка, что в каталоге нет пропусков).
/// </summary>
public static class Catalog
{
    private const string SteamTUrl = "https://github.com/SNOYP/SteamT-Data/releases/download/data/catalog.tsv.gz";
    private const string SceUrl = "https://www.steamcardexchange.net/api/request.php?GetBadgePrices_Guest";

    public static async Task<Dictionary<int, GameInfo>> LoadAsync(string cacheDir, Action<string> log)
    {
        Directory.CreateDirectory(cacheDir);

        var tsvPath = Path.Combine(cacheDir, "steamt_catalog.tsv.gz");
        if (IsStale(tsvPath, TimeSpan.FromMinutes(20)))
        {
            log("Скачиваю каталог цен SteamT…");
            await File.WriteAllBytesAsync(tsvPath, await Http.GetBytesAsync(SteamTUrl));
        }
        var games = ParseSteamT(tsvPath);

        var scePath = Path.Combine(cacheDir, "sce_badgeprices.json");
        try
        {
            if (IsStale(scePath, TimeSpan.FromHours(6)))
            {
                log("Скачиваю размеры наборов с SteamCardExchange…");
                var json = await Http.GetStringAsync(SceUrl, new Dictionary<string, string> { ["X-Requested-With"] = "XMLHttpRequest" });
                await File.WriteAllTextAsync(scePath, json);
            }
            ApplySce(games, scePath);
        }
        catch (Exception e)
        {
            log($"SteamCardExchange недоступен ({e.Message}); полноту наборов проверю только по данным SteamT.");
        }

        return games;
    }

    private static bool IsStale(string path, TimeSpan ttl) =>
        !File.Exists(path) || DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > ttl;

    public static DateTimeOffset CatalogTime(string cacheDir)
    {
        var p = Path.Combine(cacheDir, "steamt_catalog.tsv.gz");
        using var r = new StreamReader(new GZipStream(File.OpenRead(p), CompressionMode.Decompress));
        var first = r.ReadLine()?.Split('\t');
        return first is ["T", var ms] && long.TryParse(ms, out var v)
            ? DateTimeOffset.FromUnixTimeMilliseconds(v)
            : new DateTimeOffset(File.GetLastWriteTimeUtc(p));
    }

    private static Dictionary<int, GameInfo> ParseSteamT(string path)
    {
        // Формат: T\t<ms> ; G\t<appid>\t<игра>\t<verified ms> ; C\t<карточка>\t<hash>\t<usd>\t<лотов>
        var games = new Dictionary<int, GameInfo>();
        GameInfo? cur = null;
        using var reader = new StreamReader(new GZipStream(File.OpenRead(path), CompressionMode.Decompress));
        while (reader.ReadLine() is { } line)
        {
            var p = line.Split('\t');
            switch (p[0])
            {
                case "G" when p.Length >= 4:
                    cur = new GameInfo
                    {
                        AppId = int.Parse(p[1]),
                        Name = p[2],
                        VerifiedMs = long.TryParse(p[3], out var v) ? v : 0,
                    };
                    games[cur.AppId] = cur;
                    break;
                case "C" when p.Length >= 5 && cur != null:
                    cur.Cards.Add(new CardInfo(p[2], p[1],
                        decimal.Parse(p[3], System.Globalization.CultureInfo.InvariantCulture),
                        int.Parse(p[4])));
                    break;
            }
        }
        return games;
    }

    private static void ApplySce(Dictionary<int, GameInfo> games, string path)
    {
        // data: [[["appid","название"], размер_набора, "$цена", время, ...], ...]
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var row in doc.RootElement.GetProperty("data").EnumerateArray())
        {
            var appStr = row[0][0].GetString();
            if (!int.TryParse(appStr, out var appid)) continue;
            if (games.TryGetValue(appid, out var g) && row[1].ValueKind == JsonValueKind.Number)
                g.SceSetSize = row[1].GetInt32();
        }
    }
}
