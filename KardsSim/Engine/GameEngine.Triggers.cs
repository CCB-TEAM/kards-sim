using KardsSim.Bridge;
using KardsSim.Core;
using KardsSim.Kismet;

namespace KardsSim.Engine;

/// <summary>
/// 触发点 → 引擎里应该在什么时候发。集中在一处，免得散落各处漏掉。
///
/// <para>
/// 这张表的依据是游戏自己的 <c>Execute*Events</c>：每个触发点在客户端都有一个
/// 对应函数，函数内部向 <c>FetchAllCardsWithEventTrigger</c> 传常量 triggerID。
/// 用 <c>--mode triggers</c> 可以把「触发点 → 游戏分派函数」扫出来对照。
/// </para>
///
/// <para>
/// <b>为什么不能只按 cards.json 的 CDO 标志位发</b>：那只能告诉你「这张卡用没用这个
/// 触发点」，不能告诉你引擎该在哪个时刻发。两边都得有，缺一边就是白板。
/// </para>
/// </summary>
public sealed partial class GameEngine
{
    /// <summary>
    /// 统一的触发入口。所有会改变场上状态的地方都该走这里，
    /// 它负责：幂等保护（不重复发给同一张牌）、顺序稳定、终止检查。
    /// </summary>
    internal void Fire(Trigger t, Card subject = null) => FireTrigger(t, subject);

    /// <summary>带具名载荷的触发（参数多的事件走这个）。</summary>
    internal void Fire(Trigger t, Card subject, Func<Bridge.TriggerPayload, Bridge.TriggerPayload> fill)
        => FireTrigger(t, subject, fill);

    // ===================== 打出与入场 =====================
    internal void FirePlayTriggers(Card c)
    {
        Fire(Trigger.OnBeforeOtherCardPlayedFromHand, c);
        if (StopFurtherActions) return;
        Fire(Trigger.OnOtherCardPlayedFromHand, c);
        // 隐蔽牌出牌是单独一个触发点
        if (c.Has(Kw.Covert)) Fire(Trigger.OnOtherCovertCardPlayedFromHand, c);
    }

    internal void FireEnterPlayTriggers(Card c, int method = 1)
    {
        if (Host != null) Host.CardEvent("ExecuteOnEnterPlayEvents", CardRef(c), Val.Of(method));
        else Fire(Trigger.OnOtherCardEnterPlay, c, p => p.SetInt("method", method));
        if (method != 1) return;
        if (c.Has(Kw.Deployment)) Fire(Trigger.OnBeforeOtherCardDeploymentTrigger, c);
        if (c.Has(Kw.Develop)) Fire(Trigger.OnOtherCardDeveloped, c);
    }

    // ===================== 攻击 =====================

    // 蓝图的 self 由宿主单独传递。HQ 只有镜像，没有 Card 实例。
    private Val CardRef(Card c, Side hq = Side.None) =>
        Host is null ? Val.Nothing : c != null ? Val.Ref(Host.Obj(c)) :
        hq == Side.None ? Val.Nothing : Val.Ref(Host.HqOf(hq));

    internal void FireAttackStartTriggers(Card atk, Card def)
    {
        var target = CardRef(def, GameState.Foe(atk.Owner));
        Host?.InvokeBareEvent(atk, "OnBeforeAttack", target);
        Fire(Trigger.OnBeforeOtherCardAttacks, atk, p => p.Set("defenderCard", target));
        Fire(Trigger.OnOtherCardAttacks, atk, p => p.Set("defenderCard", target)
            .SetBool("stopAttack", false).SetBool("AttackedAndStopped", false));
    }

    internal void FireAttackEndTriggers(Card atk, Card def, int damage = 0, int cost = 0)
    {
        var target = CardRef(def, GameState.Foe(atk.Owner));
        if (Host != null)
        {
            Host.CardEvent("ExecuteOnAfterAttackEvents", CardRef(atk), target, Val.Of(damage),
                Val.Of(atk.Has(Kw.Shock)), Val.Of(cost));
            if (def == null) return;
            if (InPlay(def)) Host.CardEvent("ExecuteOnSurvivedCombatEvents", target, CardRef(atk));
            if (InPlay(atk)) Host.CardEvent("ExecuteOnSurvivedCombatEvents", CardRef(atk), target);
            return;
        }
        Fire(Trigger.OnAfterOtherCardAttacks, def, p => p.Set("defenderCard", target)
            .SetCard("attackerCard", atk, Host).SetInt("damageToDefender", damage).SetInt("attackCost", cost));
        if (def == null) return;
        if (!def.Destroyed)
        {
            Fire(Trigger.OnOtherCardSurvivedCombat, def, p => p.SetCard("cardCombated", atk, Host));
        }
        if (!atk.Destroyed)
        {
            Fire(Trigger.OnOtherCardSurvivedCombat, atk, p => p.SetCard("cardCombated", def, Host));
        }
    }

