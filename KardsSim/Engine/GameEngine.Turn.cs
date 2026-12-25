using KardsSim.Core;

namespace KardsSim.Engine;

public sealed partial class GameEngine
{
    /// <summary>
    /// 开始一回合：刷新克redit 槽、抽牌、重置本回合标记、触发 OnStartofTurn。
    /// 槽位规则（已从 BP_Logic 核实）：每回合 +1，上限 12；克redit 每回合重置为槽位数。
    /// </summary>
    private void BeginTurn()
    {
        var p = S.Player(S.Current);
        if (p.KreditSlots < Rules.MaxKredits && (Host?.TurnAllowed("CanSideGainKreditSlots", p.Side) ?? true))
            p.KreditSlots++;
        S.Left.StartHq = S.Left.Hq;
        S.Right.StartHq = S.Right.Hq;
        Host?.SnapshotTurn(p.Side);
        foreach (var u in S.AllOnBoard()) u.UsedOnce = u.DefendedThisTurn = false;
        p.Kredits = p.KreditSlots;
        p.KreditsSpentThisTurn = 0;

        foreach (var u in S.UnitsOnBoard(S.Current))
        {
            u.ResetOperationsForTurn();
            u.SummonedThisTurn = false;
        }

        S.Log.Line($"--- turn {S.Turn} ({S.Current}) kredits={p.Kredits}/{p.KreditSlots} ---");

        // BP_Logic.StartTurnBySide 0x03E9..0x0532. 动员选项排队时常规抽牌已完成。
        if (Host != null) Host.CardEvent("ExecuteBeforeStartOfTurnEvents");
        else Fire(Trigger.OnBeforeStartOfTurn);
        if (S.Done) return;
        if (Host?.TurnAllowed("CanSideDrawCards", p.Side) ?? (S.ClientTurn != 1))
            DrawTo(p, 1, startOfTurn: true);
        if (S.Done) return;
        if (Host != null)
        {
            if (S.UnitsOnBoard(p.Side).Any(c => !c.Suppressed && c.Has(Kw.Mobilize)))
                Host.LogicEvent("GiveMobilizeBonus");
            if (!S.Done) Host.CardEvent("ExecuteStartOfTurnEvents", Kismet.Val.Of(S.ClientTurn));
            Host.AdvanceRestrictions();
        }
        else Fire(Trigger.OnStartofTurn, null, e => e.SetInt("turnnumber", S.ClientTurn));
    }

    /// <summary>结束当前方回合并交给对手；连续两方都结束则回合数 +1。</summary>
    private void EndTurn()
    {
        var p = S.Player(S.Current);
        if (Host != null) Host.CardEvent("ExecuteEndOfTurnEvents");
        else Fire(Trigger.OnEndOfTurn, null, e => e.SetInt("turnnumber", S.ClientTurn));
        if (S.Done) return;
        Host?.DecrementPins();
        EndEffects(p);
        Host?.ClearTurn();
        p.PlayedSunny = p.OrdersBlocked = false;
        p.PlayedWeather = null;
        p.LossesSinceEnd = 0;
        foreach (var u in S.AllCards())
        {
            u.FreeOperation = false;
            u.WeatherAttack = u.WeatherDiscount = 0;
        }
        // 回合结束清除临时状态
        foreach (var u in S.UnitsOnBoard(S.Current))
        {
            if (u.PinnedTurns == 0) u.Pinned = false;
        }
        // 还要清理来自本地原语和已离场来源的临时攻击加成。
        ExpireTempBuffs();

        if (S.Current == Side.Right) S.Turn++;
        S.Current = GameState.Foe(S.Current);
        if (S.Done) return;
        BeginTurn();
    }

