using System.Net;

namespace SteamLevelUp;

public sealed class RateLimitedException(string url) : Exception($"Steam ограничил частоту запросов (429): {url}");

public static class Http
{
    public static readonly HttpClient Client = Create();

    private static HttpClient Create()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false,
        };
        var c = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) SteamLevelUp/0.1");
        c.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
        return c;
    }

    public static async Task<string> GetStringAsync(string url, IDictionary<string, string>? headers = null, int attempts = 3)
    {
        for (var i = 1; ; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (headers != null)
                foreach (var (k, v) in headers)
                    req.Headers.TryAddWithoutValidation(k, v);
            try
            {
                using var resp = await Client.SendAsync(req);
                if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                    throw new RateLimitedException(url);
                resp.EnsureSuccessStatusCode();
                return await resp.Content.ReadAsStringAsync();
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && i < attempts)
            {
                await Task.Delay(TimeSpan.FromSeconds(3 * i));
            }
        }
    }

    public static async Task<byte[]> GetBytesAsync(string url)
    {
        using var resp = await Client.GetAsync(url);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsByteArrayAsync();
    }
}
