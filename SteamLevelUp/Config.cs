using System.Text.Json;

namespace SteamLevelUp;

public sealed class Config
{
    /// <summary>Ключ Steam Web API (https://steamcommunity.com/dev/apikey).</summary>
    public string SteamApiKey { get; set; } = "";

    /// <summary>SteamID64 или имя из ссылки на профиль (steamcommunity.com/id/&lt;имя&gt;).</summary>
    public string SteamId { get; set; } = "";

    /// <summary>Cookie steamLoginSecure: нужна, только если инвентарь закрыт.</summary>
    public string SteamLoginSecure { get; set; } = "";

    /// <summary>Код валюты Steam: 1 USD, 3 EUR, 5 RUB, 18 UAH, 37 KZT.</summary>
    public int Currency { get; set; } = 5;

    /// <summary>Сколько запросов цен к самому Steam можно сделать за один запуск.</summary>
    public int MaxVerifyRequests { get; set; } = 150;

    /// <summary>Пауза между запросами к рынку Steam, мс. Меньше ~3 с — быстро ловится 429.</summary>
    public int RequestDelayMs { get; set; } = 3500;

    /// <summary>Сколько часов считать проверенную цену карточки свежей.</summary>
    public double PriceCacheHours { get; set; } = 6;

    /// <summary>
    /// Автопокупка: на сколько процентов можно превысить сумму плана, если цены успели вырасти.
    /// Это жёсткий лимит: дороже приложение не купит.
    /// </summary>
    public double AutoOverpayPercent { get; set; } = 10;

    public string CacheDir { get; set; } = "cache";
    public string OutputDir { get; set; } = "out";

    public static Config Load(string path)
    {
        var cfg = new Config();
        if (File.Exists(path))
        {
            var json = File.ReadAllText(path);
            cfg = JsonSerializer.Deserialize<Config>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            }) ?? new Config();
        }

        // Секреты можно держать в переменных окружения, а не в файле.
        cfg.SteamApiKey = Env("STEAM_API_KEY") ?? cfg.SteamApiKey;
        cfg.SteamId = Env("STEAM_ID") ?? cfg.SteamId;
        cfg.SteamLoginSecure = Env("STEAM_LOGIN_SECURE") ?? cfg.SteamLoginSecure;
        return cfg;
    }

    private static string? Env(string name)
    {
        var v = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    }
}
