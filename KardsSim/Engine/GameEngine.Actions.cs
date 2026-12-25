using KardsSim.Core;
using KardsSim.Effects;
using KardsSim.Kismet;

namespace KardsSim.Engine;

public sealed partial class GameEngine
{
    // 开启时为单位枚举插入位置。旧客户端仍可按默认最右端出牌。
    public bool OfferPlacement { get; set; }

    // ---------- 合法动作 ----------

    /// <summary>枚举当前行动方的全部合法动作。</summary>
    public List<GameAction> LegalActions()
    {
        var res = new List<GameAction>();
        if (S.Done) return res;

        if (OpeningMulligan)
        {
            var n = S.Player(S.Current).Hand.Count;
            var count = 1 << n;
            for (var mask = 0; mask < count; mask++)
                res.Add(new GameAction { Type = ActionType.Mulligan, ChoiceIndex = mask });
            return res;
        }

        // 二段式抉择的第二段：有待决选择时，动作列表里**只剩候选项**。
        // 不返回别的动作是刻意的 —— 选择没结算完，对局不该继续往下走。
        if (Pending is not null)
        {
            for (var i = 0; i < Pending.Options.Count; i++)
                res.Add(new GameAction
                {
                    Type = ActionType.ChooseCard,
                    HandIndex = i,
                    TargetId = Pending.Options[i].CardId,
                    SourceId = Pending.Source?.InstanceId ?? -1,
                });
            return res;
        }

        var me = S.Current;
        var p = S.Player(me);

        // 出牌。每个「目标 × 三选一分支」各产出一个动作 ——
        // 「打谁」「选哪支」都必须是真实决策维度，而不是由引擎替 AI 猜。
        for (var i = 0; i < p.Hand.Count; i++)
        {
            var c = p.Hand[i];
            foreach (var option in PlayOptions(c))
            for (int slot = -1; slot < (OfferPlacement && c.Def.IsOnBoard ? p.Board.Count + 1 : 0); slot++)
                res.Add(new GameAction
                {
                    Type = ActionType.PlayCard, Placement = slot,
                    HandIndex = i, SourceId = c.InstanceId,
                    TargetId = option.First, SecondTargetId = option.Second, ChoiceIndex = option.Choice,
                });
        }

        // 攻击
        foreach (var u in S.UnitsOnBoard(me))
        {
            if (!CanAttack(u)) continue;
            foreach (var t in AttackTargetsFor(u))
                res.Add(new GameAction { Type = ActionType.Attack, SourceId = u.InstanceId, TargetId = t });
        }

        // 移动：只能提议该单位当前真正能走的方向
        foreach (var u in S.UnitsOnBoard(me))
        {
            if (CanMoveToFrontline(u))
                for (int slot = -1; slot < (OfferPlacement ? S.Frontline.Count : 0); slot++)
                    res.Add(new GameAction { Type = ActionType.MoveToFrontline, SourceId = u.InstanceId, Placement = slot });
        }

        res.Add(new GameAction { Type = ActionType.EndTurn });
        return res;
    }

    /// <summary>从手牌部署先放支援线。进军是独立的移动动作。</summary>
    public bool HasRoomFor(Card c) => !c.Def.IsOnBoard || SupportCount(c.Owner) < Rules.MaxSupportUnits;

    /// <summary>
    /// 出这张牌时需要几个「三选一」分支可选（1 = 不需要选）。
    /// 卡池里 48 张 choose-one 卡，每张 2 个分支（cards.json 的 chooseOneCards）。
    /// </summary>
    public int PlayChoiceCount(Card c) => Host == null ? 1 : Math.Max(1, Bridge.EngineHost.ChooseOneCount(c));

    public bool NeedsPlayTarget(Card c) => Host is null ? NeedsDeployTarget(c)
        : c.Def.Flag("selectTargetOnPlayedFromHand") || c.Def.ChoiceTargets.Any(t => t.First);

    public List<int> PlayTargetsFor(Card c) =>
        PlayOptions(c).Select(o => o.First).Where(id => id != -1).Distinct().ToList();