    // ===================== 伤害 =====================

    internal void FireDamageModifyTriggers(Card source, Card target, int amount, bool combat, bool counter, bool redirected)
    {
        TriggerPayload Fill(TriggerPayload p) => p.SetCard("toCard", target, Host)
            .SetInt("damage", amount).SetBool("fromAttack", combat)
            .SetBool("isDefenderDamage", counter).SetBool("isRedirected", redirected);
        Fire(Trigger.OnOtherCardDealDamageAddDamage, source, Fill);
        Fire(Trigger.OnOtherCardDealDamageAddDamageAfterCalc, source, Fill);
    }

    internal void FireDamageTakenTriggers(Card source, Card target, int amount, bool combat,
        bool counter = false, bool redirected = false, Side hq = Side.None)
    {
        if (amount <= 0) return;
        var to = CardRef(target, hq);
        if (target != null) Host?.InvokeBareEvent(target, "OnReceiveDamage", CardRef(source), Val.Of(amount));
        Fire(Trigger.OnOtherCardReceiveDamage, source, p => p.Set("toCard", to)
            .SetBool("fromAttack", combat).SetInt("damage", amount));
        if (source == null) return;
        if (Host != null)
        {
            Host.CardEvent("ExecuteOnCardDealDamageEffects", to, CardRef(source), Val.Of(amount),
                Val.Of(combat), Val.Of(counter), Val.Of(redirected));
            return;
        }
        Fire(Trigger.OnOtherCardDealDamage, source, p => p.Set("toCard", to)
            .SetInt("damage", amount).SetBool("isCombatDamage", combat)
            .SetBool("CounterDamage", counter).SetBool("isRedirected", redirected));
    }

    // ===================== 摧毁 =====================

    internal void FireBeforeDestroyTriggers(Card c, Card killer = null, bool inCombat = false)
    {
        if (Host != null)
            Host.CardEvent("ExecuteOnBeforeOtherCardDestroyed", Val.Of(c.InstanceId), Val.Of(killer?.InstanceId ?? 0),
                Val.False, Val.Of(inCombat));
        else Fire(Trigger.OnBeforeOtherCardDestroyed, c);
    }

    internal void FireDestroyTriggers(Card c, Card killer, bool inCombat, int location, Card alsoDying, bool inFight = false)
    {
        if (Host != null)
        {
            var ids = new KArr([Val.Of(c.InstanceId)]);
            if (alsoDying != null) ids.Items.Add(Val.Of(alsoDying.InstanceId));
            Host.CardEvent("ExecuteOnCardDestroyedFunction", Val.Of(c.InstanceId), Val.Of(location),
                Val.Of(killer?.InstanceId ?? 0), Val.Out(Val.Ref(ids), _ => { }), Val.Of(inCombat), Val.Of(inFight));
            AfterLeaveBoard(c, 8, location);
            return;
        }
        FireTrigger(Trigger.OnOtherCardDestroyed, c, p => p
            .SetCard("killer", killer, Host)
            .SetBool("TriggerNotDestroyed", false)
            .SetInt("destroyedLocation", location)
            .SetBool("destroyedInCombat", inCombat).SetBool("destroyedInFight", inFight), alsoDying);

        Fire(Trigger.OnDestructionEffectTriggered, c);
        AfterLeaveBoard(c, 8, location);
    }

