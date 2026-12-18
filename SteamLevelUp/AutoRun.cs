namespace SteamLevelUp;

/// <summary>
/// Вся цепочка «хочу уровень N»: проверенный план → одно подтверждение пользователя →
/// покупка карточек с учётом стакана → крафт → если цель не достигнута, пересчёт плана и докупка.
/// Всё — в пределах одного жёсткого лимита трат, подтверждённого в начале.
/// </summary>
public static class AutoRun
{
    private const int MaxCycles = 4;      // сколько раз пересчитывать план, если цель не достигнута
    private const int MaxBuyRounds = 3;   // сколько раз за цикл пробовать докупить недостающее

    private sealed class Item(CardInfo card, int qty)
    {
        public CardInfo Card { get; } = card;
        public int Qty { get; } = qty;
        public int Bought { get; set; }
        public int Missing => Qty - Bought;
    }

    public static async Task<int> RunAsync(
        Plan plan, AccountState acc, Config cfg, Buyer buyer, Wallet wallet,
        Dictionary<int, GameInfo> games, bool assumeYes, int? targetXp,
        Func<AccountState, Task<Plan>> planFor, Func<Task<AccountState>> reloadAccount, Action<string> log)
    {
        var cur = wallet.Currency;
        var m = (long c) => Report.Money(Buyer.FromCents(c), cur);
        if (plan.Steps.Count == 0) return 0;
        EnsureVerified(plan);

        var planCents = PlanCents(plan);
        var capCents = (long)Math.Ceiling(planCents * (1 + cfg.AutoOverpayPercent / 100.0));

        Console.WriteLine();
        if (planCents > 0)
        {
            if (wallet.BalanceCents < planCents)
                throw new InvalidOperationException($"На кошельке Steam {m(wallet.BalanceCents)}, а план стоит {m(planCents)}. Пополните кошелёк или уменьшите цель.");
            Console.WriteLine($"Будет куплено около {plan.Steps.Sum(s => s.ToBuy.Count)} карточек примерно на {m(planCents)}.");
            Console.WriteLine($"Жёсткий лимит трат на всю цель: {m(capCents)} (+{cfg.AutoOverpayPercent}% на изменение цен). Баланс кошелька: {m(wallet.BalanceCents)}.");
        }
        Console.WriteLine($"Значки будут скрафчены автоматически. Если цель не будет достигнута с первого раза, приложение само");
        Console.WriteLine($"пересчитает план и докупит недостающее в пределах того же лимита. Покупка и крафт необратимы.");

        if (!assumeYes)
        {
            Console.Write("Купить и скрафтить? [y/N]: ");
            var answer = Console.ReadLine()?.Trim().ToLowerInvariant();
            if (answer is not ("y" or "yes" or "д" or "да"))
            {
                Console.WriteLine("Отменено: ничего не куплено и не скрафчено.");
                return 0;
            }
        }

        var startBalance = wallet.BalanceCents;
        long spent = 0;          // фактически потрачено (по балансу кошелька после каждого цикла)
        var startLevel = acc.Level;
        var totalCrafted = 0;

        for (var cycle = 1; cycle <= MaxCycles; cycle++)
        {
            if (cycle > 1)
                log($"— Цикл {cycle}: докупаю недостающее для цели —");

            var items = plan.Steps
                .SelectMany(s => s.ToBuy)
                .GroupBy(c => c.Hash)
                .Select(g => new Item(g.First(), g.Count()))
                .ToList();

            if (items.Count > 0)
                spent += await BuyAllAsync(items, buyer, cur, capCents - spent, log, m);

            // Крафт того, что теперь собирается (только игры из плана).
            log("Обновляю инвентарь…");
            await Task.Delay(3000);
            acc = await reloadAccount();
            var planApps = plan.Steps.Select(s => s.Game.AppId).ToHashSet();
            var jobs = Crafter.FindCraftable(games, acc).Jobs.Where(j => planApps.Contains(j.Game.AppId)).ToList();
            if (jobs.Count > 0)
            {
                var (done, _) = await Crafter.CraftJobsAsync(jobs, acc.SteamId64, buyer.LoginSecureCookie, log);
                totalCrafted += done;
                acc = await reloadAccount();
            }

            // Точная сумма трат — по балансу кошелька.
            try
            {
                var w = await buyer.GetWalletAsync();
                spent = Math.Max(spent, startBalance - w.BalanceCents);
            }
            catch (InvalidOperationException) { /* оставляем оценку */ }

            if (targetXp is not int goalXp || acc.Xp >= goalXp)
                break;

            if (cycle == MaxCycles)
            {
                log("Цель не достигнута за несколько циклов: остановился, чтобы не гонять рынок по кругу.");
                break;
            }

            // Цель ещё не достигнута: пересчитываем план от нового состояния.
            log($"До цели не хватает {goalXp - acc.Xp} XP, пересчитываю план…");
            plan = await planFor(acc);
            if (plan.Steps.Count == 0) { log("Новый план пуст — докупать нечего."); break; }
            if (!plan.AllVerified) { log("Не удалось проверить все цены нового плана — останавливаюсь."); break; }
            var need = PlanCents(plan);
            if (spent + need > capCents)
            {
                log($"Докупка стоит ~{m(need)}, а до лимита осталось {m(capCents - spent)} — останавливаюсь. Запустите --auto ещё раз, чтобы подтвердить новую сумму.");
                break;
            }
        }

        Console.WriteLine();
        Console.WriteLine($"Готово: скрафчено {totalCrafted} уровней значков (+{totalCrafted * Xp.PerBadgeLevel} XP), " +
                          $"потрачено {m(spent)} из лимита {m(capCents)}. Уровень: {startLevel} → {acc.Level}.");
        var reached = targetXp is not int t || acc.Xp >= t;
        if (!reached)
            Console.WriteLine("Цель не достигнута полностью. Повторный запуск --auto пересчитает план от нового состояния.");
        return reached ? 0 : 4;
    }