    public bool CanAttack(Card u)
    {
        if (u == null || u.Destroyed || !u.IsUnit) return false;
        if (u.Owner != S.Current) return false;
        if (!CanOperate(u) || Host?.HasPermission(u, "cantAttack") == true) return false;
        if (u.AttacksLeft == 0) return false;
        if (u.Type is not (CardType.Bomber or CardType.Fighter) && Host?.Restricted(u.Owner, 4) == true)
            return false;
        // 移动与攻击默认二选一；坦克与带 CanMoveAndAttackInTheSameTurn 的单位例外。
        // An attack can spend the movement allowance too. Fury still grants the second attack.
        if (u.ClientAttackLeft == null && u.MovedThisTurn && !u.AttackedThisTurn && !CanMoveAndAttackInTheSameTurn(u)) return false;
        // 召唤失调独立于攻击次数。进场后才获得闪击也能行动。
        if (u.SummonedThisTurn && !u.Has(Kw.Blitz)) return false;
        if (CombatPower(u) <= 0) return false;
        // 射程不在这里判。客户端的 not_enough_range 是
        //   defender.location != 7 && attacker.location != 7 && attacker.range < 2
        // —— 只有「双方都不在前线」时才要求射程 ≥ 2。也就是说支援线上的射程 1 单位
        // **照样能打敌方前线的单位**（前线就是挨着的那条线），只是够不到敌方支援线。
        // 这里曾经写死 `if (!u.OnFrontline && u.Range < 2) return false;`，把支援线
        // 射程 1 的单位整条封死（连打前线都被否掉），比客户端严。逐对判定交给
        // 客户端规则库（AttackTargetsFor → ClientCanAttack），不再自己重写一遍。
        return AttackTargetsFor(u).Count > 0;
    }

    /// <summary>
    /// 能否移动到前线。已经在前线的单位不能再「移入」前线。
    /// </summary>
    public bool CanMoveToFrontline(Card u)
    {
        if (!CanMoveAtAll(u)) return false;
        if (u.OnFrontline) return false;
        if (!CanEnterFrontline(u.Owner)) return false;
        return FrontlineCount(u.Owner) < Rules.MaxCardsPerRow;
    }

    /// <summary>普通行动不能退回支援线。卡牌撤退由效果路径结算，不收行动费。</summary>
    public bool CanMoveToSupport(Card u) => false;

    /// <summary>
    /// 这个单位能不能在同一回合里既移动又攻击。
    ///
    /// <para>
    /// 客户端语义（从直译产物读实，两侧对称）：
    /// <c>SetAttackerHasAttacked</c> 攻击时总是扣 <c>attackLeft</c>，
    /// 若本函数为假**再扣一个 <c>movementLeft</c>**；<c>MoveCardToFrontline</c> 移动时总是扣
    /// <c>movementLeft</c>，若为假**把 <c>attackLeft</c> 清 0**。
    /// 也就是：默认「移动与攻击二选一」。
    /// </para>
    ///
    /// <para>
    /// 能两者都做的只有两类：<b>坦克</b>（wiki：「坦克可以在同一回合中移动并攻击，顺序不限」），
    /// 以及卡自己用 <c>CustomName1Add("CanMoveAndAttackInTheSameTurn")</c> 标记过的单位
    /// （卡面文案「can move and attack during the same turn」是例外能力，反证了默认不行）。
    /// </para>
    /// </summary>
    public bool CanMoveAndAttackInTheSameTurn(Card u)
    {
        if (u is null) return false;
        if (u.Type == CardType.Tank) return true;
        return Host is not null && Host.HasMoveAndAttackToken(u);
    }

    private bool CanMoveAtAll(Card u)
    {
        if (u == null || u.Destroyed || !u.IsUnit) return false;
        if (u.Owner != S.Current || !CanOperate(u) || Host?.HasPermission(u, "cantMove") == true) return false;
        if (u.MovesLeft == 0) return false;
        // 已经攻击过就不能再移动（除非这个单位两者都能做）
        if (u.ClientMovementLeft == null && u.AttackedThisTurn && !CanMoveAndAttackInTheSameTurn(u)) return false;
        // 与 CanAttack 同一处例外：Blitz 当回合可以行动。
        // 客户端把这条拆在 CanAttack 的 deployment_sickness 和移动判定里，
        // 引擎集中在这里表述。
        if (u.SummonedThisTurn && !u.Has(Kw.Blitz)) return false;
        return true;
    }

    /// <summary>敌方占据前线不改变远程单位的射程。掩护、烟幕与拦截按所在行检查。</summary>
    public List<int> AttackTargetsFor(Card attacker)
    {
        var res = new List<int>();
        var foe = GameState.Foe(attacker.Owner);
        foreach (var t in S.Frontline)
            if (t.Owner == foe && ClientCanAttack(attacker, t)) res.Add(t.InstanceId);
        if (!attacker.OnFrontline && attacker.Range < Rules.SupportLineAttackRange) return res;
        if (ClientCanAttackHq(attacker)) res.Add(0);
        foreach (var t in S.Player(foe).Board)
            if (ClientCanAttack(attacker, t)) res.Add(t.InstanceId);
        return res;
    }

