using KardsSim.Core;
using KardsSim.Engine;
using KardsSim.Generated;
using KardsSim.Kismet;

namespace KardsSim.Bridge;

public sealed partial class EngineHost
{
    private bool _mobilizing;

    // Blueprint IDs are positive. Actions still use 0 and -2 for the two HQ targets.
    private const int LeftHqId = 1, RightHqId = 2;
    private readonly List<Card> _playedThisTurn = new();

    // getHas* combines a permanent flag with every still-active giver in the
    // Blueprint map. Removing one giver must leave the others and the base flag intact.
    private static void UpdateGrantedKeywords(Card c, KArr received)
    {
        var grants = Kw.None;
        foreach (var (ability, record) in received.Map.Values)
        {
            if (record.O is not KObj data || data.Get("cardsGivingAbility").O is not KArr { Count: > 0 })
                continue;
            grants |= ability.AsStr().ToLowerInvariant() switch
            {
                "blitz" => Kw.Blitz, "guard" => Kw.Guard, "ambush" => Kw.Ambush,
                "alpine" => Kw.Alpine, "immune" => Kw.Immune, "fury" => Kw.Fury,
                "salvage" => Kw.Salvage, "shock" => Kw.Shock, "smokescreen" => Kw.Smokescreen,
                "ability.bond" => Kw.Bond, _ => Kw.None
            };
        }
        c.GrantedKeywords = grants;
    }

    // The Blueprint owns the buff map. Keep the exposed per-source view in sync
    // without applying the same modifier a second time.
    private static void UpdateAttackSources(Card c, KArr sources)
    {
        c.AttackBuffBySource.Clear();
        foreach (var (key, data) in sources.Map.Values)
        {
            if (data.O is not KObj record || record.Get("BuffMap").O is not KArr { Map: { } map } ||
                !map.TryGetValue("attack_tempBuffGive", out var entry) || entry.Value.AsInt() == 0)
                continue;
            c.AttackBuffBySource[(int)key.AsInt()] = (int)entry.Value.AsInt();
        }
    }

    private bool HasBuffFrom(Card c, int source) =>
        c != null && _byId.TryGetValue(c.InstanceId, out var obj) && obj.Has("buffsFromCards") &&
        MapOf(obj.Get("buffsFromCards")).ContainsKey(Val.Of(source).AsStr());

    internal void RecordPlay(Card c) => _playedThisTurn.Add(c);
    internal void ClearTurn() => _playedThisTurn.Clear();

    internal void DecrementPins()
    {
        if (!Engine.S.AllCards().Any(c => c.PinnedTurns > 0)) return;
        ResetBudget();
        try
        {
            FnIndex.Find("BP_Logic", "DecrementPinnedTurnsEndTurn")(this, Val.Ref(Logic), []);
        }
        catch (EffectBudgetException) { NoteBudgetTrip(); }
    }

    internal bool HasPermission(Card c, string ability, int? source = null)
    {
        if (c == null || string.IsNullOrEmpty(ability)) return false;
        if (!source.HasValue && (Obj(c).Get("customName1").AsStr() + "," + Obj(c).Get("customName").AsStr())
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(ability, StringComparer.OrdinalIgnoreCase)) return true;
        // Use the same per-giver map mutated by CustomAbilityAdd/Remove.
        if (Obj(c).Get("receivedAbilitiesFromCards").O is not KArr { Map: { } received }) return false;
        foreach (var entry in received.Values)
            if (entry.Key.AsStr().Equals(ability, StringComparison.OrdinalIgnoreCase) &&
                entry.Value.O is KObj data && data.Get("cardsGivingAbility").O is KArr { Count: > 0 } ids &&
                (source == null || ids.Items.Any(x => x.AsInt() == source))) return true;
        return false;
    }

    internal void Mobilize(Card u)
    {
        _mobilizing = true;
        try
        {
            // The graph ends in NotifySelectCardToDrawPending. Its internal call
            // with the same name is a native parent call, not another graph.
            FnIndex.Find("BP_CardFunctions", "DrawCardOnMobilize")?.Invoke(this, Val.Ref(CardFunctions),
                [Val.Of(u.InstanceId), Val.Out(_ => { })]);
        }
        finally { _mobilizing = false; }
    }

    internal bool ListensInHand(Card c, Trigger t) => ClientBindings.HandObservers.Contains(c.Id);

