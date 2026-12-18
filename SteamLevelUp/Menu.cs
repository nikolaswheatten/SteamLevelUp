using System.Diagnostics;

namespace SteamLevelUp;

/// <summary>Интерактивное меню: открывается при запуске без параметров (например, из ярлыка).</summary>
public static class Menu
{
    public static async Task<int> RunAsync(Func<string[], Task<int>> run, Func<string> findConfig)
    {
        while (true)
        {
            if (!Console.IsOutputRedirected) Console.Clear();
            var session = SteamSession.Load();
            Console.WriteLine("══════════════════════════════════════════════════");
            Console.WriteLine("  SteamLevelUp — прокачка уровня Steam");
            Console.WriteLine("  Аккаунт: " + (session is { IsUsable: true } ? session.AccountName : "вход не выполнен (пункт 7)"));
            Console.WriteLine("══════════════════════════════════════════════════");
            Console.WriteLine();
            Console.WriteLine("  План (ничего не покупает):");
            Console.WriteLine("    1. План на следующий уровень");
            Console.WriteLine("    2. План на несколько уровней");
            Console.WriteLine("    3. План на сумму");
            Console.WriteLine();
            Console.WriteLine("  Купить и скрафтить (с подтверждением):");
            Console.WriteLine("    4. Следующий уровень");
            Console.WriteLine("    5. Несколько уровней");
            Console.WriteLine();
            Console.WriteLine("    6. Скрафтить значки из уже имеющихся карточек");
            Console.WriteLine();
            Console.WriteLine("    7. Войти в Steam по QR-коду");
            Console.WriteLine("    8. Выйти из аккаунта (удалить сессию)");
            Console.WriteLine("    9. Открыть последний план со ссылками");
            Console.WriteLine("    0. Закрыть");
            Console.WriteLine();
            Console.Write("Выберите пункт: ");

            var choice = Console.ReadLine()?.Trim();
            if (choice == null || choice == "0") return 0;

            string[]? args = choice switch
            {
                "1" => ["--levels", "1"],
                "2" => AskInt("На сколько уровней поднять? ") is int n ? ["--levels", n.ToString()] : null,
                "3" => AskText("Сколько готовы потратить (в валюте кошелька)? ") is string b ? ["--budget", b] : null,
                "4" => ["--auto"],
                "5" => AskInt("На сколько уровней поднять? ") is int k ? ["--auto", "--levels", k.ToString()] : null,
                "6" => ["--craft"],
                "7" => ["--login"],
                "8" => ["--logout"],
                "9" => OpenPlan(findConfig),
                _ => null,
            };
            if (args == null) continue;

            Console.WriteLine();
            await run(args);
            Console.WriteLine();
            Console.Write("Нажмите Enter, чтобы вернуться в меню…");
            Console.ReadLine();
        }
    }

    private static int? AskInt(string prompt)
    {
        var s = AskText(prompt);
        return int.TryParse(s, out var n) && n > 0 ? n : null;
    }

    private static string? AskText(string prompt)
    {
        Console.Write(prompt);
        var s = Console.ReadLine()?.Trim();
        return string.IsNullOrEmpty(s) ? null : s;
    }

    private static string[]? OpenPlan(Func<string> findConfig)
    {
        var cfg = Config.Load(findConfig());
        var path = Path.GetFullPath(Path.Combine(cfg.OutputDir, "plan.html"));
        if (!File.Exists(path))
        {
            Console.WriteLine("Плана ещё нет — сначала постройте его (пункты 1–3).");
            Thread.Sleep(2000);
            return null;
        }
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        return null;
    }
}