    /// <summary>
    /// 客户端规则判定的调试出口。设为非 null 时，每次问客户端规则库都会
    /// 回调入参与结果 —— 规则库只回一个字符串原因，没有这个出口就只能靠猜。
    /// 默认 null（零开销）。
    /// </summary>
    public Action<string> Probe;

    /// <summary>
    /// 同 <see cref="ClientCanAttack(Card, Card)"/>，另外给出客户端填的
    /// <c>failReason</c>。
    ///
    /// <para>
    /// 调用约定：<c>{ 接收者, attackerCard, defenderCard, attackerKredits,
    /// currentTurn, out cardsInAttackedLocation, __WorldContext,
    /// out canAttack, out failReason, out reasonParam1 }</c>。
    /// </para>
    ///
    /// <para>
    /// 这个出口是必要的：客户端规则库对「为什么不能打」只回一个字符串，
    /// 而引擎侧看到的只是「目标列表为空」。不把原因透出来，
    /// 排查就只能靠猜 —— Guard 整条不生效那次就是这么被漏过去的。
    /// </para>
    /// </summary>
    public bool ClientCanAttack(Card atk, Card def) => ClientCanAttack(atk, def, out _);

    public bool ClientCanAttack(Card atk, Card def, out string failReason)
    {
        failReason = null;
        if (Host is null) return true;
        var fn = Generated.FnIndex.Find("cardsCheckFunctions", "CanAttack");
        if (fn is null) return true;

        try
        {
            var can = false;
            // cardsInAttackedLocation 是带输入的引用。空数组会漏掉同排战斗机。
            var cardsInLoc = atk.Type == CardType.Bomber
                ? Val.Ref(new KArr((def == null ? S.Opponent(atk.Owner).Board : Row(def)).Where(c => !c.Destroyed).Select(c => Val.Ref(Host.Obj(c)))))
                : Val.Nothing;
            var reason = Val.Nothing;
            var p1 = Val.Nothing;
            Probe?.Invoke($"CanAttack 入参: atk={atk.Id}#{atk.InstanceId} loc={Host.GetMember(Val.Ref(Host.Obj(atk)), "location")} " +
                          $"def={def?.Id}#{def?.InstanceId} loc={(def is null ? "none" : Host.GetMember(Val.Ref(Host.Obj(def)), "location").ToString())} " +
                          $"turn={S.Turn} kredits={S.Player(atk.Owner).Kredits}");
            fn(Host, Val.Nothing, new Val[]
            {
                Val.Ref(Host.Obj(atk)),
                def is null ? Host.CurrentHq(GameState.Foe(atk.Owner)) : Val.Ref(Host.Obj(def)),
                Val.Of(S.Player(atk.Owner).Kredits),
                Val.Of(S.ClientTurn),
                Val.Out(cardsInLoc, v => cardsInLoc = v),
                Val.Nothing,                       // __WorldContext
                Val.Out(v => can = v.AsBool()),
                Val.Out(v => reason = v),
                Val.Out(v => p1 = v),
            });
            Probe?.Invoke($"CanAttack 结果: can={can} reason='{reason.AsStr()}' p1='{p1.AsStr()}'");
            failReason = reason.AsStr();
            return can;
        }
        catch (Exception ex)
        {
            Unhandled.Add($"CanAttack 抛异常: {ex.GetType().Name}: {ex.Message}");
            return true;
        }
    }

    public bool ClientCanAttackHq(Card atk)
    {
        if (!atk.OnFrontline && atk.Range < Rules.SupportLineAttackRange) return false;
        if (Host != null) return ClientCanAttack(atk, null);
        var support = S.Opponent(atk.Owner).Board;
        if (atk.Type == CardType.Bomber && support.Any(c => !c.Destroyed && !c.Covert &&
            c.Type == CardType.Fighter)) return false;
        return atk.Type is CardType.Bomber or CardType.Artillery || !HqIsGuarded(atk.Owner);
    }

    public bool HqIsGuarded(Side attacker)
    {
        var p = S.Opponent(attacker);
        return p.Board.Any(c => GrantsGuard(c) && Math.Abs(c.LocationNumber - p.HqIndex) == 1);
    }

    // ---------- 执行 ----------