    /// <summary>
    /// Покупает список: для каждой карточки смотрит стакан и ставит заявку по цене, при которой купится нужное количество.
    /// Что не купилось — до MaxBuyRounds повторов со свежим стаканом. Возвращает оценку потраченного (верхнюю границу).
    /// </summary>
    private static async Task<long> BuyAllAsync(List<Item> items, Buyer buyer, int cur, long budgetLeft, Action<string> log, Func<long, string> m)
    {
        long spent = 0;
        for (var round = 1; round <= MaxBuyRounds; round++)
        {
            var todo = items.Where(i => i.Missing > 0).ToList();
            if (todo.Count == 0) break;
            if (round > 1) log($"Докупаю {todo.Sum(i => i.Missing)} карточек (попытка {round})…");

            foreach (var it in todo)
            {
                var book = await buyer.GetSellBookAsync(it.Card.Hash);
                if (book == null || book.Count == 0)
                {
                    log($"  {it.Card.Hash}: не удалось получить лоты, пропускаю");
                    await Task.Delay(1000);
                    continue;
                }

                var (unit, avail, expected) = Buyer.PriceForQuantity(book, it.Missing);
                if (avail == 0) { log($"  {it.Card.Hash}: сейчас никто не продаёт"); continue; }

                // В лимит закладываем худший случай: все копии по цене заявки.
                var worst = unit * avail;
                if (spent + worst > budgetLeft)
                {
                    log($"  {it.Card.Hash}: {avail} шт. до {m(unit)} не помещаются в оставшийся лимит {m(budgetLeft - spent)}, пропускаю");
                    continue;
                }

                var r = await buyer.BuyAsync(it.Card.Hash, avail, unit, cur);
                it.Bought += r.Purchased;
                spent += r.Purchased == 0 ? 0 : Math.Min(r.SpentCents, unit * r.Purchased);
                var status = r.Error != null ? "ошибка: " + r.Error
                    : r.Purchased == 0 ? $"не успел: лоты по {m(unit)} уже купили"
                    : $"куплено {it.Bought} из {it.Qty}" + (r.Purchased > 1 ? $" (≈{m(expected)})" : "");
                log($"  {it.Card.Hash}: {status}");
                await Task.Delay(800);
            }
        }

        var missing = items.Sum(i => i.Missing);
        log($"Покупка: ≈{m(spent)}" + (missing > 0 ? $", не куплено карточек: {missing}." : ", всё куплено."));
        return spent;
    }

    private static long PlanCents(Plan plan) =>
        plan.Steps.Sum(s => s.ToBuy.Sum(c => Buyer.ToCents(s.Prices[c.Hash])));

    private static void EnsureVerified(Plan plan)
    {
        if (!plan.AllVerified)
            throw new InvalidOperationException(
                "Не все цены плана проверены на рынке Steam (сработал лимит запросов). Покупать по оценкам не буду — запустите ещё раз через пару минут.");
    }
}
