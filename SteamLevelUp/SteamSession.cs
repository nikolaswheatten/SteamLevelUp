using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QRCoder;
using SteamKit2;
using SteamKit2.Authentication;

namespace SteamLevelUp;

/// <summary>
/// Сессия Steam, полученная входом по QR-коду из мобильного приложения Steam.
/// Пароль приложение не видит. Хранится в %LOCALAPPDATA%\SteamLevelUp\session.bin,
/// зашифрованная Windows DPAPI: расшифровать её может только текущий пользователь Windows.
/// </summary>
public sealed class SteamSession
{
    public string SteamId64 { get; set; } = "";
    public string AccountName { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public string AccessToken { get; set; } = "";

    /// <summary>Значение cookie steamLoginSecure для steamcommunity.com.</summary>
    public string LoginSecureCookie => SteamId64 + "%7C%7C" + AccessToken;

    private static readonly string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SteamLevelUp");
    private static readonly string FilePath = Path.Combine(Dir, "session.bin");
    private static readonly byte[] Entropy = "SteamLevelUp.session.v1"u8.ToArray();

    public static bool Exists => File.Exists(FilePath);

    /// <summary>Сессию ещё можно использовать (refresh-токен не истёк).</summary>
    public bool IsUsable => JwtExpires(RefreshToken) > DateTimeOffset.UtcNow.AddMinutes(10);

    public static SteamSession? Load()
    {
        if (!File.Exists(FilePath)) return null;
        try
        {
            var json = ProtectedData.Unprotect(File.ReadAllBytes(FilePath), Entropy, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<SteamSession>(json);
        }
        catch (CryptographicException)
        {
            return null; // файл от другого пользователя Windows или повреждён
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        var json = JsonSerializer.SerializeToUtf8Bytes(this);
        File.WriteAllBytes(FilePath, ProtectedData.Protect(json, Entropy, DataProtectionScope.CurrentUser));
    }

    public static bool Delete()
    {
        if (!File.Exists(FilePath)) return false;
        File.Delete(FilePath);
        return true;
    }

    /// <summary>Вход по QR-коду: показываем код в консоли и ждём подтверждения в мобильном приложении Steam.</summary>
    public static async Task<SteamSession> LoginWithQrAsync(Action<string> log)
    {
        Console.WriteLine();
        Console.WriteLine("Откройте мобильное приложение Steam → вкладка «Steam Guard» (щит) → «Сканировать QR-код»");
        Console.WriteLine("и подтвердите вход. Пароль вводить не нужно. Код сам обновляется, ждём до 5 минут.");
        var qr = new QrView();

        // Steam меняет QR-код каждые ~20 с, а сама сессия входа живёт пару минут и потом
        // обрывается ошибкой. Поэтому при обрыве тихо начинаем новую сессию, пока не выйдет общее время.
        var deadline = DateTime.UtcNow.AddMinutes(5);
        AuthPollResult? result = null;
        while (result == null)
        {
            if (DateTime.UtcNow >= deadline)
                throw new InvalidOperationException("QR-код не подтвердили за 5 минут. Запустите --login ещё раз.");

            await using var conn = await CmConnection.OpenAsync();
            var auth = await conn.Client.Authentication.BeginAuthSessionViaQRAsync(new AuthSessionDetails
            {
                DeviceFriendlyName = "SteamLevelUp (" + Environment.MachineName + ")",
                PlatformType = SteamKit2.Internal.EAuthTokenPlatformType.k_EAuthTokenPlatformType_SteamClient,
                IsPersistentSession = true,
            });
            qr.Draw(auth.ChallengeURL);
            auth.ChallengeURLChanged = () => qr.Draw(auth.ChallengeURL);

            using var cts = new CancellationTokenSource(deadline - DateTime.UtcNow);
            try
            {
                result = await auth.PollingWaitForResultAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                // время вышло — сообщение выдаст проверка в начале цикла
            }
            catch (AuthenticationException e) when (e.Result is EResult.AccessDenied)
            {
                throw new InvalidOperationException("Вход отклонён в мобильном приложении Steam.");
            }
            catch (Exception e) when (e is AsyncJobFailedException or AuthenticationException or TaskCanceledException)
            {
                // сессия входа истекла или соединение оборвалось — начнём новую
            }
        }
        qr.Done();

        var session = new SteamSession
        {
            SteamId64 = SteamIdFromJwt(result.RefreshToken),
            AccountName = result.AccountName,
            RefreshToken = result.RefreshToken,
            AccessToken = result.AccessToken,
        };
        session.Save();
        return session;
    }

    /// <summary>Access-токен живёт около суток; при необходимости получаем новый по refresh-токену.</summary>
    public async Task EnsureFreshAsync(Action<string> log)
    {
        if (JwtExpires(AccessToken) > DateTimeOffset.UtcNow.AddMinutes(10)) return;

        if (JwtExpires(RefreshToken) <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException("Сессия Steam истекла. Войдите заново: --login");

        log("Обновляю токен доступа Steam…");
        await using var conn = await CmConnection.OpenAsync();
        AccessTokenGenerateResult r;
        try
        {
            r = await conn.Client.Authentication.GenerateAccessTokenForAppAsync(
                new SteamID(ulong.Parse(SteamId64)), RefreshToken, allowRenewal: true);
        }
        catch (AuthenticationException e)
        {
            throw new InvalidOperationException($"Steam отклонил сохранённую сессию ({e.Result}). Войдите заново: --login");
        }

        AccessToken = r.AccessToken;
        if (!string.IsNullOrEmpty(r.RefreshToken)) RefreshToken = r.RefreshToken;
        Save();
    }

    /// <summary>Рисует QR-код и при обновлении перерисовывает его на том же месте консоли.</summary>
    private sealed class QrView
    {
        private readonly object _lock = new();
        private int _top = -1;
        private int _height;

        public void Draw(string url)
        {
            using var gen = new QRCodeGenerator();
            using var data = gen.CreateQrCode(url, QRCodeGenerator.ECCLevel.L);
            // Тёмные модули рисуются символами, поэтому на тёмном фоне консоли нужна инверсия.
            var lines = new AsciiQRCode(data)
                .GetGraphicSmall(drawQuietZones: true, invert: true, endOfLine: "\n")
                .TrimEnd('\n').Split('\n');

            lock (_lock)
            {
                if (_top >= 0 && !Console.IsOutputRedirected)
                {
                    try
                    {
                        Console.SetCursorPosition(0, _top);
                        // Затираем старый код (новый может быть другого размера).
                        var blank = new string(' ', Math.Max(1, Console.BufferWidth - 1));
                        for (var i = 0; i < _height; i++) Console.WriteLine(blank);
                        Console.SetCursorPosition(0, _top);
                    }
                    catch (IOException) { _top = -1; }
                    catch (ArgumentOutOfRangeException) { _top = -1; }
                }
                if (_top < 0 && !Console.IsOutputRedirected) _top = Console.CursorTop;

                foreach (var l in lines) Console.WriteLine(l);
                _height = Math.Max(_height, lines.Length);
                Console.WriteLine($"(обновлён {DateTime.Now:HH:mm:ss})");
                _height = Math.Max(_height, lines.Length + 1);
            }
        }

        public void Done()
        {
            lock (_lock) { _top = -1; }
            Console.WriteLine();
        }
    }

    private static JsonElement JwtPayload(string jwt)
    {
        var parts = jwt.Split('.');
        if (parts.Length < 2) throw new InvalidOperationException("Неверный формат токена Steam.");
        var b64 = parts[1].Replace('-', '+').Replace('_', '/');
        b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
        return JsonDocument.Parse(Convert.FromBase64String(b64)).RootElement.Clone();
    }

    private static string SteamIdFromJwt(string jwt) => JwtPayload(jwt).GetProperty("sub").GetString()!;

    private static DateTimeOffset JwtExpires(string jwt)
    {
        if (string.IsNullOrEmpty(jwt)) return DateTimeOffset.MinValue;
        try { return DateTimeOffset.FromUnixTimeSeconds(JwtPayload(jwt).GetProperty("exp").GetInt64()); }
        catch { return DateTimeOffset.MinValue; }
    }

    /// <summary>Анонимное соединение с сервером Steam (CM) без входа в аккаунт: не выбивает запущенные игры.</summary>
    private sealed class CmConnection : IAsyncDisposable
    {
        public SteamClient Client { get; } = new();
        private readonly CallbackManager _manager;
        private readonly CancellationTokenSource _cts = new();
        private Task? _pump;

        private CmConnection() => _manager = new CallbackManager(Client);

        public static async Task<CmConnection> OpenAsync()
        {
            var c = new CmConnection();
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            c._manager.Subscribe<SteamClient.ConnectedCallback>(_ => connected.TrySetResult());
            c._manager.Subscribe<SteamClient.DisconnectedCallback>(_ =>
                connected.TrySetException(new InvalidOperationException("Не удалось подключиться к серверам Steam.")));

            c.Client.Connect();
            c._pump = Task.Run(async () =>
            {
                while (!c._cts.IsCancellationRequested)
                {
                    try { await c._manager.RunWaitCallbackAsync(c._cts.Token); }
                    catch (OperationCanceledException) { break; }
                }
            });

            var done = await Task.WhenAny(connected.Task, Task.Delay(TimeSpan.FromSeconds(30)));
            if (done != connected.Task)
            {
                await c.DisposeAsync();
                throw new InvalidOperationException("Серверы Steam не ответили за 30 секунд.");
            }
            await connected.Task;
            return c;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Disconnect();
            _cts.Cancel();
            if (_pump != null) await _pump;
            _cts.Dispose();
        }
    }
}
