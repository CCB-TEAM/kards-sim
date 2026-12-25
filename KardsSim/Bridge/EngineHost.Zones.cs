using KardsSim.Core;
using KardsSim.Kismet;

namespace KardsSim.Bridge;

public sealed partial class EngineHost
{
    private readonly Dictionary<int, int> _leaving = new();
    private readonly Dictionary<int, Side> _pendingOwner = new();
    private static Val ValueOf(Val v) => v.O is OutSlot slot ? slot.Initial : v;

    // The client stores location and deck order independently. In our unified
    // zones the old card leaves the deck before the graph asks for its index.
    // Scope the saved positions to this call, including nested conversions.
    private Dictionary<int, (Side Owner, int Index)> _convertedPositions;

    private Val ConvertInstances(Val receiver, Val[] args)
    {
        var sources = AsArr(ValueOf(args[0]));
        // Array_Get on an empty deck can supply the default int (no instance).
        // Do not manufacture an ownerless card or notify a conversion for it.
        if (sources != null && sources.Items.Any(x => x.IsNothing || x.AsInt() == 0))
        {
            var ids = sources.Items.Where(x => !x.IsNothing && x.AsInt() != 0).ToArray();
            if (ids.Length == 0)
            {
                Val.TrySetOut(args[^1], MakeArray([]));
                return Val.Nothing;
            }
            args[0] = MakeArray(ids);
        }
        var parent = _convertedPositions;
        _convertedPositions = new();
        try { return Generated.BP_CardFunctions.ConvertCard(this, receiver, args); }
        finally { _convertedPositions = parent; }
    }

    // Keep the generated ConvertCard, ApplyDamageToMultipleCards, MakeCardRetreat
    // and play-from-hand graphs in charge of ordering and notifications.
    private Val? ZoneBinding(string f, Val[] a)
    {
        switch (f)
        {
            case "ExecuteOnBeforeLeaveBoardOrOwnerEvents":
                _leaving[(int)a[1].AsInt()] = (int)a[4].AsInt();
                return null;
            case "ExecuteOnAfterLeaveBoardOrOwnerEvents":
                _leaving.Remove((int)a[1].AsInt());
                return null;
            case "SetCardLocationAndLocNumber":
            case "InjectCardIntoLocation":
            {
                bool inject = f == "InjectCardIntoLocation";
                int id = (int)a[inject ? 3 : 1].AsInt();
                int to = (int)a[inject ? 1 : 2].AsInt();
                int index = (int)a[inject ? 2 : 3].AsInt();
                // Let SetCardLocationAndLocNumber write the HQ object's location. The
                // multi-target damage graph checks both HQ locations before choosing a winner.
                if (id is LeftHqId or RightHqId) return null;
                var c = Engine.S.FindCard(id);
                if (c == null) return Val.Nothing;
                var owner = _pendingOwner.GetValueOrDefault(id, c.Owner);
                int why = _leaving.GetValueOrDefault(id);
                if (TraceLocationChange) Console.WriteLine($"    [LOC] {c} {c.Loc}({c.Owner}) -> {to} #{index} ({owner}) reason={why}");
                int prior = _convertedPositions != null && c.Loc == Loc.Deck && to == 8
                    ? Engine.S.Player(c.Owner).Deck.IndexOf(c) : -1;
                if (Engine.WriteClientLocation(c, to, index, owner, why))
                {
                    if (prior >= 0) _convertedPositions[id] = (owner, prior);
                    _pendingOwner.Remove(id);
                }
                return Val.Nothing;
            }
            case "GenerateNextCardID": return Out(a, Engine.S.NextCardId);
            case "CreateCardObject":
            {
                var def = CardDb.Resolve(a[1].AsStr());
                var side = (Side)a[3].AsInt();
                int id = (int)a[2].AsInt();
                if (def == null || def.Disabled || side is not (Side.Left or Side.Right) ||
                    id != Engine.S.NextCardId)
                {
                    Engine.Unhandled.Add($"CreateCardObject({a[1]}, {id}, {side})");
                    Val.TrySetOut(a[^1], Val.Nothing);
                    return Val.Nothing;
                }
                var c = Engine.S.NewCard(def, side);
                c.Loc = Loc.None;
                if (!Engine.WriteClientLocation(c, (int)a[4].AsInt(), (int)a[5].AsInt(), side, 0))
                {
                    Val.TrySetOut(a[^1], Val.Nothing);
                    return Val.Nothing;
                }
                var obj = Obj(c);
                obj.Set("isGoldCard", a[6]);
                Val.TrySetOut(a[^1], Val.Ref(obj));
                return Val.Nothing;
            }
            case "ResetCardAttributes":
                if (Card_(a[0]) is { } reset) ResetAttributes(reset);
                return Val.Nothing;
            case "SetDeckBySide":
            {
                var p = Engine.S.Player((Side)a[1].AsInt());
                var ids = AsArr(ValueOf(a[2]));
                if (ids == null) return Val.Nothing;
                var ordered = ids.Items.Select(x => Card_(x)).ToList();
                if (ordered.Count == p.Deck.Count && ordered.Distinct().Count() == ordered.Count &&
                    ordered.All(c => c is { Loc: Loc.Deck } && c.Owner == p.Side))
                {
                    p.Deck.Clear();
                    p.Deck.AddRange(ordered);
                }
                else Engine.Unhandled.Add("SetDeckBySide: not a permutation of the current deck");
                return Val.Nothing;
            }
            case "AddCardToDeckBySide":
            {
                var p = Engine.S.Player((Side)a[1].AsInt());
                var c = Card_(a[2]);
                if (c == null || c.Owner != p.Side) return Val.Nothing;
                // DrawSpecificCardFromDeckBySide and AdjustCardPositionInDeck remove
                // an ID before reinserting it. Restore that same instance, never a copy.
                if (c.Loc == Loc.Removed && !Engine.WriteClientLocation(c, (int)p.Side, 0, p.Side, 0))
                    return Val.Nothing;
                if (c.Loc != Loc.Deck || !p.Deck.Remove(c)) return Val.Nothing;
                var i = (int)a[4].AsInt();
                p.Deck.Insert(i < 0 ? (a[3].AsBool() ? 0 : p.Deck.Count) : Math.Min(p.Deck.Count, i), c);
                return Val.Nothing;
            }
            case "RemoveCardFromDeckBySide":
            {
                var p = Engine.S.Player((Side)a[1].AsInt());
                int id = (int)a[2].AsInt();
                if (_convertedPositions != null && _convertedPositions.Remove(id, out var prior) && prior.Owner == p.Side)
                    return Out(a, prior.Index);
                int index = p.Deck.FindIndex(c => c.InstanceId == id);
                if (index >= 0)
                    Engine.WriteClientLocation(p.Deck[index], 8, 0, p.Side, 2);
                return Out(a, index);
            }
        }
        return null;
    }
}