    public bool Apply(GameAction a)
    {
        if (S.Done || a == null || Pending != null && a.Type != ActionType.ChooseCard) return false;
        if (OpeningMulligan != (a.Type == ActionType.Mulligan)) return false;
        if (a.Placement < -1 || a.Placement >= 0 && (!OfferPlacement ||
            a.Type is not (ActionType.PlayCard or ActionType.MoveToFrontline))) return false;
        if (a.Type is not (ActionType.PlayCard or ActionType.Mulligan) &&
            (a.SecondTargetId != -1 || a.ChoiceIndex != -1)) return false;
        // 每次动作重置效果调用预算：卡牌逻辑里存在「重试直到成功」的循环，
        // 依赖的数据缺失时会死循环，预算把它变成一次可记账的中断而不是挂死。
        Host?.ResetBudget();
        // 「正在处理一个动作」——客户端规则库用 IsActionProcess 区分
        // 「动作结算中」和「回合/布阵等非动作时刻」，两边的效果时序不同：
        // 例如 MakeVeteran 里 IsActionProcess 为真才**立刻**发 OnBecomingVeteran
        // （打 HQ 3 点），为假则改由事件循环延后发。恒返回 false 会让
        // OnBecomingVeteran 这一步被整个跳过 —— 老兵变了但 HQ 不掉血。
        ActionInProgress = true;
        try
        {
            var ok = a.Type switch
            {
                ActionType.EndTurn => DoEndTurn(),
                ActionType.PlayCard => DoPlayCard(a),
                ActionType.Attack => DoAttack(a),
                ActionType.MoveToFrontline => DoMove(a),
                ActionType.ChooseCard => DoChooseCard(a),
                ActionType.Mulligan => DoMulligan(a),
                _ => false,
            };
            if (ok)
            {
                if (!OpeningMulligan && !S.Done) Host?.ExecuteAutoPlay();
                Steps++;
                UpdateAuras();
                UpdateGuarded();
            }
            return ok;
        }
        finally { ActionInProgress = false; }
    }

    /// <summary>
    /// 是否正在结算一个动作（对应客户端 <c>IsActionProcess</c>）。
    /// 规则库用它决定效果是立刻结算还是延后到事件循环。
    /// </summary>
    public bool ActionInProgress { get; private set; }

    private bool DoMulligan(GameAction a)
    {
        if (!OpeningMulligan || a.HandIndex != -1 || a.ChoiceIndex < 0 ||
            a.SourceId != -1 || a.TargetId != -1 || a.SecondTargetId != -1) return false;
        var p = S.Player(S.Current);
        var handCount = p.Hand.Count;
        if (handCount == 0 || a.ChoiceIndex >= (1 << handCount)) return false;

        // Mulliganed cards remain outside the deck while replacements are drawn.
        var returned = new List<Card>();
        for (var i = handCount - 1; i >= 0; i--)
        {
            if ((a.ChoiceIndex & (1 << i)) == 0) continue;
            var c = p.Hand[i];
            p.Hand.RemoveAt(i);
            c.Loc = Loc.Deck;
            returned.Add(c);
        }
        if (returned.Count > 0) DrawTo(p, returned.Count, opening: true);
        foreach (var c in returned) p.Deck.Add(c);
        if (returned.Count > 0) S.Rng.Shuffle(p.Deck);
        S.Log.Line($"  {p.Side} mulligan replaced={returned.Count}");

        if (S.Current == Side.Left)
        {
            S.Current = Side.Right;
            return true;
        }
        BeginBattleAfterMulligan();
        return true;
    }

    private bool DoEndTurn()
    {
        EndTurn();
        return true;
    }

    /// <summary>
    /// 这张牌打出后会落在哪个**客户端位置枚举**上（5/6=支援线，7=前线，8=弃牌堆）。
    /// 与 <see cref="Bridge.EngineHost.ClientLocation"/> 是同一套编号，两处必须一致。
    /// </summary>
    private int NewClientLocation(Card c)
    {
        if (c.IsOrder || c.Type == CardType.Gotcha) return 8;
        return c.Owner == Side.Left ? 5 : 6;
    }