    public void ExpireTempBuffs() => Host?.CardEvent("RemoveBuffsEndOfTurn");
    /// <summary>
    /// 抽 n 张牌。牌库空时改为疲劳伤害（每次递增）。
    /// 手牌上限 9：超出则爆牌进弃牌堆（burn）。
    /// </summary>
    public void DrawTo(PlayerState p, int n, bool startOfTurn = false, List<int> drawnIds = null, bool opening = false)
    {
        for (var i = 0; i < n; i++)
        {
            if (!opening && Host != null)
            {
                int id = 0;
                Host.CardEvent("DrawTopCardFromDeck", Kismet.Val.Of((int)p.Side), Kismet.Val.Of(0),
                    Kismet.Val.False, Kismet.Val.False, Kismet.Val.Of(startOfTurn), Kismet.Val.Of(0),
                    Kismet.Val.False, Kismet.Val.Out(v => id = (int)v.AsInt()));
                if (id > 0) drawnIds?.Add(id);
                if (S.Done) return;
                continue;
            }
            if (p.Deck.Count == 0)
            {
                p.Fatigue++;
                S.Log.Line($"  {p.Side} deck empty, fatigue {p.Fatigue}");
                FireFatigueTriggers();
                DamageHq(p.Side, p.Fatigue);
                if (S.Done) return;
                continue;
            }
            var c = p.Deck[0];
            p.Deck.RemoveAt(0);
            c.Loc = Loc.Hand;
            if (p.Hand.Count >= Rules.MaxCardsOnHand)
            {
                // 手牌已满：这张牌直接烧掉
                c.Loc = Loc.Discard;
                p.Discard.Add(c);
                S.Log.Line($"  {p.Side} hand full, burned {c.Id}");
                FireDiscardedTriggers(c);
                continue;
            }
            p.Hand.Add(c);
            drawnIds?.Add(c.InstanceId);
            S.Log.Line($"  {p.Side} draws {c.Id}");
            if (!opening) FireDrawnTriggers(c, startOfTurn);
            if (S.Done) return;
        }
    }

    /// <summary>
    /// 对 HQ 造成伤害。HQ 防御降到 0 即败北。
    /// </summary>
    public void DamageHq(Side target, int amount, Card source = null, bool inCombat = false, bool counter = false, bool redirected = false)
    {
        if (amount <= 0) return;
        var p = S.Player(target);
        p.Hq -= amount;
        S.Log.Line($"  {target} HQ takes {amount} -> {p.Hq}");
        FireDamageTakenTriggers(source, null, amount, inCombat, counter, redirected, target);
        if (p.Hq <= 0)
        {
            p.Hq = 0;
            Finish(GameState.Foe(target));
        }
    }

    internal void Finish(Side winner)
    {
        if (S.Done) return;
        S.Done = true;
        S.Winner = winner;
        S.Log.Line($"=== {winner} wins (turn {S.Turn}) ===");
    }

    /// <summary>
    /// 对一张场上牌造成伤害。伤害 >= TotalDefense 即摧毁。
    /// 已与客户端 CalculateDamageDealt 的语义对齐。
    /// </summary>
    public void DamageCard(Card c, int amount, bool lethal = false, Card killer = null, bool inCombat = false, bool counter = false, bool redirected = false, bool inFight = false)
    {
        if (c == null || c.Destroyed || amount <= 0 && !lethal) return;
        FireDamageModifyTriggers(killer, c, amount, inCombat, counter, redirected);      // 结算前让卡牌改伤害
        c.Defense -= amount;
        S.Log.Line($"    {c.Id} takes {amount} -> {c.Defense}");
        FireDamageTakenTriggers(killer, c, amount, inCombat, counter, redirected);
        var dies = lethal && amount > 0 || c.TotalDefense <= 0;
        if (dies) DestroyCard(c, killer, inCombat, inFight: inFight);
    }

    /// <summary>摧毁一张牌：进弃牌堆，清空其占位并触发相关事件。</summary>
    public void DestroyCard(Card c, Card killer = null, bool inCombat = false, Card alsoDying = null, bool inFight = false)
    {
        if (c == null || c.Destroyed) return;

        // 客户端销毁流程的第一步是 ExecuteOnBeforeLeaveBoardOrOwnerEvents，
        // 此时牌还在原位置。这一步必须在标 Destroyed / 移出行**之前**跑，
        // 否则卡自己的离场逻辑里 GetCardsToTheLeft(self) 恒空（详见该方法说明）。
        var location = Bridge.EngineHost.ClientLocation(c);
        var oldOwner = S.FrontlineOwner;
        FireBareLeaveBoardOrOwner(c);

        c.Destroyed = true;
        FireBeforeDestroyTriggers(c, killer, inCombat);

        var p = S.Player(c.Owner);
        bool removed;
        if (c.OnFrontline)
        {
            removed = S.Frontline.Remove(c);
            if (S.Frontline.Count == 0) S.FrontlineOwner = Side.None;
        }
        else removed = p.RemoveSupport(c);

        if (removed)
        {
            c.Loc = Loc.Discard;
            c.OnFrontline = false;
            p.Discard.Add(c);
            S.Log.Line($"    {c.Id} destroyed");
        }
        if (S.Frontline.Count == 0) S.FrontlineOwner = Side.None;
        if (oldOwner != S.FrontlineOwner) FireFrontlineChanged(c, oldOwner);
        FireDestroyTriggers(c, killer, inCombat, location, alsoDying, inFight);
        if (removed && c.IsUnit) p.LossesSinceEnd++;
        AfterBoardChange();       // 有人离场 → 掩护范围变了
    }
}
