using KardsSim.Core;
using KardsSim.Engine;
using KardsSim.Kismet;

namespace KardsSim.Bridge;

public sealed partial class EngineHost
{
    private readonly KObj _match = new("BP_OnlineMatch_C");

    internal void ExecuteAutoPlay()
    {
        if (!Engine.IsDone && GameStateRef.Get("AutoPlayerCardIDs").O is KArr { Count: > 0 })
            RunEvent("BP_OnlineMatch", _match, "ExecuteAutoPlayCards", []);
    }

    // BP_OnlineMatch.OpponentActionsCardToDrawSelected receives either a deck instance ID
    // encoded as an FName or a definition name. Keep the instance for duplicate cards.
    private Val QueueDrawChoice(Val[] args)
    {
        var source = Card_(args[1]);
        if (source == null) return Val.Nothing;
        bool fromDeck = args[2].AsBool(), effect = args[4].AsBool();
        var options = new List<ChoiceOption>();
        foreach (var option in AsArr(args[3])?.Items ?? [])
        {
            if (fromDeck)
            {
                var c = option.O is KObj ? Card_(option) :
                    int.TryParse(option.AsStr(), out var id) ? Engine.S.FindCard(id) : null;
                if (c is not { Loc: Loc.Deck } || c.Owner != source.Owner) continue;
                options.Add(new() { CardId = c.InstanceId, Name = c.Id, Label = c.Name });
            }
            else
            {
                var def = option.O is KObj ? Definition(option) : CardDb.Resolve(option.AsStr());
                if (def == null || def.Disabled) continue;
                options.Add(new() { Name = def.Id, Label = def.Name });
            }
        }
        string kind = fromDeck ? "Scry" : _mobilizing ? "Mobilize" :
            WeatherRules.IsMarker(source.Id) ? "ForecastCard" :
            options.Count > 0 && options.All(o => WeatherRules.IsMarker(o.Name)) ? "Forecast" : "Develop";
        Engine.RaiseChoice(source, kind, options, effect, opt => ResolveDrawChoice(source, opt, fromDeck, effect));
        return Val.Nothing;
    }

    private void QueueHandTarget(Card source)
    {
        if (source == null) return;
        var filter = Generated.FnIndex.Find(source.Id, "IsValidHandTarget");
        bool Allowed(Card c)
        {
            if (filter == null) return true;
            bool valid = false;
            filter(this, Val.Ref(Obj(source)),
                [Val.Ref(Obj(c)), Val.Out(v => valid = v.AsBool()), Val.Out(_ => { })]);
            return valid;
        }
        var hand = Engine.S.Player(source.Owner).Hand.Where(Allowed).ToList();
        if (hand.Count == 0)
        {
            // BP_Logic.autoPickHandTargets reports target ID 0 if no valid card exists.
            ResolveHandTargetSelected(source, 0);
            return;
        }
        Engine.RaiseChoice(source, "HandTarget", hand.Select(c => new ChoiceOption
            { CardId = c.InstanceId, Name = c.Id, Label = c.Name }), true);
    }

    private void ResolveDrawChoice(Card source, ChoiceOption option, bool fromDeck, bool effect)
    {
        int target = option.CardId;
        if (fromDeck)
        {
            CardEvent("ExecuteScryingEffectBySide", Val.Of(target), Val.Ref(Obj(source)), Val.Of((int)source.Owner));
        }
        else
        {
            int location = effect ? 8 : source.Owner == Side.Left ? 3 : 4;
            CardEvent("CreateCard", Val.Of((int)source.Owner), Val.Name(option.Name), Val.Of(location),
                Val.Of(0), Val.Of(-1), Val.True, Obj(source).Get("isGoldCard"), Val.Of(""), Val.False,
                Val.True, Val.Of(source.InstanceId), Val.False, MakeArray([Val.False, Val.Of(0), Val.Of(0)]),
                Val.False, Val.False, Val.False, Val.Out(v => target = (int)v.AsInt()));
            if (target <= 0 || Engine.S.FindCard(target) == null)
            {
                Engine.Unhandled.Add($"CreateCard choice failed: {source.Id} -> {option.Name}");
                return;
            }
            ResolveHandTargetSelected(source, target);
            CardEvent("CheckDevelopedByAbility", Val.Of(source.InstanceId), Val.Of(target));
        }
        FinishSelection(source, target);
    }

    internal void FinishSelection(Card source, int target)
    {
        if (source == null || Engine.IsDone) return;
        CompletePlayAfterChoice(source, target);
        ExecuteAutoPlay();
        if (!Engine.IsDone)
            CardEvent("HandleExtraPlayTriggersAfterSelectHandCard", Val.Ref(Obj(source)));
    }
}