    private bool DoPlayCard(GameAction a)
    {
        var p = S.Player(S.Current);
        if (a.HandIndex < 0 || a.HandIndex >= p.Hand.Count) return false;
        var c = p.Hand[a.HandIndex];
        if (a.SourceId > 0 && a.SourceId != c.InstanceId) return false;
        if (a.Placement >= 0 && (!c.Def.IsOnBoard || a.Placement > p.Board.Count)) return false;
        var option = new PlayOption(a.TargetId, a.SecondTargetId, a.ChoiceIndex);
        if (!PlayOptions(c).Contains(option)) return false;
        var cost = PlayCost(c);
        StopFurtherActions = EndRequested = false;
        if (a.ChoiceIndex >= 0) Host?.SetChooseOne(c, a.ChoiceIndex);
        Host?.BeginTargets(c, a.TargetId, a.SecondTargetId);

        // 通知蓝图这次落点（"最左/最右手牌"标记）—— 必须在牌离开手牌之前调，
        // 那个函数的守卫是「牌当前还在自己手里」。
        if (Host is not null) Host.NotifyCardLocationChanged(c, NewClientLocation(c));

        p.Hand.RemoveAt(a.HandIndex);
        Spend(p, cost);
        S.Log.Line($"  {S.Current} plays {c.Id} (-{cost}K) {a}");

        // 反制指令（Gotcha）：打出即「激活」。
        //
        // 客户端由 UI 赋 gotchaActivated 的正值（取消激活时写 0），无头模拟里没有 UI，
        // 所以引擎自己激活。激活序号是 activeGotchas 映射的排序键，用单调递增计数器。
        // 不激活的话 IsGotcha / ShouldGotchaTrigger 恒假，50 张反制指令全是死的。
        if (c.Type == CardType.Gotcha && c.GotchaActivated <= 0)
        {
            c.Loc = Loc.Counter;
            p.Counters.Add(c);
            c.GotchaActivated = ++S.NextGotchaOrder;
            S.Log.Line($"    gotcha activated #{c.GotchaActivated}");
        }

        c.ChosenTargetId = a.TargetId;
        c.EnterPlayTurn = S.ClientTurn;

        if (c.IsOrder)
        {
            PlayOrder(c);
            if (c.Def.IsWeather) p.PlayedWeather = c.Id;
        }
        else if (c.Type != CardType.Gotcha)
        {
            c.Loc = Loc.Board;
            c.SummonedThisTurn = true;
            c.EnterPlayTurn = S.ClientTurn;   // 客户端规则库靠它判召唤失调
            c.ResetOperationsForTurn();
            c.OnFrontline = false;
            p.InsertSupport(c, a.Placement);
            AfterBoardChange();
            FireLocationMovedTriggers(c, p.Side == Side.Left ? 3 : 4);
        }

        if (Host != null)
        {
            Host.RecordPlay(c);
            if (c.Type != CardType.Gotcha) Host.PlayCardFromHand(c, a.TargetId, a.SecondTargetId);
            else Host.BeginTargets(c, -1, -1);
        }
        else
        {
            FirePlayTriggers(c);
            if (StopFurtherActions || S.Done) return true;
            FireEnterPlayTriggers(c);
            if (c.Has(Kw.Deployment)) FireTrigger(Trigger.OnDeploymentEffectTriggered, c);
            RunCardEffectLegacy(c, Trigger.NotAvailable);
        }
        if (c.Def.Tags.Contains("subtype.sunny")) p.PlayedSunny = true;
        if (EndRequested && !S.Done) { EndRequested = false; EndTurn(); }
        return true;
    }

    /// <summary>
    /// 把一张单位放到前线。
    /// </summary>
    private bool TryPlaceOnFrontline(Card c, bool forceMove = false, int moveCost = 0, int placement = -1)
    {
        if (!c.IsUnit || c.OnFrontline || c.Destroyed) return false;
        if (!CanEnterFrontline(c.Owner)) return false;
        if (FrontlineCount(c.Owner) >= Rules.MaxCardsPerRow) return false;
        var player = S.Player(c.Owner);
        player.RemoveSupport(c);
        player.Hand.Remove(c);
        c.OnFrontline = true;
        c.Loc = Loc.Frontline;
        if (placement < 0) S.Frontline.Add(c);
        else S.Frontline.Insert(Math.Min(placement, S.Frontline.Count), c);
        var before = S.FrontlineOwner;
        if (S.FrontlineOwner == Side.None) S.FrontlineOwner = c.Owner;
        if (before != S.FrontlineOwner) S.Log.Line($"  frontline owner: {before} -> {S.FrontlineOwner}");
        // 只有归属真的变了才发归属变更：客户端也是在 UpdateFrontlineIfNeeded 里判断的，
        // 无脑发会让「前线归属改变」类卡牌反复触发。
        if (before != S.FrontlineOwner) FireFrontlineChanged(c, before);
        // 编号先排好：事件体会按 locationNumber 找左右邻（光环 / 位置型卡），
        // 编号还停在上一条行里的话读到的是错的位置。
        RenumberRows();
        FireMoveToFrontlineTriggers(c, forceMove, moveCost);
        FireLocationMovedTriggers(c, c.Owner == Side.Left ? 5 : 6);
        LoseSmokescreen(c);
        AfterBoardChange();
        return true;
    }

