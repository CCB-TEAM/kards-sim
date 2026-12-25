using KardsSim.Core;
using KardsSim.Generated;
using KardsSim.Kismet;

namespace KardsSim.Bridge;

public sealed partial class EngineHost
{
    // 只有结算动作或显式进入事件图时开启。查询目标、费用、合法动作不会凭空开启结算。
    private int _eventDepth;

    internal void CardEvent(string name, params Val[] args)
        => RunEvent("BP_CardFunctions", CardFunctions, name, args);

    internal void LogicEvent(string name, params Val[] args)
        => RunEvent("BP_Logic", Logic, name, args);

    private void RunEvent(string asset, KObj receiver, string name, Val[] args)
    {
        var function = FnIndex.Find(asset, name)
            ?? throw new MissingMethodException(asset, name);
        if (_eventDepth == 0 && !Engine.ActionInProgress) ResetBudget();
        _eventDepth++;
        try { function(this, Val.Ref(receiver), args); }
        catch (EffectBudgetException) when (_eventDepth == 1) { NoteBudgetTrip(); }
        finally { _eventDepth--; }
    }

    internal bool TurnAllowed(string function, Side side)
    {
        bool allowed = false;
        LogicEvent(function, Val.Of((int)side), Val.Out(v => allowed = v.AsBool()));
        return allowed;
    }

    internal void SnapshotTurn(Side side)
    {
        RunEvent("BP_GameState_Battle", GameStateRef, "ResetHQ_DamagedAmountThisTurn", []);
        RunEvent("BP_GameState_Battle", GameStateRef, "resetOperationKreditsSpentThisTurn", []);
        RunEvent("BP_GameState_Battle", GameStateRef, "SetUnitDestroyedThisTurn", [Val.False]);
        RunEvent("BP_GameState_Battle", GameStateRef, "SetHasPlayedWeatherCardThisTurn", [Val.False]);
        RunEvent("BP_GameState_Battle", GameStateRef, "setHQDefenseAtStartOfTurn",
            [Val.Of(Engine.S.Left.Hq), Val.Of(Engine.S.Right.Hq)]);
        // SetActiveBondsAtStartOfTurn queries GetAllCardInBattle on every iteration.
        // Its only eligible objects are units currently on the board.
        _bondCandidates = new KArr(Engine.S.AllOnBoard().Select(c => Val.Ref(Obj(c))));
        try { RunEvent("BP_GameState_Battle", GameStateRef, "SetActiveBondsAtStartOfTurn", [Val.Of((int)side)]); }
        finally { _bondCandidates = null; }
    }

    private KArr _bondCandidates;

    internal void AdvanceRestrictions()
    {
        if (GameStateRef.Get("GameplayRestrictionEffects").O is KArr { Count: > 0 })
            RunEvent("BP_GameState_Battle", GameStateRef, "DecrementTurnGameplayRestrictions", []);
    }

    internal bool Restricted(Side side, int type)
    {
        if (GameStateRef.Get("GameplayRestrictionEffects").O is not KArr { Count: > 0 }) return false;
        var restricted = false;
        FnIndex.Find("BP_GameState_Battle", "IsThereGameplayRestriction")(this, Val.Ref(GameStateRef),
            [Val.Of((int)side), Val.Of(type), Val.Out(v => restricted = v.AsBool())]);
        return restricted;
    }
}
