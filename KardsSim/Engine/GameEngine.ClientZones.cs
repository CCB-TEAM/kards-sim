using KardsSim.Core;

namespace KardsSim.Engine;

public sealed partial class GameEngine
{
    // This is the state write used by the generated location graphs. Those graphs
    // already dispatch before/after events, so the write must not emit them again.
    internal bool WriteClientLocation(Card card, int location, int index, Side owner, int leaveMethod)
    {
        if (card == null || location is < 1 or > 8) return false;
        var dest = location switch
        {
            1 or 2 => Loc.Deck,
            3 or 4 => Loc.Hand,
            5 or 6 => Loc.Board,
            7 => Loc.Frontline,
            8 when leaveMethod is 2 or 6 => Loc.Removed,
            _ => Loc.Discard
        };
        if (location <= 6) owner = location % 2 == 1 ? Side.Left : Side.Right;
        var before = card.Loc;
        if (before == dest && card.Owner == owner) return true;
        var p = S.Player(owner);
        // ChangeUnitOwnership keeps a lone front-line unit on that row.
        // The old controller cannot block that transfer while the card is still there.
        bool takeover = before == Loc.Frontline && dest == Loc.Frontline &&
            S.Frontline.Count == 1 && S.Frontline[0] == card;
        if (dest == Loc.Board && p.Board.Count >= Rules.MaxSupportUnits ||
            dest == Loc.Frontline && !takeover && (!CanEnterFrontline(owner) || S.Frontline.Count >= Rules.MaxCardsPerRow) ||
            // BP_CardFunctions.CreateCard checks the limit after creating the object.
            // It burns the tenth card itself, except when the card will auto-play.
            dest == Loc.Hand && before != Loc.None && p.Hand.Count >= Rules.MaxCardsOnHand)
            return false;

        var old = S.Player(card.Owner);
        var front = S.FrontlineOwner;
        bool detached = before switch
        {
            Loc.None => true,
            Loc.Deck => old.Deck.Remove(card),
            Loc.Hand => old.Hand.Remove(card),
            Loc.Board => old.RemoveSupport(card),
            Loc.Frontline => S.Frontline.Remove(card),
            Loc.Counter => old.Counters.Remove(card),
            Loc.Discard => old.Discard.Remove(card),
            Loc.Removed => old.Removed.Remove(card),
            _ => false
        };
        if (!detached) return false;

        if (S.Frontline.Count == 0) S.FrontlineOwner = Side.None;
        card.Owner = owner;
        card.Loc = dest;
        card.OnFrontline = dest == Loc.Frontline;
        if (before is Loc.Board or Loc.Frontline && dest is not (Loc.Board or Loc.Frontline))
            ClearAuras(card);
        if (dest is Loc.Board or Loc.Frontline && before is not (Loc.Board or Loc.Frontline))
        {
            card.SummonedThisTurn = true;
            card.EnterPlayTurn = S.ClientTurn;
            card.ResetOperationsForTurn();
        }
        card.Destroyed = dest == Loc.Discard && leaveMethod == 1;
        if (card.Destroyed && card.IsUnit) old.LossesSinceEnd++;
        switch (dest)
        {
            case Loc.Frontline:
                S.FrontlineOwner = owner;
                Insert(S.Frontline);
                break;
            case Loc.Board:
                p.InsertSupport(card, index > p.Board.Count + 1 ? -1 : index);
                break;
            case Loc.Hand: Insert(p.Hand); break;
            case Loc.Deck: p.Deck.Add(card); break; // AddCardToDeckBySide supplies the final position.
            case Loc.Removed: p.Removed.Add(card); break;
            default: p.Discard.Add(card); break;
        }
        if (before is Loc.Board or Loc.Frontline || dest is Loc.Board or Loc.Frontline) AfterBoardChange();
        if (front != S.FrontlineOwner) FireFrontlineChanged(card, front);
        return true;

        void Insert(List<Card> row) => row.Insert(index < 0 ? row.Count : Math.Min(index, row.Count), card);
    }
}