    private bool DoAttack(GameAction a)
    {
        var atk = S.FindCard(a.SourceId);
        if (!CanAttack(atk)) return false;
        if (!AttackTargetsFor(atk).Contains(a.TargetId)) return false;

        // 目标必须在触发之前解析。OnBeforeOtherCardAttacks 里的触发器可能把目标打掉，
        // 那时攻击已经算消耗掉了——不能回头报「非法动作」，否则合法动作枚举与执行会不一致。
        var def = a.TargetId == 0 ? null : S.FindCard(a.TargetId);

        if (Host != null)
        {
            // AttackCard can switch targets or cancel an attack before it charges the player.
            var defender = def?.InstanceId ?? Host.HqOf(GameState.Foe(atk.Owner)).Id;
            bool success = false;
            Host.CardEvent("AttackCard", Val.Of(atk.InstanceId),
                Val.Out(Val.Of(defender), v => defender = (int)v.AsInt()),
                Val.Out(v => success = v.AsBool()));
            if (success) S.Log.Line($"  {atk.Id} attacks #{defender}");
            return success;
        }

        int cost = PayOperation(atk);
        atk.AttackedThisTurn = true;
        atk.AttackCount++;
        LoseSmokescreen(atk);
        FireAttackStartTriggers(atk, def);
        FireTargetConfirmTriggers(atk, def);
        if (InPlay(atk) && (def == null || InPlay(def)))
        {
            int dealt;
            if (def == null)
            {
                dealt = CombatPower(atk);
                DamageHq(GameState.Foe(atk.Owner), dealt, atk, inCombat: true);
            }
            else
            {
                dealt = Fight(atk, def);
            }
            FireAttackEndTriggers(atk, def, dealt, cost);
        }
        return true;
    }

    private int Fight(Card atk, Card def)
    {
        if (!InPlay(atk) || !InPlay(def)) return 0;

        // 伤害优先用客户端自己的 CalculateDamageDealt（就在转译产物里）：
        // 它带 Shock / 伏击 / 免疫 / 重甲 / 伤害修正触发（id=37），
        // 而引擎手写的 CalculateDamage 这些都没有。拿不到客户端实现时才回退。
        int dmgToDef, dmgToAtk;
        bool defDies, atkDies;
        if (Host is null
            || !Host.TryComputeCombatDamage(atk, def, out dmgToDef, out dmgToAtk, out defDies, out atkDies))
        {
            (dmgToDef, dmgToAtk) = CalculateDamage(atk, def);
            defDies = dmgToDef > 0 && dmgToDef >= def.TotalDefense;
            atkDies = dmgToAtk > 0 && dmgToAtk >= atk.TotalDefense;
        }

        def.DefendedThisTurn = true;
        defDies = dmgToDef >= def.TotalDefense;
        atkDies = dmgToAtk >= atk.TotalDefense;
        S.Log.Line($"  {atk.Id} ({atk.TotalAttack}) attacks {def.Id} ({def.TotalDefense}) cost={dmgToAtk}");
        S.Log.Line($"    => {atk.Id} takes {dmgToAtk}, {def.Id} takes {dmgToDef}");

        if (dmgToDef > 0) def.Defense -= dmgToDef;
        if (dmgToAtk > 0) atk.Defense -= dmgToAtk;

        FireDamageTakenTriggers(atk, def, dmgToDef, true);
        FireDamageTakenTriggers(def, atk, dmgToAtk, true, counter: true);
        // 战斗击杀：killer 与 destroyedInCombat 必须传对。
        // 直译产物里 `if (!destroyedInCombat) return;` 和 `killer.cardID != self.cardID`
        // 是「攻击并摧毁单位后触发」这类效果（如 7. SCHÜTZEN 变老兵）的唯一入口条件。
        if (defDies) DestroyCard(def, killer: atk, inCombat: true, alsoDying: atkDies ? atk : null);
        if (atkDies) DestroyCard(atk, killer: def, inCombat: true);
        return dmgToDef;
    }

