using KardsSim.Core;

namespace KardsSim.Engine;

public sealed partial class GameEngine
{
    private static bool InPlay(Card c) => c is { Destroyed: false, Loc: Loc.Board or Loc.Frontline };
    private Card[] Units(Side s) => S.UnitsOnBoard(s).Where(u => u.IsUnit && !u.Destroyed).ToArray();
    private static bool Spend(PlayerState p, int amount)
    {
        if (p.Kredits < amount) return false;
        p.Kredits -= amount;
        p.KreditsSpentThisTurn += amount;
        return true;
    }

    private void EndEffects(PlayerState p)
    {
        foreach (var c in p.Hand.Where(h => h.DiscardAtEnd).ToArray()) DiscardCard(c);
    }

    /// <summary>召集直接入场，不经过手牌、不扣费用、不执行部署或进军。默认进支援线。</summary>
    public Card Muster(Side side, string name, bool front = false, Kw grant = Kw.None, int method = 6, int position = -1)
    {
        if (side == Side.None || S.Done) return null;
        var def = CardDb.Resolve(name);
        if (def is not { IsUnit: true } || def.Disabled) return null;
        var row = front ? S.Frontline : S.Player(side).Board;
        if (row.Count >= (front ? Rules.MaxCardsPerRow : Rules.MaxSupportUnits) || front && !CanEnterFrontline(side)) return null;
        return PlaceAddedUnit(S.NewCard(def, side), row, front, grant, method, position);
    }

    private Card PlaceAddedUnit(Card c, List<Card> row, bool front, Kw grant, int method, int position)
    {
        var side = c.Owner;
        c.Keywords |= grant;
        c.Loc = front ? Loc.Frontline : Loc.Board;
        c.OnFrontline = front;
        c.EnterPlayTurn = S.ClientTurn;
        c.SummonedThisTurn = true;
        row.Insert(position < 0 ? row.Count : Math.Min(row.Count, position), c);
        if (front && S.FrontlineOwner == Side.None)
        {
            S.FrontlineOwner = side;
            FireFrontlineChanged(c, Side.None);
        }
        AfterBoardChange();
        S.Log.Line($"  {side} musters {c.Id} ({c.Loc})");
        FireLocationMovedTriggers(c, 0);
        FireEnterPlayTriggers(c, method);
        return c;
    }
    private static void ClearAuras(Card c)
    {
        c.AuraAttack = c.AuraOperation = 0;
        c.AuraKeywords = Kw.None;
        c.CanOperateWhilePinned = false;
    }

    private List<Card> Row(Card c) => c.OnFrontline ? S.Frontline : S.Player(c.Owner).Board;

    private void SwapPlaces(Card a, Card b, bool control)
    {
        var ra = Row(a);
        var rb = Row(b);
        int i = ra.IndexOf(a), j = rb.IndexOf(b);
        ra[i] = b;
        rb[j] = a;
        (a.Loc, b.Loc) = (b.Loc, a.Loc);
        (a.OnFrontline, b.OnFrontline) = (b.OnFrontline, a.OnFrontline);
        if (control) (a.Owner, b.Owner) = (b.Owner, a.Owner);
        AfterBoardChange();
        if (a.OnFrontline != b.OnFrontline)
        {
            var entering = a.OnFrontline ? a : b;
            var leaving = entering == a ? b : a;
            FireMoveFromFrontlineTriggers(leaving);
            FireMoveToFrontlineTriggers(entering, true, 0);
        }
    }
}
