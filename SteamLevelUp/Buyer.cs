using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SteamLevelUp;

public sealed record Wallet(int Currency, long BalanceCents, string Country);

public sealed record BuyResult(int Purchased, long SpentCents, string? Error);

/// <summary>
/// Покупка карточек на рынке Steam так же, как это делает страница мультипокупки:
/// createbuyorder → (подтверждение в мобильном приложении, если Steam попросит) → getbuyorderstatus →
/// через несколько секунд неисполненный остаток снимается cancelbuyorder.
/// Заявка с ценой не выше заданной: дороже, чем разрешено, купить нельзя.
/// </summary>
public sealed class Buyer
{
    private const string Market = "https://steamcommunity.com/market";
    private readonly string _cookie;
    private readonly string _sessionId = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
    private readonly Action<string> _log;

    public string LoginSecureCookie { get; }

    public Buyer(string loginSecureCookie, Action<string> log)
    {
        LoginSecureCookie = loginSecureCookie;
        _cookie = $"steamLoginSecure={loginSecureCookie}; sessionid={_sessionId}";
        _log = log;
    }

    public async Task<Wallet> GetWalletAsync()
    {
        // Старая страница мультипокупки (её же использует приложение для заявок) отдаёт g_rgWalletInfo.
        var html = await GetPageAsync(Market + "/multibuy?appid=753");
        var m = Regex.Match(html, @"g_rgWalletInfo\s*=\s*(\{.*?\});");
        if (m.Success)
        {
            using var doc = JsonDocument.Parse(m.Groups[1].Value);
            var w = doc.RootElement;
            if (!w.TryGetProperty("wallet_currency", out var cur))
                throw new InvalidOperationException("У аккаунта нет кошелька Steam: покупки на рынке недоступны.");
            return new Wallet(cur.GetInt32(), Num(w, "wallet_balance"),
                w.TryGetProperty("wallet_country", out var c) ? c.GetString() ?? "" : "");
        }

        // Запасной вариант: новая страница рынка хранит кошелёк в состоянии React Query (JSON внутри строки).
        html = await GetPageAsync(Market + "/");
        var bal = Regex.Match(html, @"\\""balance\\"":\\""(\d+)\\""");
        var code = Regex.Match(html, @"\\""currency_code\\"":(\d+)");
        if (bal.Success && code.Success)
            return new Wallet(int.Parse(code.Groups[1].Value), long.Parse(bal.Groups[1].Value), "");

        throw new InvalidOperationException("Не удалось прочитать кошелёк Steam: похоже, сессия устарела (--logout, затем --login).");
    }

    /// <summary>
    /// Стакан продаж карточки в валюте кошелька: (цена для покупателя в копейках/центах, сколько штук по ней).
    /// Тот же запрос, что использует новая страница рынка Steam. null — если Steam не ответил.
    /// </summary>
    public async Task<List<(long Price, int Count)>?> GetSellBookAsync(string hash)
    {
        var qp = Uri.EscapeDataString(JsonSerializer.Serialize(new object[] { 753, hash }));
        var json = await GetAsync($"{Market}/orderbook?q=Load&qp={qp}");
        if (json is not { } root || !root.TryGetProperty("data", out var outer)) return null;
        if (!outer.TryGetProperty("success", out var ok) || ok.ValueKind != JsonValueKind.True) return null;
        if (!outer.TryGetProperty("data", out var d) || !d.TryGetProperty("rgCompactSellOrders", out var arr)) return null;

        var flat = arr.EnumerateArray().Select(x => x.GetInt64()).ToList();
        var book = new List<(long, int)>();
        for (var i = 0; i + 1 < flat.Count; i += 2)
            book.Add((flat[i], (int)flat[i + 1]));
        return book;
    }

    /// <summary>
    /// По стакану: цена заявки, при которой купится qty штук, и сколько это стоит на самом деле
    /// (каждая копия — по цене своего лота). Если продают меньше qty — берём сколько есть.
    /// </summary>
    public static (long UnitCents, int Qty, long ExpectedCents) PriceForQuantity(List<(long Price, int Count)> book, int qty)
    {
        long unit = 0, expected = 0;
        var got = 0;
        foreach (var (price, count) in book.OrderBy(b => b.Price))
        {
            if (got >= qty) break;
            var take = Math.Min(count, qty - got);
            got += take;
            expected += price * take;
            unit = price;
        }
        return (unit, got, expected);
    }