    /// <summary>
    /// <b>效果驱动的位移</b>：蓝图侧把一张牌挪走之后（<c>CardLocationMoved</c> →
    /// <c>InjectCardIntoLocation</c> / <c>MoveCardFromBoardToOwnersHand</c> →
    /// <c>SetCardLocationAndLocNumber</c>），让引擎的场面跟着变。
    ///
    /// <para>
    /// 为什么需要：卡牌效果自己挪牌走的是蓝图侧的镜像操作，引擎的列表不会自己变 ——
    /// <c>MakeCardRetreat</c>（KARDS 的「撤退」= 从前线退到支援线，支援线满时才回手牌）
    /// 因此在无头模拟里等于没发生。宿主在 <c>SetCardLocationAndLocNumber</c> 处
    /// 把这个位移接回引擎，这里做实际的状态转移。
    /// </para>
    ///
    /// <para>
    /// <b>范围（只做「撤退」用得到的那几支）</b>：
    /// </para>
    /// <list type="bullet">
    /// <item>前线 → 支援线（5/6，<c>CardLocationMoved</c> 那一支）；</item>
    /// <item>场上 → 场外（3/4 手牌、1/2 牌库、8 弃牌堆；支援线满时回手牌那一支）。</item>
    /// </list>
    /// <para>
    /// 「场外 → 场上」（出牌、生成、效果把牌放上场）不在范围内：那由引擎自己的放置流程
    /// （<c>DoPlayCard</c> / <c>TryPlaceOnFrontline</c>）负责，这里遇到就直接返回 false。
    /// </para>
    ///
    /// <para>蓝图执行撤退与离场时会发送位移和离场通知，这里只更新占位，避免重复触发。
    /// 效果使支援线单位进军时走 <c>TryPlaceOnFrontline</c>，和普通进军共享触发逻辑。</para>
    /// </summary>
    /// <param name="newClientLocation">客户端位置枚举：1/2 牌库、3/4 手牌、5/6 支援线、7 前线、8 弃牌堆。</param>
    public bool ApplyEffectDrivenLocationChange(Card c, int newClientLocation)
    {
        if (c is null || c.Destroyed) return false;
        var onBoard = c.OnFrontline || c.Loc == Loc.Board;
        if (!onBoard) return false;                       // 不在场上 → 交给引擎自己的放置流程

        var p = S.Player(c.Owner);

        // ── 前线 → 支援线（「撤退」的主路径） ─────────────────────────────
        if (newClientLocation is 5 or 6)
        {
            if (!c.OnFrontline) return false;
            if (p.Board.Count >= Rules.MaxSupportUnits)
                return ApplyEffectDrivenLocationChange(c, c.OriginalOwner == Side.Left ? 3 : 4);
            S.Frontline.Remove(c);
            if (S.Frontline.Count == 0) S.FrontlineOwner = Side.None;
            c.OnFrontline = false;
            c.Loc = Loc.Board;
            p.Board.Add(c);
            S.Log.Line($"  {c.Id} retreats to support line (effect)");
            // 裸自事件必须**换行之后**再发，顺序与 DoMove 一致：
            // 位移类事件体的写法是「先全撤自己发的加成，再按*当前*位置的左右邻重加」
            // （见 card_unit_flaming_matilda_anzac 的 OnMoveFromFrontline）。
            // 换行前发的话，它会按旧位置（前线）的左邻重加回来 —— 等于什么也没撤掉。
            RenumberRows();
            // **不补发** OnMoveFromFrontline：蓝图那条路自己会发 ——
            // MoveCardFromBoardToOwnersHand → … → ExecuteOnMoveFromFrontlineCardEffects →
            // 卡的 OnMoveFromFrontline。补一次会让「撤退时做点什么」的效果变成双份。
            //（这条路径上引擎只负责把场面搬到支援线。）
            AfterBoardChange();
            return true;
        }

        // 由效果驱动的进军同样触发进军效果。
        if (newClientLocation is 7) return TryPlaceOnFrontline(c, forceMove: true);
        if (newClientLocation is not (1 or 2 or 3 or 4 or 8)) return false;

        // ── 场上 → 场外：送回手牌 / 洗回牌库 / 丢弃 ──────────────────────
        // 摘出占位 + 归档。
        //
        // **不发任何离场事件**：这条路（MoveCardFromBoardToOwnersHand /
        // CardLocationMoved 的非场上分支）蓝图自己会发 ——
        // ExecuteOnBeforeLeaveBoardOrOwnerEvents（卡的裸 OnLeaveBoardOrOwner +
        // 其他卡的 OnOtherCardLeaveBoardOrOwner）与 ExecuteOnAfterLeaveBoardOrOwnerEvents。
        // 引擎再发一遍就是双份，而且顺序也不对：蓝图那两次是**在引擎改占位之前**跑的
        // （所以卡的离场逻辑问 GetCardsToTheLeft(self) 时牌还在场上），
        // 引擎这里只管把场面搬到目标区。
        if (c.OnFrontline)
        {
            S.Frontline.Remove(c);
            if (S.Frontline.Count == 0) S.FrontlineOwner = Side.None;
        }
        else p.RemoveSupport(c);
        c.OnFrontline = false;

        ClearAuras(c);
        if (newClientLocation is 1 or 2 or 3 or 4)
        {
            c.Owner = c.OriginalOwner;
            p = S.Player(c.Owner);
            if (newClientLocation is 3 or 4 && p.Hand.Count >= Rules.MaxCardsOnHand) newClientLocation = 8;
        }
        switch (newClientLocation)
        {
            case 3 or 4: c.Loc = Loc.Hand; p.Hand.Add(c); S.Log.Line($"    {c.Id} retreats to hand"); break;
            case 1 or 2: c.Loc = Loc.Deck; p.Deck.Add(c); S.Log.Line($"    {c.Id} returns to deck"); break;
            default: c.Loc = Loc.Discard; p.Discard.Add(c); S.Log.Line($"    {c.Id} discarded"); break;
        }

        // 占位变了 → 位置号与掩护状态重算
        AfterBoardChange();
        return true;
    }

