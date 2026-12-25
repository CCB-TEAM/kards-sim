using KardsSim.Core;
using KardsSim.Generated;
using KardsSim.Kismet;

namespace KardsSim.Bridge;

public sealed partial class EngineHost
{
    // 1.61 CreateCardObject registers usedTriggers once, in instance creation order.
    // Do not rebuild listeners from the current board. ExecuteAttackCard can move
    // both casualties to discard before ExecuteOnCardDestroyedFunction runs.
    private void InitializeTriggerRegistry()
    {
        GameStateRef.Set("CardFunctionTriggers", MakeArray([]));
        GameStateRef.Set("AllCardsInBattle", MakeArray([]));
        foreach (var c in Engine.S.AllCards().OrderBy(c => c.InstanceId))
            RegisterInstance(c);
        Engine.S.CardCreated = RegisterInstance;
    }

    // BaseCardObject.ResetCardAttributes is an imported native method. Keep
    // object identity, owner, location and event frames. The caller controls the
    // destination, card-specific OnCardReset and subsequent deck insertion.
    private void ResetAttributes(Card c)
    {
        var k = Obj(c);
        c.ResetAttributesFromDefinition();
        foreach (var property in new[] { "buffsFromCards", "receivedAbilitiesFromCards",
            "BuffsToRemoveEndOfTurn", "cardsBuffedByThisCard", "customName", "customName1",
            "customName2", "hasEverAttacked", "hasAttackedThisTurn", "extraPlayTriggers" })
            k.Fields.Remove(property);
        SeedCdoFields(k, c.Def);
        RefreshMirror(k);
    }

    private void RegisterInstance(Card c)
    {
        var id = Val.Of(c.InstanceId);
        var obj = Obj(c);
        MapOf(GameStateRef.Get("AllCardsInBattle"))[id.AsStr()] = (id, Val.Ref(obj));
        if (c.Def.Raw.TryGetValue("suppressionExceptionTriggers", out var exceptions) &&
            exceptions.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            var allowed = new List<Val>();
            foreach (var item in exceptions.EnumerateArray())
                if (Enum.TryParse<Trigger>(item.GetString(), true, out var trigger))
                    allowed.Add(Val.Of((int)trigger));
            obj.Set("suppressionExceptionTriggers", MakeArray(allowed));
        }
        foreach (var trigger in c.Def.Triggers)
            BP_GameState_Battle.UpdateCardFunctionTriggerMap(this, Val.Ref(GameStateRef),
                [Val.Of((int)trigger), id]);
    }
}