    /// <summary>
    /// 卡牌自己的裸事件 <c>OnLeaveBoardOrOwner</c>（不是 <c>ERegisteredCardFunction</c> 触发点）。
    ///
    /// <para>
    /// <b>必须在这张牌还站在场上时调</b>：客户端的销毁流程第一步就是
    /// <c>ExecuteOnBeforeLeaveBoardOrOwnerEvents</c>（见 BP_CardFunctions，
    /// 它先取旧位置、再 <c>CardLocationMoved</c>），此时牌还在原位置。
    /// 光环型卡（flaming_matilda / royal_west_kents 等）就在这一步撤销自己发出去的加成，
    /// 而它们要先 <c>GetCardsToTheLeft(self)</c> 找回那些牌 —— 那道查询的第一条守卫是
    /// 「本卡 <c>location</c> ∈ 场上（5/6/7）」。
    /// </para>
    ///
    /// <para>
    /// 曾经是在 <c>FireDestroyTriggers</c> 里调的，那时牌早已标了 <c>Destroyed</c>、
    /// <c>Loc</c> 也变成弃牌堆，于是查询恒空、撤销静默失效：加成永久留在左邻身上
    /// （光环比没有还糟，因为它再也撤不掉）。所以这里同样按客户端守卫裁掉
    /// 「本来就不在场上」的牌（手牌/牌库里的 order 被丢弃时不该走这个事件）。
    /// </para>
    /// </summary>
    /// <param name="newLocation">离场去向（客户端 <c>ECardLocationEnum</c>，8 = 弃牌堆）。</param>
    /// <param name="leaveMethod">
    /// 对齐 <c>EOnLeavePlayMethod</c>：1 = OnDestroyed。本方法只服务销毁路径 ——
    /// 「是不是战斗致死」由 <c>destroyedInCombat</c> 等载荷传达，不走这个枚举。
    /// </param>
    internal void FireBareLeaveBoardOrOwner(Card c, int newLocation = 8, int leaveMethod = 1)
    {
        if (Host is null || c is null) return;
        if (!c.OnFrontline && c.Loc != Loc.Board) return;   // 不在场上 → 客户端也会提前退出
        Host.CardEvent("ExecuteOnBeforeLeaveBoardOrOwnerEvents", Val.Of(c.InstanceId), Val.Of(newLocation),
            Val.Of(EngineHost.ClientLocation(c)), Val.Of(leaveMethod));
    }

    private void AfterLeaveBoard(Card c, int destination, int oldLocation)
    {
        Host?.CardEvent("ExecuteOnAfterLeaveBoardOrOwnerEvents", Val.Of(c.InstanceId),
            Val.Of(destination), Val.Of(oldLocation));
    }

    internal void FireFrontlineChanged(Card c, Side before)
        => Fire(Trigger.OnFrontlineOwnershipChange, c, p => p.SetInt("oldSide", (int)before)
            .SetInt("newSide", (int)S.FrontlineOwner));

    internal void FireMoveToFrontlineTriggers(Card c, bool forceMove, int cost)
    {
        if (Host != null) Host.CardEvent("ExecuteOnMoveToFrontlineCardEffects", CardRef(c), Val.Of(forceMove), Val.Of(cost));
        else Fire(Trigger.OnOtherCardMoveToFrontline, c);
    }

    internal void FireMoveFromFrontlineTriggers(Card c)
    {
        if (Host != null) Host.CardEvent("ExecuteOnCardMoveFromFrontline", CardRef(c));
        else Fire(Trigger.OnOtherCardMoveFromFrontline, c);
    }

    internal void FireLocationMovedTriggers(Card c, int from)
    {
        if (Host != null) Host.CardEvent("ExecuteOnCardLocationMoved", Val.Of(c.InstanceId), Val.Of(from),
            Val.Of(EngineHost.ClientLocation(c)), Val.False, Val.Of(0));
        else Fire(Trigger.OnOtherCardLocationMoved, c);
    }

    internal void FireAttackChangedTriggers(Card c)
    {
        Fire(Trigger.OnAfterOtherCardChangeAttack, c);
    }

    internal void FireDefenseChangedTriggers(Card c)
    {
        Fire(Trigger.OnAfterOtherCardGainDefense, c);
        Fire(Trigger.OnAfterOtherCardDefenseIsSet, c);
    }

    /// <summary>加防前的修正窗口（客户端 ChangeDefense 里的 id=16 / id=17）。</summary>
    internal void FireBeforeGainDefenseTriggers(Card c)
    {
        Fire(Trigger.OnBeforeOtherCardGainDefense, c);
        Fire(Trigger.OnBeforeOtherCardGainDefenseAfterAdd, c);
    }

    internal void FireKreditCostChangedTriggers(Card c)
    {
        Fire(Trigger.OnOtherCardKreditCostChanged, c);
        Fire(Trigger.OnAfterOtherCardOperactionCostChanged, c);
    }

    /// <summary>移动端选择目标时的可被选判定（客户端 CanOtherCardBeTargetted）。</summary>
    internal void FireCanBeTargettedTriggers(Card c) => Fire(Trigger.CanOtherCardBeTargetted, c);

    /// <summary>攻击中途换目标（客户端 AttackCard 里的 id=30）。</summary>
    internal void FireAttackSwitchTargetTriggers(Card c) => Fire(Trigger.OnOtherCardAttackSwitchTarget, c);