    private void LoseSmokescreen(Card c)
    {
        if (!c.Has(Kw.Smokescreen)) return;
        c.Keywords &= ~Kw.Smokescreen;
        FireSmokescreenLossTriggers(c);
    }

    private bool DoMove(GameAction a)
    {
        var u = S.FindCard(a.SourceId);
        if (!CanMoveToFrontline(u) || a.Placement >= S.Frontline.Count) return false;
        if (Host != null)
        {
            int slot = a.Placement < 0 ? S.Frontline.Count : a.Placement;
            Host.CardEvent("MoveCardToFrontline", Val.Of(u.InstanceId), Val.Of(u.InstanceId),
                Val.Of(u.Owner == Side.Left ? 5 : 6), Val.Of(7), Val.Of(slot), Val.Of(slot), Val.False);
            return true;
        }
        int cost = PayOperation(u);
        if (!TryPlaceOnFrontline(u, moveCost: cost, placement: a.Placement)) return false;
        u.MovedThisTurn = true;
        AfterBoardChange();
        return true;
    }

    /// <summary>
    /// 忠实移植客户端 CalculateDamageDealt：
    ///  - 攻击方无法还手（火炮、轰炸机非战斗机/防空、休克）则反击伤害为 0
    ///  - 伤害减去目标的重甲
    ///  - 目标 TotalDefense 归零即摧毁
    /// </summary>
    public (int toDefender, int toAttacker) CalculateDamage(Card atk, Card def)
    {
        var a = CombatPower(atk);
        var d = CombatPower(def);

        // 目标的重甲减免
        a = Math.Max(0, a - Math.Max(0, def.HeavyArmor));

        // 攻击方能否被反击
        var canFightBack = true;
        if (atk.Type == CardType.Artillery) canFightBack = false;
        if (atk.Type == CardType.Bomber && def.Type is not (CardType.Fighter or CardType.Artillery)) canFightBack = false;
        if (!def.CanAct) canFightBack = false;
        if (!canFightBack) d = 0;

        d = Math.Max(0, d - Math.Max(0, atk.HeavyArmor));
        return (a, d);
    }
}

/// <summary>一个具体的动作。TargetId == 0 表示敌方 HQ。</summary>
public sealed class GameAction
{
    public ActionType Type;
    public int SourceId = -1;
    public int TargetId = -1;
    public int SecondTargetId = -1;
    public int HandIndex = -1;
    /// <summary>目标行的物理插入位置（包含总部），-1 表示最右端。</summary>
    public int Placement = -1;
    /// <summary>「三选一」的分支下标；-1 = 这张牌不需要选（或这个动作类型没有选择）。</summary>
    public int ChoiceIndex = -1;

    public override string ToString() => Type switch
    {
        ActionType.EndTurn => "EndTurn",
        ActionType.PlayCard => $"Play(hand={HandIndex}"
            + (TargetId != -1 ? $",target={TargetId}" : "")
                               + (SecondTargetId > 0 ? $",second={SecondTargetId}" : "")
                               + (ChoiceIndex >= 0 ? $",choose={ChoiceIndex}" : "") + ")",
        ActionType.Attack => $"Attack({SourceId}->{(TargetId == 0 ? "HQ" : TargetId.ToString())})",
        ActionType.MoveToFrontline => $"MoveFront({SourceId})",
        ActionType.MoveToSupport => $"MoveSupport({SourceId})",
        ActionType.ChooseCard => $"Choose(#{HandIndex} id={TargetId})",
        ActionType.Mulligan => $"Mulligan(mask={ChoiceIndex})",
        ActionType.UseAbility => $"Ability({SourceId})",
        _ => Type.ToString(),
    };
}