    private Val? Client161(string f, Val[] a)
    {
        switch (f)
        {
            case "GetDisplayName": return Val.Of(Card_(a[1])?.Id ?? a[1].AsStr());
            case "GetCardFunctions":
                Val.TrySetOut(a[^1], Val.Ref(CardFunctions));
                return Val.Nothing;
            case "GetOpponentSide": return Out(a, (int)GameState.Foe(Engine.Perspective));
            case "GetActiveGotchasOrdered" when Engine.S.Left.Counters.Count == 0 && Engine.S.Right.Counters.Count == 0:
                // Only activation puts a card in Counters. With an empty set the BP would scan both decks to return [].
                Val.TrySetOut(a[^1], Val.Ref(new KArr()));
                return Val.Nothing;
            case "GetCardsPlayedThisTurn": return CardList(a, _playedThisTurn, true);
            case "GetDeckBySide":
                goto case "GetDeckByside";
            case "HQ_DestroyedEndMatch":
                Engine.Finish((Side)a[1].AsInt());
                return Val.Nothing;
            case "GetVisualHandCardFromID":
                Val.TrySetOut(a[^2], Val.Nothing);
                Val.TrySetOut(a[^1], Val.False);
                return Val.Nothing;
            case "GetActorOfClass":
            case "GetVisualCardFromID":
            case "MoveCardZBeforeDiscard":
                // There is no visual board in the headless engine.
                return Val.Nothing;
            case "GetStopFurtherActions": return Out(a, Engine.StopFurtherActions);
            case "SetStopFurtherActions": Engine.StopFurtherActions = a[1].AsBool(); return Val.Nothing;
            case "ForceEndTurn": Engine.EndRequested = true; return Val.Nothing;
            case "DrawCardOnMobilize":
                if (_mobilizing) return Out(a, true); // 蓝图内部调用同名原生实现
                if (Card_(a[1]) is not { Suppressed: false } unit) return Out(a, false);
                Mobilize(unit);
                return Out(a, true);
            case "GetDeckByside":
            {
                var ids = Engine.S.Player((Side)a[1].AsInt()).Deck.Select(u => Val.Of(u.InstanceId));
                Val.TrySetOut(a[^1], Val.Ref(new KArr(ids)));
                return Val.Nothing;
            }
            case "GetSupportLineLocationBySide": return Out(a, a[1].AsInt() == 1 ? 5 : 6);
            case "GetCardsInHandBySideOrdered": return CardList(a, Engine.S.Player((Side)a[1].AsInt()).Hand, true);
            case "IsLocationFull":
            {
                int loc = (int)a[1].AsInt();
                return Out(a, CardsInClientLocation(loc).Count >= (loc switch
                {
                    3 or 4 => Rules.MaxCardsOnHand, 5 or 6 => Rules.MaxSupportUnits,
                    7 => Rules.MaxCardsPerRow, _ => int.MaxValue
                }));
            }
            case "IsWeatherCard": return Out(a, Definition(a[0])?.IsWeather == true);
            case "IsForecastCard": return Out(a, WeatherRules.IsMarker(Definition(a[0])?.Id));
            // The client checks the online match's pending selection and writes it to the board UI.
            case "UpdateChooseOneActive": return Out(a, Engine.Pending != null);
            case "FetchCardFromCardID": return Primitives["GetCardFromID"](this, a);
            case "SetExtraPlayTriggers" when a[0].O is KObj card:
                card.Set("extraPlayTriggers", a[1]);
                return Val.Nothing;
            case "UpdateExtraPlayTriggers" when a[0].O is KObj source:
            {
                int remaining = (int)source.Get("extraPlayTriggers").AsInt();
                if (remaining > 0) source.Set("extraPlayTriggers", Val.Of(remaining - 1));
                return Out(a, remaining > 0);
            }
            case "GetDataTableRowNames":
            {
                string name = a[1].AsStr();
                IEnumerable<string> names = name == "kreditCombinationsUSUnits"
                    ? Enumerable.Range(3, 22).Select(i => i.ToString()) : [];
                if (name != "kreditCombinationsUSUnits") MissingTables.Add(name);
                Val.TrySetOut(a[^1], Val.Ref(new KArr(names.Select(Val.Name))));
                return Val.Nothing;
            }
            case "NotifyMoveCardToNewLocation" when ReferenceEquals(a[0].O, Notifier):
                // Voluntary progress into the front line (reason 0) is a paid
                // operation. Forced advances and other location changes are not.
                if (a[4].AsInt() == 7 && a[7].AsInt() == 0 && Card_(a[1]) is { } mover)
                {
                    mover.MovedThisTurn = true;
                    mover.Operations++;
                }
                return Val.Nothing;
            case "NotifyAttackCard" when ReferenceEquals(a[0].O, Notifier):
                if (Card_(a[1]) is { } attacker) attacker.Operations++;
                if (Card_(a[2]) is { } defender) defender.DefendedThisTurn = true;
                return Val.Nothing;
            case "NotifySelectHandTargetPending" when ReferenceEquals(a[0].O, Notifier):
                QueueHandTarget(Card_(a[1]));
                return Val.Nothing;
        }
        return null;
    }

    public HashSet<string> MissingTables { get; } = new(StringComparer.Ordinal);
}
