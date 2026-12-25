using KardsSim.Core;
using KardsSim.Ai;

namespace KardsSim.Engine;

public sealed partial class GameEngine
{
    // Use after a complete action. During effects a card may be between zones.
    public void ValidateState(IReadOnlyList<GameAction> actions = null)
    {
        var ids = new HashSet<int>();
        void Zone(IEnumerable<Card> cards, Side side, Loc loc, int maximum = int.MaxValue)
        {
            int count = 0;
            foreach (var c in cards)
            {
                if (c == null || c.InstanceId < 3 || !ids.Add(c.InstanceId) || c.Owner != side ||
                    c.Loc != loc || c.OnFrontline != (loc == Loc.Frontline) ||
                    c.Destroyed && loc is Loc.Board or Loc.Frontline or Loc.Hand or Loc.Deck or Loc.Counter)
                    throw new InvalidDataException($"{side}/{loc}: {c?.Id}#{c?.InstanceId} " +
                        $"actual {c?.Owner}/{c?.Loc}, front={c?.OnFrontline}, destroyed={c?.Destroyed}");
                count++;
            }
            if (count > maximum) throw new InvalidDataException($"{side}/{loc}: {count} > {maximum}");
        }
        if ((S.FrontlineOwner == Side.None) != (S.Frontline.Count == 0))
            throw new InvalidDataException($"Frontline owner={S.FrontlineOwner} count={S.Frontline.Count}");
        Zone(S.Frontline, S.FrontlineOwner, Loc.Frontline, Rules.MaxCardsPerRow);
        foreach (var p in new[] { S.Left, S.Right })
        {
            if (p.HqIndex < 0 || p.HqIndex > p.Board.Count || p.Kredits < 0 ||
                p.KreditSlots is < 0 or > Rules.MaxKreditSlots || p.Hq <= 0 && !S.Done)
                throw new InvalidDataException($"{p.Side}: HQ={p.Hq}@{p.HqIndex}, board={p.Board.Count}, kredits={p.Kredits}/{p.KreditSlots}");
            Zone(p.Deck, p.Side, Loc.Deck);
            Zone(p.Hand, p.Side, Loc.Hand, Rules.MaxCardsOnHand);
            Zone(p.Board, p.Side, Loc.Board, Rules.MaxSupportUnits);
            Zone(p.Counters, p.Side, Loc.Counter);
            Zone(p.Discard, p.Side, Loc.Discard);
            Zone(p.Removed, p.Side, Loc.Removed);
        }
        if (actions == null) return;
        if (S.Done != (actions.Count == 0)) throw new InvalidDataException("Legal action list disagrees with terminal state");
        var indices = new HashSet<int>();
        foreach (var a in actions)
        {
            var index = Encoder.Index(this, a);
            if ((uint)index >= Encoder.ActionSize || !indices.Add(index))
                throw new InvalidDataException($"Invalid or duplicate index {index}: {a}, placement={a.Placement}");
            if (OpeningMulligan != (a.Type == ActionType.Mulligan) ||
                (Pending != null) != (a.Type == ActionType.ChooseCard))
                throw new InvalidDataException($"Out-of-phase action: {a}");
        }
    }
}
