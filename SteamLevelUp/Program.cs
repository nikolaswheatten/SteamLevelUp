using System.Globalization;
using System.Text;
using SteamLevelUp;

Console.OutputEncoding = Encoding.UTF8;
Console.InputEncoding = Encoding.UTF8;

// Без параметров (например, из ярлыка) — интерактивное меню.
if (args.Length == 0)
    return await Menu.RunAsync(RunCommand, FindConfig);
return await RunCommand(args);

async Task<int> RunCommand(string[] cmdArgs)
{
var opts = Options.Parse(cmdArgs);
if (opts == null)
{
    Options.PrintHelp();
    return 1;
}

try
{
    if (opts.Logout)
    {
        Console.WriteLine(SteamSession.Delete()
            ? "Сохранённая сессия Steam удалена. Отозвать её на стороне Steam: Steam Guard → «Удалить все другие устройства»."
            : "Сохранённой сессии нет.");
        return 0;
    }

    var configPath = opts.ConfigPath ?? FindConfig();
    var cfg = Config.Load(configPath);
    if (opts.Currency is int cur) cfg.Currency = cur;
    if (opts.NoVerify) cfg.MaxVerifyRequests = 0;

    // 1. Аккаунт
    AccountState acc;
    var webCookie = "";
    if (opts.NoAccount)
    {
        acc = AccountState.Empty(opts.StartLevel);
        Log($"Без аккаунта: считаю от уровня {acc.Level}, без значков и карточек.");
    }
    else
    {
        var session = SteamSession.Load();
        if (opts.Login)
        {
            if (session is { IsUsable: true })
                Log($"Вход уже выполнен: {session.AccountName}. QR не нужен; чтобы войти в другой аккаунт, сначала --logout.");
            else
            {
                session = await SteamSession.LoginWithQrAsync(Log);
                Log($"Вход выполнен: {session.AccountName}. Сессия сохранена, дальше запускайте без --login.");
            }
        }

        if (session != null)
            await session.EnsureFreshAsync(Log);
        else if (string.IsNullOrWhiteSpace(cfg.SteamApiKey) || string.IsNullOrWhiteSpace(cfg.SteamId))
            throw new InvalidOperationException(
                "Нет входа в Steam. Войдите по QR-коду: SteamLevelUp --login " +
                $"(или укажите SteamApiKey и SteamId в {configPath}, или запустите с --no-account).");

        if (opts.Login && !opts.HasGoal && !opts.Craft) return 0;

        Log("Загружаю значки и инвентарь…");
        acc = await SteamAccount.LoadAsync(cfg, session);
        webCookie = session?.LoginSecureCookie ?? cfg.SteamLoginSecure;
    }

    // Крафт значков из уже имеющихся карточек
    if (opts.Craft)
    {
        if (string.IsNullOrWhiteSpace(webCookie))
            throw new InvalidOperationException("Для крафта нужен вход в Steam: SteamLevelUp --login");
        var catalog = await Catalog.LoadAsync(cfg.CacheDir, Log);
        return await Crafter.RunAsync(catalog, acc, webCookie, opts.Yes, Log);
    }

    // Автопокупка: цены и заявки — в валюте кошелька, цены перепроверяются свежими.
    Buyer? buyer = null;
    Wallet? wallet = null;
    if (opts.Auto)
    {
        if (string.IsNullOrWhiteSpace(webCookie))
            throw new InvalidOperationException("Для покупки нужен вход в Steam: SteamLevelUp --login");
        buyer = new Buyer(webCookie, Log);
        wallet = await buyer.GetWalletAsync();
        if (cfg.Currency != wallet.Currency)
            Log($"Валюта кошелька Steam — код {wallet.Currency}, считаю цены в ней.");
        cfg.Currency = wallet.Currency;
        cfg.PriceCacheHours = Math.Min(cfg.PriceCacheHours, 0.25); // для покупки — цены не старше 15 минут
        if (cfg.MaxVerifyRequests <= 0) cfg.MaxVerifyRequests = 150;
        Log($"Кошелёк: {Report.Money(Buyer.FromCents(wallet.BalanceCents), wallet.Currency)}.");
    }

    // 2. Цель
    var target = opts.TargetLevel ?? (opts.Levels is int n ? acc.Level + n : 0);
    Goal goal;
    if (opts.Budget is decimal budget)
        goal = new Goal(GoalKind.Budget, Budget: budget);
    else
    {
        if (target <= acc.Level)
            throw new InvalidOperationException($"Цель (уровень {target}) не выше текущего уровня {acc.Level}.");
        var xpNeeded = Xp.TotalXpForLevel(target) - acc.Xp;
        goal = new Goal(GoalKind.Levels, BadgeLevels: (xpNeeded + Xp.PerBadgeLevel - 1) / Xp.PerBadgeLevel);
    }

    // 3. Каталог цен
    var games = await Catalog.LoadAsync(cfg.CacheDir, Log);
    var catalogTime = Catalog.CatalogTime(cfg.CacheDir);
    Log($"Каталог: {games.Count} игр, полных наборов {games.Values.Count(g => g.IsComplete)}, цены от {catalogTime.ToLocalTime():dd.MM HH:mm}.");

    // 4. План + перепроверка цен карточек из плана на рынке Steam
    var market = new MarketPrices(cfg);

    async Task<Plan> BuildVerifiedPlan(AccountState state, Goal g)
    {
        var planner = new Planner(games, state, market, cfg.Currency);
        var p = planner.Build(g);
        try
        {
            while (cfg.MaxVerifyRequests > 0)
            {
                var unverified = p.Steps
                    .SelectMany(s => s.ToBuy)
                    .Select(c => c.Hash)
                    .Distinct()
                    .Where(h => !market.TryGet(h, out _))
                    .ToList();
                if (unverified.Count == 0 || !market.CanRequest) break;

                Log($"Проверяю цены на рынке Steam: {unverified.Count} карточек в плане без проверки " +
                    $"(запросов использовано {market.RequestsMade}/{cfg.MaxVerifyRequests})…");
                foreach (var h in unverified.Take(15))
                    if (!await market.FetchAsync(h)) break;

                p = planner.Build(g);
            }
        }
        finally
        {
            market.Save();
        }
        return p;
    }

    var plan = await BuildVerifiedPlan(acc, goal);
    if (market.RateLimited)
        Log("Steam временно ограничил запросы цен: часть цен осталась оценочной. Повторный запуск продолжит с кеша.");

    // 5. Отчёт
    Report.PrintConsole(plan, acc, goal.Kind == GoalKind.Levels ? target : 0, cfg.Currency);

    Directory.CreateDirectory(cfg.OutputDir);
    var md = Path.Combine(cfg.OutputDir, "plan.md");
    var csv = Path.Combine(cfg.OutputDir, "plan.csv");
    Report.WriteMarkdown(md, plan, acc, cfg.Currency, catalogTime);
    Report.WriteCsv(csv, plan, cfg.Currency);
    var html = Path.Combine(cfg.OutputDir, "plan.html");
    Report.WriteHtml(html, plan, acc, cfg.Currency, catalogTime);
    Console.WriteLine();
    Console.WriteLine($"Ссылки на покупку и крафт: {Path.GetFullPath(html)} (или {Path.GetFileName(md)})");
    Console.WriteLine($"Список карточек: {Path.GetFullPath(csv)}");

    if (opts.Auto)
    {
        var session = SteamSession.Load();
        int? targetXp = goal.Kind == GoalKind.Levels ? Xp.TotalXpForLevel(target) : null;
        return await AutoRun.RunAsync(plan, acc, cfg, buyer!, wallet!, games, opts.Yes, targetXp,
            state => BuildVerifiedPlan(state, new Goal(GoalKind.Levels,
                BadgeLevels: Math.Max(0, (targetXp!.Value - state.Xp + Xp.PerBadgeLevel - 1) / Xp.PerBadgeLevel))),
            () => SteamAccount.LoadAsync(cfg, session), Log);
    }
    return 0;
}
catch (InvalidOperationException e)
{
    Console.Error.WriteLine("Ошибка: " + e.Message);
    return 2;
}
catch (Exception e)
{
    var log = Path.Combine(Path.GetTempPath(), "SteamLevelUp-error.txt");
    File.WriteAllText(log, e.ToString());
    Console.Error.WriteLine($"Непредвиденная ошибка: {e.GetType().Name}: {e.Message}");
    Console.Error.WriteLine($"Подробности сохранены в {log}");
    return 3;
}
}

