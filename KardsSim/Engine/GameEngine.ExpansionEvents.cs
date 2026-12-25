using KardsSim.Core;

namespace KardsSim.Engine;

public sealed partial class GameEngine
{

    // The stand-alone veteran definition has no event graph. The original
    // unit grants the same permission when it becomes a veteran in play.
    private void UpdateAuras()
    {
        foreach (var side in new[] { Side.Left, Side.Right })
        {
            var army = Units(side);
            var pinned = army.Any(u => !u.Suppressed && u.Id == "card_unit_14_panzergrenadier_vet");
            foreach (var u in army) u.CanOperateWhilePinned = pinned ||
                Host?.HasPermission(u, "canOperateWhilePinned") == true;
        }
    }

    internal void ChangeHq(Side side, int amount, bool set = false)
    {
        var p = S.Player(side);
        int old = p.Hq;
        p.Hq = Math.Max(0, set ? amount : p.Hq + amount);
        if (Host == null || old == p.Hq) return;
        var hq = Host.CurrentHq(side);
        if (set) Fire(Trigger.OnAfterOtherCardDefenseIsSet, null, v => v.Set("cardDefenseSet", hq));
        else if (p.Hq > old)
            Fire(Trigger.OnAfterOtherCardGainDefense, null, v => v.Set("cardGainingDefense", hq)
                .SetInt("defenseGained", p.Hq - old));
    }

    internal void SetSlots(Side side, int count, bool notify = true)
    {
        var p = S.Player(side);
        int before = p.KreditSlots;
        p.KreditSlots = Math.Clamp(count, 0, Rules.MaxKreditSlots);
        if (!notify || Host == null) return;
        int gained = p.KreditSlots - before;
        for (int i = 0; i < gained; i++)
            foreach (var u in Units(side))
                Host.InvokeBareEvent(u, "OnAfterExtraKreditSlotGain", Kismet.Val.Nothing,
                    Kismet.Val.Of((int)side), Kismet.Val.False);
    }

    internal void Consume(Card c, bool notify = true)
    {
        var p = S.Player(c.Owner);
        if (!p.Counters.Remove(c)) return;
        c.GotchaActivated = 0;
        c.Loc = Loc.Discard;
        p.Discard.Add(c);
        if (notify) FireCounterMeasureTriggers(c);
    }

    private bool CanOperate(Card u) => InPlay(u) && !u.Immobile && u.CanAct &&
        u.TotalOperationCost <= S.Player(u.Owner).Kredits;

    private int PayOperation(Card u)
    {
        int cost = u.TotalOperationCost;
        Spend(S.Player(u.Owner), cost);
        u.Operations++;
        if (cost > 0) FireKreditSpentTriggers(u, cost);
        return cost;
    }


    internal static int CombatPower(Card c) => c.TotalAttack;

    internal bool StopFurtherActions;
    internal bool EndRequested;

    // The client uses MakeCardsFight for effect-driven fights. These bypass
    // normal attack legality, operation payment and the attack counter.
    internal void ForcedFight(Card atk, Card def)
    {
        if (!InPlay(atk) || !InPlay(def) || atk == def) return;
        Fire(Trigger.OnBeforeUnitsFight, atk, p => p.SetCard("defender", def, Host));
        if (!InPlay(atk) || !InPlay(def)) return;
        int toDef = atk.TotalAttack, toAtk = def.TotalAttack;
        DamageCard(def, toDef, killer: atk, inFight: true);
        DamageCard(atk, toAtk, killer: def, counter: true, inFight: true);
    }
}
