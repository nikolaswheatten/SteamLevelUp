using System.Globalization;
using System.Text.Json;

namespace SteamLevelUp;

/// <summary>
/// Точные цены карточек в валюте пользователя прямо с рынка Steam (priceoverview).
/// Запросы дорогие (~20 в минуту), поэтому спрашиваем только карточки из плана и кешируем ответы.
/// </summary>
public sealed class MarketPrices
{
    private sealed record Entry(decimal? Price, long CheckedMs);

    private readonly Config _cfg;
    private readonly string _cachePath;
    private readonly Dictionary<string, Entry> _cache;
    private DateTime _lastRequest = DateTime.MinValue;

    public int RequestsMade { get; private set; }
    public bool RateLimited { get; private set; }

    public MarketPrices(Config cfg)
    {
        _cfg = cfg;
        Directory.CreateDirectory(cfg.CacheDir);
        _cachePath = Path.Combine(cfg.CacheDir, $"prices_{cfg.Currency}.json");
        _cache = File.Exists(_cachePath)
            ? JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(_cachePath)) ?? new()
            : new();
    }

    public bool CanRequest => !RateLimited && RequestsMade < _cfg.MaxVerifyRequests;

    /// <summary>Проверенная цена: (true, цена) — карточка продаётся; (true, null) — сейчас не продаётся; false — не проверяли.</summary>
    public bool TryGet(string hash, out decimal? price)
    {
        price = null;
        if (!_cache.TryGetValue(hash, out var e)) return false;
        var age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - e.CheckedMs;
        if (age > _cfg.PriceCacheHours * 3600_000) return false;
        price = e.Price;
        return true;
    }

    public async Task<bool> FetchAsync(string hash)
    {
        if (!CanRequest) return false;

        var wait = _lastRequest.AddMilliseconds(_cfg.RequestDelayMs) - DateTime.UtcNow;
        if (wait > TimeSpan.Zero) await Task.Delay(wait);

        var url = $"https://steamcommunity.com/market/priceoverview/?appid=753&currency={_cfg.Currency}" +
                  $"&market_hash_name={Uri.EscapeDataString(hash)}";
        for (var attempt = 0; ; attempt++)
        {
            _lastRequest = DateTime.UtcNow;
            RequestsMade++;
            try
            {
                var json = await Http.GetStringAsync(url);
                using var doc = JsonDocument.Parse(json);
                decimal? price = null;
                if (doc.RootElement.TryGetProperty("lowest_price", out var lp))
                    price = ParsePrice(lp.GetString());
                _cache[hash] = new Entry(price, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                return true;
            }
            catch (RateLimitedException)
            {
                if (attempt >= 1 || !CanRequest) { RateLimited = true; return false; }
                await Task.Delay(TimeSpan.FromSeconds(65)); // окно лимита Steam ~1 минута
            }
            catch (HttpRequestException)
            {
                return false;
            }
        }
    }

    public void Save() =>
        File.WriteAllText(_cachePath, JsonSerializer.Serialize(_cache));

    /// <summary>«5,01 руб.», «$0.07», «0,07€», «1 234,56 ₸» → число.</summary>
    public static decimal? ParsePrice(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var c = new string(s.Where(ch => char.IsDigit(ch) || ch is ',' or '.').ToArray()).Trim('.', ',');
        if (c.Length == 0) return null;
        if (c.Contains(',') && c.Contains('.'))
            c = c.LastIndexOf(',') > c.LastIndexOf('.') ? c.Replace(".", "").Replace(',', '.') : c.Replace(",", "");
        else
            c = c.Replace(',', '.');
        return decimal.TryParse(c, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : null;
    }
}