static void Log(string s) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {s}");

static string FindConfig()
{
    var local = Path.Combine(Directory.GetCurrentDirectory(), "config.json");
    return File.Exists(local) ? local : Path.Combine(AppContext.BaseDirectory, "config.json");
}

sealed class Options
{
    public int? TargetLevel;
    public int? Levels;
    public decimal? Budget;
    public bool NoAccount;
    public int StartLevel;
    public bool NoVerify;
    public int? Currency;
    public string? ConfigPath;
    public bool Login;
    public bool Logout;
    public bool Craft;
    public bool Auto;
    public bool Yes;
    public bool HasGoal => TargetLevel != null || Levels != null || Budget != null;

    public static Options? Parse(string[] args)
    {
        try { return ParseCore(args); }
        catch (Exception e) when (e is FormatException or ArgumentException or OverflowException)
        {
            Console.Error.WriteLine($"Неверное значение параметра: {e.Message}");
            return null;
        }
    }

    private static Options? ParseCore(string[] args)
    {
        var o = new Options();
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException(args[i]);
            switch (args[i])
            {
                case "--target" or "-t": o.TargetLevel = int.Parse(Next()); break;
                case "--levels" or "-l": o.Levels = int.Parse(Next()); break;
                case "--budget" or "-b": o.Budget = decimal.Parse(Next().Replace(',', '.'), CultureInfo.InvariantCulture); break;
                case "--no-account": o.NoAccount = true; break;
                case "--level": o.StartLevel = int.Parse(Next()); break;
                case "--no-verify": o.NoVerify = true; break;
                case "--currency": o.Currency = int.Parse(Next()); break;
                case "--config" or "-c": o.ConfigPath = Next(); break;
                case "--login": o.Login = true; break;
                case "--logout": o.Logout = true; break;
                case "--craft": o.Craft = true; break;
                case "--auto": o.Auto = true; break;
                case "--yes" or "-y": o.Yes = true; break;
                case "--help" or "-h" or "/?": return null;
                default: Console.Error.WriteLine($"Неизвестный параметр: {args[i]}"); return null;
            }
        }
        var goals = (o.TargetLevel != null ? 1 : 0) + (o.Levels != null ? 1 : 0) + (o.Budget != null ? 1 : 0);
        if (o.Logout) return o;
        if ((o.Login || o.Craft || o.Auto) && o.NoAccount) return null;
        if (o.Craft) return goals == 0 && !o.Auto ? o : null;
        if (o.Auto && goals == 0) { o.Levels = 1; return o; } // «хочу следующий уровень»
        return goals == 1 || (o.Login && goals == 0) ? o : null;
    }

    public static void PrintHelp() => Console.WriteLine("""
        SteamLevelUp — самый дешёвый способ поднять уровень Steam крафтом значков.

        Цель (ровно одна):
          --target, -t <уровень>   дойти до уровня
          --levels, -l <N>         поднять на N уровней
          --budget, -b <сумма>     сколько можно потратить (в валюте из конфига)

        Вход:
          --login                  войти по QR-коду из мобильного приложения Steam (сессия сохраняется)
          --logout                 удалить сохранённую сессию

        Крафт:
          --craft                  скрафтить все значки, для которых в инвентаре уже есть полные наборы
          --auto [цель]            купить карточки по плану и скрафтить значки (без цели — следующий уровень)
          --yes, -y                не спрашивать подтверждение перед крафтом и покупкой

        Прочее:
          --config, -c <файл>      путь к config.json (по умолчанию из текущей папки)
          --currency <код>         валюта Steam: 1 USD, 3 EUR, 5 RUB, 18 UAH, 37 KZT
          --no-verify              не проверять цены на рынке Steam, только оценка по каталогу
          --no-account [--level N] не читать аккаунт: считать с уровня N без значков и карточек

        Примеры:
          SteamLevelUp --login
          SteamLevelUp --craft
          SteamLevelUp --auto
          SteamLevelUp --auto --levels 3
          SteamLevelUp --levels 5
          SteamLevelUp --target 50
          SteamLevelUp --budget 1000
          SteamLevelUp --no-account --level 10 --levels 10
        """);
}