    /// <summary>操作费用 buff 被重置（客户端 ChangeOperationCost 里的 id=9）。</summary>
    internal void FireOperactionCostBuffsResetTriggers(Card c) => Fire(Trigger.OnAfterOtherCardOperactionCostBuffsReset, c);

    // ===================== 状态位 =====================

    internal void FireSuppressTriggers(Card c)
    {
        Fire(Trigger.OnOtherCardSuppressed, c);
        Fire(Trigger.OnAfterOtherCardSuppressed, c);
    }

    // 写成显式分支而不是 Fire(pinned ? A : B)：审计是静态扫 Fire(Trigger.X) 字面量，
    // 三元表达式它看不见，会把这两个触发点误报成「从不触发」。
    internal void FirePinTriggers(Card c, bool pinned)
    {
        if (pinned) Fire(Trigger.OnOtherUnitPinned, c);
        else Fire(Trigger.OnOtherUnitUnPinned, c);
    }

    internal void FireVeteranTriggers(Card c) => Fire(Trigger.OnOtherCardBecomingVeteran, c);

    internal void FireRevealTriggers(Card c)
    {
        Fire(Trigger.OnOtherCardRevealed, c);
        if (c.Has(Kw.Covert)) Fire(Trigger.OnOtherCovertCardSpawned, c);
    }

    internal void FireRepairTriggers(Card c)
    {
        Fire(Trigger.OnBeforeFullyRepaired, c);
        Fire(Trigger.OnOtherCardFullyRepaired, c);
    }

    internal void FireSmokescreenLossTriggers(Card c) => Fire(Trigger.OnOtherCardLoseSmokescreen, c);

    internal void FireResetTriggers(Card c) => Fire(Trigger.OnOtherCardReset, c);

    internal void FireConvertTriggers(Card c) => Fire(Trigger.OnOtherCardConverted, c);

    internal void FireRetreatTriggers(Card c) => Fire(Trigger.OnOtherCardRetreat, c);

    internal void FireSalvageTriggers(Card c) => Fire(Trigger.OnOtherCardSalvaged, c);

    internal void FireDeckChangedTriggers()
    {
        Fire(Trigger.OnAfterDeckChanged);
        Fire(Trigger.OnDeckShuffled);
    }

    internal void FireCounterMeasureTriggers(Card c) => Fire(Trigger.OnCounterMeasureTriggered, c);

    internal void FireSpawnedInHandTriggers(Card c)
    {
        if (Host != null)
        {
            Host.CardEvent("ExecuteOnSpawnedInHandEvents", Val.Of((int)c.Owner), Val.Of(c.InstanceId));
            return;
        }
        Fire(Trigger.OnOtherCardSpawnedInHand, c, p => p.SetInt("spawnedCardID", c.InstanceId).SetInt("spawnedSide", (int)c.Owner));
    }

    internal void FireDrawnTriggers(Card c, bool startOfTurn)
    {
        if (Host != null)
        {
            Host.CardEvent("ExecuteOnDrawnFromDeck", Val.Of(c.InstanceId), Val.Of((int)c.Owner),
                Val.Of(startOfTurn), Val.Out(_ => { }));
            return;
        }
        Fire(Trigger.OnOtherCardDrawnFromDeck, c, p => p.SetInt("drawnCardID", c.InstanceId)
            .SetBool("StartOfTurnDraw", startOfTurn).SetInt("drawnSide", (int)c.Owner));
    }

    internal void FireDiscardedTriggers(Card c) => Fire(Trigger.OnOtherCardDiscarded, c);

    internal void FireMovedInHandTriggers(Card c) => Fire(Trigger.OnOtherCardMovedToLocationInHand, c);

    internal void FireAlterCardTriggers(Card c) => Fire(Trigger.OnOtherCardCreatedAlterCard, c);

    internal void FireAbilitiesChangedTriggers(Card c) => Fire(Trigger.OnOtherCardAblitiesChanged, c);

    internal void FireFatigueTriggers() => Fire(Trigger.OnFatigueDamage);

    internal void FireKreditSpentTriggers(Card unit, int amount)
    {
        if (Host != null) Host.CardEvent("ExecuteOnOperationKreditsSpent", CardRef(unit), Val.Of(amount));
        else Fire(Trigger.OnOtherCardOperationKreditSpent, unit);
    }

    internal void FireTargetConfirmTriggers(Card atk, Card def)
    {
        FireAttackSwitchTargetTriggers(atk);
        if (def is not null) FireCanBeTargettedTriggers(def);
    }
}