    private async Task<string> GetPageAsync(string url)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Cookie", _cookie);
        using var resp = await Http.Client.SendAsync(req);
        return await resp.Content.ReadAsStringAsync();
    }

    /// <summary>Купить qty штук карточки по цене не выше maxUnitCents за штуку (цена для покупателя, с комиссией).</summary>
    public async Task<BuyResult> BuyAsync(string hash, int qty, long maxUnitCents, int currency)
    {
        var form = new Dictionary<string, string>
        {
            ["sessionid"] = _sessionId,
            ["currency"] = currency.ToString(),
            ["appid"] = "753",
            ["market_hash_name"] = hash,
            ["price_total"] = (maxUnitCents * qty).ToString(),
            ["quantity"] = qty.ToString(),
            ["first_name"] = "", ["last_name"] = "",
            ["billing_address"] = "", ["billing_address_two"] = "", ["billing_country"] = "",
            ["billing_city"] = "", ["billing_state"] = "", ["billing_postal_code"] = "",
            ["save_my_address"] = "0",
            ["confirmation"] = "0",
        };

        string? orderId = null;
        var announced = false;
        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (orderId == null)
        {
            var (status, json) = await PostAsync(Market + "/createbuyorder/", form);
            if (json == null) return new(0, 0, $"Steam ответил HTTP {(int)status} без данных");
            var root = json.Value;

            if (Num(root, "success") == 1 && root.TryGetProperty("buy_orderid", out var id))
            {
                orderId = id.ToString().Trim('"');
                break;
            }
            if (root.TryGetProperty("need_confirmation", out var nc) && nc.ValueKind == JsonValueKind.True)
            {
                // Steam просит подтвердить заявку в мобильном приложении; повторяем запрос с номером подтверждения.
                if (!announced)
                {
                    _log("Steam просит подтвердить покупку: откройте мобильное приложение Steam → «Подтверждения».");
                    announced = true;
                }
                if (DateTime.UtcNow > deadline) return new(0, 0, "покупку не подтвердили в мобильном приложении за 2 минуты");
                form["confirmation"] = root.GetProperty("confirmation").GetProperty("confirmation_id").ToString().Trim('"');
                await Task.Delay(2000);
                continue;
            }
            var msg = root.TryGetProperty("message", out var mm) ? mm.GetString() : null;
            return new(0, 0, msg ?? $"Steam отказал (success={Num(root, "success")})");
        }

        // Ждём исполнения, потом снимаем остаток заявки (как страница мультипокупки).
        var pollUntil = DateTime.UtcNow.AddSeconds(8);
        var cancelled = false;
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(1000);
            var st = await GetAsync($"{Market}/getbuyorderstatus/?sessionid={_sessionId}&buy_orderid={orderId}");
            if (st is { } s && Num(s, "success") == 1)
            {
                var remaining = (int)Num(s, "quantity_remaining");
                var active = s.TryGetProperty("active", out var a) && (a.ValueKind == JsonValueKind.True || (a.ValueKind == JsonValueKind.Number && a.GetInt32() != 0));
                var bought = qty - remaining;
                if (remaining == 0 || !active)
                    return new(bought, SpentFrom(s, bought, maxUnitCents), null);
            }
            if (!cancelled && DateTime.UtcNow > pollUntil)
            {
                var (_, c) = await PostAsync(Market + "/cancelbuyorder/",
                    new Dictionary<string, string> { ["sessionid"] = _sessionId, ["buy_orderid"] = orderId });
                cancelled = c is { } cj && Num(cj, "success") != 40; // 40 — «занят», пробуем снова
            }
        }
        return new(0, 0, $"не удалось узнать статус заявки {orderId}: проверьте её на странице рынка");
    }

    /// <summary>Фактически потраченное: Steam отдаёт список покупок с ценами; если его нет — считаем по верхней цене.</summary>
    private static long SpentFrom(JsonElement s, int bought, long maxUnitCents)
    {
        if (s.TryGetProperty("purchases", out var p) && p.ValueKind == JsonValueKind.Array && p.GetArrayLength() > 0)
        {
            long sum = 0;
            foreach (var x in p.EnumerateArray())
                sum += Num(x, "price_total") is var t and > 0 ? t : Num(x, "price_subtotal") + Num(x, "price_fee");
            if (sum > 0) return sum;
        }
        return bought * maxUnitCents;
    }

    private async Task<(HttpStatusCode, JsonElement?)> PostAsync(string url, Dictionary<string, string> form)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(form) };
        req.Headers.TryAddWithoutValidation("Cookie", _cookie);
        req.Headers.Referrer = new Uri(Market + "/multibuy?appid=753");
        req.Headers.TryAddWithoutValidation("Origin", "https://steamcommunity.com");
        using var resp = await Http.Client.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        return (resp.StatusCode, TryJson(body));
    }

    private async Task<JsonElement?> GetAsync(string url)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Cookie", _cookie);
        req.Headers.Referrer = new Uri(Market + "/multibuy?appid=753");
        using var resp = await Http.Client.SendAsync(req);
        return TryJson(await resp.Content.ReadAsStringAsync());
    }

    private static JsonElement? TryJson(string body)
    {
        try { return JsonDocument.Parse(body).RootElement.Clone(); }
        catch (JsonException) { return null; }
    }

    private static long Num(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return 0;
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.GetInt64(),
            JsonValueKind.String => long.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0,
            JsonValueKind.True => 1,
            _ => 0,
        };
    }

    public static long ToCents(decimal price) => (long)Math.Round(price * 100m, MidpointRounding.AwayFromZero);
    public static decimal FromCents(long cents) => cents / 100m;
}
