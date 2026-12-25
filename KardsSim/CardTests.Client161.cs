using KardsSim.Core;
using KardsSim.Engine;
using KardsSim.Kismet;

namespace KardsSim;

public static partial class CardTests
{
    private static void ClientTurnAndDraw()
    {
        var g = Scenario();
        var p = g.S.Left;
        var q = g.S.Right;
        q.Hq = 3;
        Play(g, "h3");
        Check("群伤击毁右总部后立即终局，左方获胜", q.Hq == 0 && g.S.Done &&
            g.S.Winner == Side.Left && g.LegalActions().Count == 0 && g.Host.HqRight.Get("location").AsInt() == 8, "");
        g = Scenario();
        g.S.Left.Hq = g.S.Right.Hq = 4;
        Play(g, "h3");
        Check("同时击毁双方总部采用 1.61 蓝图的左侧客户端判定顺序", g.S.Left.Hq == 0 &&
            g.S.Right.Hq == 0 && g.S.Done && g.S.Winner == Side.Right, "");

        g = Scenario();
        g.S.Right.Hq = 16;
        g.Apply(new() { Type = ActionType.EndTurn });
        g.S.Right.Kredits = 3;
        Play(g, "FD");
        g.DamageHq(Side.Right, 4);
        g.Apply(new() { Type = ActionType.EndTurn });
        Check("旭川联队恢复本方回合初防御，未误用对方或默认值", g.S.Right.Hq == 16 && !g.IsDone, "");

        g = Scenario();
        p = g.S.Left;
        q = g.S.Right;
        var chosen = p.Deck[8];
        var top = p.Deck[0];
        var enemy = q.Deck[0];
        void Specific(Card c) => g.Host.CardEvent("DrawSpecificCardFromDeckBySide",
            Val.Of(0), Val.Of(c.InstanceId), Val.Of((int)Side.Left), Val.False);
        Specific(enemy);
        Specific(chosen);
        Check("指定抽牌只从本方牌库移出指定实例，并保留原牌顶", q.Deck[0] == enemy && p.Deck[0] == top &&
            p.Hand.Single() == chosen && p.Deck.Count == 19 && UniqueZones(g), "");
        g.Apply(g.LegalActions().First(a => a.SourceId == chosen.InstanceId));
        Specific(chosen);
        Check("对已部署单位的过期抽牌请求没有副作用", p.Hand.Count == 0 &&
            p.Board.Single() == chosen && chosen.Loc == Loc.Board && UniqueZones(g), "");
        while (p.Hand.Count < Rules.MaxCardsOnHand) PlaceInHand(g, Side.Left, ByCode("Fm"));
        Specific(top);
        Check("满手时指定抽牌正确移往弃牌区", p.Hand.Count == Rules.MaxCardsOnHand &&
            p.Discard.Contains(top) && p.Deck.Count == 18 && UniqueZones(g), "");
        g.ValidateState();

        g = Scenario();
        p = g.S.Left;
        q = g.S.Right;
        var stolen = p.Deck[0];
        var ids = Val.Nothing;
        g.Host.CardEvent("DrawCardsFromDeckBySide", Val.Of(0), Val.Of((int)Side.Left), Val.Of(1),
            Val.False, Val.True, Val.Out(v => ids = v), Val.Of(0));
        Check("对手从我方牌库抽牌，保留原阵营且回写实例 ID",
            q.Hand.Single() == stolen && stolen.Owner == Side.Right && stolen.OriginalOwner == Side.Left &&
            ids.O is KArr arr && arr.Items.Single().AsInt() == stolen.InstanceId && UniqueZones(g), "");
        g.ValidateState();
        p.Deck.Clear();
        p.Hq = 3;
        g.DrawTo(p, 2);
        Check("连续空抽依次结算 1、2 点疲劳伤害，第二次终局",
            g.IsDone && p.Hq == 0 && p.Fatigue == 2 && g.S.Winner == Side.Right, "");
    }

    private static void ClientSideEffects()
    {
        var g = Scenario();
        var radar = Play(g, "0r");
        var plane = Play(g, "6M");
        const string block = "sideeffect.blockgotcha";
        bool Blocked() => g.Host.HasSideEffect(Side.Left, block) && g.Host.HasSideEffect(Side.Right, block);
        Check("彩云从手牌进入支援线，向双方登记反制限制", Blocked(), plane.Loc.ToString());
        g.Apply(new() { Type = ActionType.EndTurn });
        g.S.Right.Kredits = 24;
        Play(g, "cY");
        Check("彩云在场时雷达警报不会消耗", radar.Loc == Loc.Counter && g.S.Left.Counters.Contains(radar),
            radar.Loc.ToString());
        var tank = g.Muster(Side.Right, ByCode("cY").Id, front: true);
        var air = g.Muster(Side.Right, ByCode("1r").Id);
        Check("支援线彩云免受前线地面单位攻击，仍可被空军攻击",
            !g.ClientCanAttack(tank, plane) && g.ClientCanAttack(air, plane), "");
        var second = g.Muster(Side.Right, ByCode("6M").Id);
        var mute = PlaceInHand(g, Side.Right, ByCode("oh"));
        var suppress = g.LegalActions().FirstOrDefault(a => a.SourceId == mute.InstanceId && a.TargetId == plane.InstanceId);
        Check("压制彩云后地面单位可攻击它",
            suppress != null && g.Apply(suppress) && plane.Suppressed && g.ClientCanAttack(tank, plane), "");
        Play(g, "cY");
        Check("压制其中一架后，另一方的彩云仍阻止反制", Blocked() && radar.Loc == Loc.Counter, "");
        g.DestroyCard(second);
        Check("最后一个有效来源离场，双方恢复反制",
            !g.Host.HasSideEffect(Side.Left, block) && !g.Host.HasSideEffect(Side.Right, block), "");
        Play(g, "cY");
        Check("反制恢复后雷达警报按部署触发，仅消耗一次",
            radar.Loc == Loc.Discard && !g.S.Left.Counters.Contains(radar) &&
            g.S.Left.Discard.Count(c => c == radar) == 1 && g.Host.Unhandled.Count == 0 && g.Unhandled.Count == 0,
            $"radar={radar.Loc}");
        g.ValidateState();
    }

    private static void ClientSelectionAndPlay()
    {
        ClientSideEffects();
        var g = Scenario();
        var p = g.S.Left;
        g.Muster(Side.Left, ByCode("cO").Id);
        var top = p.Deck.Take(2).ToArray();
        Play(g, "4q");
        Check("B-26 使无目标部署抽牌触发两次，手牌顺序和牌顶一致",
            p.Hand.SequenceEqual(top) && p.Deck.Count == 18 && g.Pending == null && UniqueZones(g), "");

        g = Scenario();
        p = g.S.Left;
        var sameTurn = g.Muster(Side.Left, ByCode("xf").Id);
        Play(g, "w3");
        Check("本回合才出现的同阵营单位不能免除羁绊疲劳", p.Hq == 19 && p.Fatigue == 1, "");
        g.Apply(new() { Type = ActionType.EndTurn });
        g.Apply(new() { Type = ActionType.EndTurn });
        foreach (var card in p.Board.ToArray()) g.DestroyCard(card);
        Play(g, "xf");
        Check("回合开始时的羁绊在友军离场后仍有效", p.Hq == 19 && p.Fatigue == 1 && sameTurn.Destroyed, "");

        g = Scenario();
        p = g.S.Left;
        var initial = p.Deck.ToArray();
        g.Muster(Side.Left, ByCode("cO").Id);
        Play(g, "4s");
        Check("占卜保留牌库顶三张同名牌的实例与顺序", g.Pending?.Kind == "Scry" &&
            g.Pending.Options.Select(o => o.CardId).SequenceEqual(initial.Take(3).Select(c => c.InstanceId)), "");
        if (g.Pending?.Kind == "Scry")
        {
            var actions = g.LegalActions();
            Check("选中第二张入手，另外两张按顺序沉底，额外部署重新取候选",
                g.Apply(actions[1]) && p.Hand.Single() == initial[1] &&
                p.Deck.SequenceEqual(initial.Skip(3).Concat([initial[0], initial[2]])) &&
                g.Pending?.Kind == "Scry" && g.Pending.Options[0].CardId == initial[3].InstanceId, "");
            Check("第二次占卜选中正确实例且不再重复触发",
                g.Pending?.Kind == "Scry" && g.Apply(g.LegalActions()[0]) &&
                p.Hand.SequenceEqual([initial[1], initial[3]]) && g.Pending == null &&
                p.Deck.Count == 18 && g.Host.Unhandled.Count == 0 && UniqueZones(g), "");
        }
        g.ValidateState();

        g = Scenario();
        p = g.S.Left;
        var order = PlaceInHand(g, Side.Left, ByCode("gg"));
        var expensive = PlaceInHand(g, Side.Left, ByCode("43"));
        var cheap = PlaceInHand(g, Side.Left, ByCode("xf"));
        Play(g, "tt");
        Check("手牌目标使用卡牌的 IsValidHandTarget，排除指令和费用过高的单位",
            g.Pending?.Kind == "HandTarget" && g.Pending.Options.Count == 1 &&
            g.Pending.Options[0].CardId == cheap.InstanceId && g.Apply(g.LegalActions()[0]) &&
            g.Pending == null && g.PlayCost(cheap) == 0 && g.PlayCost(order) == 2 && g.PlayCost(expensive) == 6, "");
        g = Scenario();
        PlaceInHand(g, Side.Left, ByCode("gg"));
        Play(g, "tt");
        Check("没有符合条件的手牌时不锁死，不产生错误费用改动",
            g.Pending == null && g.S.Left.Hand.Single().KreditCost == 2 &&
            g.Host.Unhandled.Count == 0 && g.Unhandled.Count == 0, string.Join(",", g.Host.Unhandled.Keys));

        g = Scenario();
        p = g.S.Left;
        var normal = p.Deck[0];
        var first = g.S.NewCard(ByCode("Be"), Side.Left);
        var second = g.S.NewCard(ByCode("Be"), Side.Left);
        p.Deck.InsertRange(0, [first, second]);
        var tank = Play(g, "4q");
        Check("抵抗连续自动打出并补牌，钉住友军且不消耗额外动作",
            p.Hq == 18 && p.Kredits == 19 && tank.Pinned && p.Hand.Single() == normal &&
            p.Discard.SequenceEqual([first, second]) && g.Steps == 1 &&
            g.Host.Unhandled.Count == 0 && g.Unhandled.Count == 0, string.Join(",", g.Host.Unhandled.Keys));
        g.ValidateState();

        g = Scenario();
        p = g.S.Left;
        var originalDeck = p.Deck.ToArray();
        var chosenOrder = PlaceInHand(g, Side.Left, ByCode("gg"));
        Play(g, "sy");
        Check("美国卫队只替换牌顶，同名牌实例顺序不变",
            g.Pending?.Kind == "HandTarget" && g.Apply(g.LegalActions()[0]) &&
            p.Deck.Count == originalDeck.Length && p.Deck[0].Id == chosenOrder.Id &&
            p.Deck[0] != chosenOrder && p.Deck.Skip(1).SequenceEqual(originalDeck.Skip(1)) &&
            p.Hand.Single() == chosenOrder && g.Unhandled.Count == 0 && g.Host.Unhandled.Count == 0, "");
        g.ValidateState();

        var middle = p.Deck[4];
        g.Host.Call("ConvertCard", [Val.Ref(g.Host.CardFunctions), g.Host.MakeArray([Val.Of(middle.InstanceId)]),
            Val.Of(chosenOrder.InstanceId), Val.Name(chosenOrder.Id), Val.Of(0), Val.False, Val.Nothing]);
        Check("转换中间实例按原索引放置，保留相邻牌",
            p.Deck.Count == originalDeck.Length && p.Deck[3] == originalDeck[3] &&
            p.Deck[4].Id == chosenOrder.Id && p.Deck[5] == originalDeck[5] && !p.Deck.Contains(middle), "");
        g.ValidateState();

        g = Scenario();
        p = g.S.Left;
        p.Deck.Clear();
        PlaceInHand(g, Side.Left, ByCode("gg"));
        Play(g, "sy");
        int next = g.S.NextCardId;
        Check("美国卫队遇到空牌库时不生成实体、不占用 ID、正常结束选牌",
            g.Pending?.Kind == "HandTarget" && g.Apply(g.LegalActions()[0]) && g.Pending == null &&
            g.S.NextCardId == next && p.Deck.Count == 0 && p.Hand.Count == 1 &&
            g.Host.Unhandled.Count == 0 && g.Unhandled.Count == 0, string.Join(",", g.Unhandled));
        g.ValidateState();

        g = Scenario();
        var infantry = g.Muster(Side.Left, "card_unit_light_infantry", grant: Kw.Blitz);
        int before = g.S.Left.Kredits;
        int paid = infantry.TotalOperationCost;
        Check("步兵进军消耗攻击机会但不虚增攻击历史",
            g.Apply(new() { Type = ActionType.MoveToFrontline, SourceId = infantry.InstanceId }) &&
            infantry.OnFrontline && infantry.MovedThisTurn && !infantry.AttackedThisTurn &&
            infantry.AttackCount == 0 && infantry.Operations == 1 && infantry.AttacksLeft == 0 &&
            g.S.Left.Kredits == before - paid && !g.CanAttack(infantry), "");
        var blitzTank = g.Muster(Side.Left, ByCode("Fm").Id, grant: Kw.Blitz);
        Check("坦克进军再攻击分别计一次操作",
            g.Apply(new() { Type = ActionType.MoveToFrontline, SourceId = blitzTank.InstanceId }) &&
            blitzTank.MovedThisTurn && !blitzTank.AttackedThisTurn && blitzTank.AttacksLeft == 1 &&
            g.Apply(new() { Type = ActionType.Attack, SourceId = blitzTank.InstanceId, TargetId = 0 }) &&
            blitzTank.AttackedThisTurn && blitzTank.AttackCount == 1 && blitzTank.Operations == 2 &&
            blitzTank.AttacksLeft == 0 && g.Host.Unhandled.Count == 0 && g.Unhandled.Count == 0, "");
        g.ValidateState();
        g = Scenario();
        p = g.S.Left;
        var bounce = g.Muster(Side.Left, ByCode("Fm").Id, grant: Kw.Blitz);
        bounce.Attack += 5;
        bounce.BuffDefense = 4;
        bounce.Pinned = true;
        bounce.PinnedTurns = 2;
        var originalID = bounce.InstanceId;
        void Bounce(Card c) => g.Host.CardEvent("MoveUnitFromBoardToOwnersHand",
            Val.Ref(g.Host.Obj(c)), Val.Of(c.InstanceId));
        Bounce(bounce);
        Check("回手按蓝图保留实体，恢复原始攻防和状态",
            p.Hand.SingleOrDefault() == bounce && bounce.InstanceId == originalID && bounce.Loc == Loc.Hand &&
            !bounce.Pinned && bounce.PinnedTurns == 0 && bounce.TotalDefense == bounce.Def.Defense &&
            bounce.TotalAttack == bounce.Def.Attack && g.Host.Unhandled.Count == 0, string.Join(",",g.Host.Unhandled.Keys));
        var deckBefore = p.Deck.ToArray();
        g.Host.CardEvent("MoveCardToTopOfOwnersDeck", Val.Of(originalID), Val.Of(originalID), Val.Of(2), Val.Nothing);
        Check("指定深度回牌库不复制实体，保持其余牌顺序",
            !p.Hand.Contains(bounce) && p.Deck[2] == bounce && bounce.Loc == Loc.Deck &&
            p.Deck.Where(c => c != bounce).SequenceEqual(deckBefore) && g.Host.Unhandled.Count == 0, string.Join(",",g.Host.Unhandled.Keys));
        g.ValidateState();
        for (int i = 0; i < Rules.MaxCardsOnHand; i++) PlaceInHand(g, Side.Left, ByCode("gg"));
        var overflow = g.Muster(Side.Left, ByCode("Fm").Id);
        Bounce(overflow);
        Check("回手时手牌已满，送入弃牌区且不视作被摧毁", overflow.Loc == Loc.Discard &&
            !overflow.Destroyed && p.Discard.Contains(overflow) && p.Hand.Count == Rules.MaxCardsOnHand, "");
        g.ValidateState();

        g = Scenario();
        var recipient = g.Muster(Side.Left, ByCode("Fm").Id);
        var giverA = g.Muster(Side.Left, "card_unit_light_infantry");
        var giverB = g.Muster(Side.Left, "card_unit_light_infantry");
        void Give(Card giver) => g.Host.CardEvent("CustomAbilityAdd",
            Val.Of("cantAttack"), Val.Of(recipient.InstanceId), Val.Of(giver.InstanceId),
            Val.True, Val.False, Val.False, Val.Nothing);
        void Take(Card giver) => g.Host.CardEvent("CustomAbilityRemove",
            Val.Of("cantAttack"), Val.Of(recipient.InstanceId), Val.Of(giver.InstanceId), Val.False, Val.Nothing);
        Give(giverA);
        Give(giverB);
        Give(giverB);
        Take(giverA);
        Check("自定义能力按授予者登记，移除一方保留另一方",
            !g.Host.HasPermission(recipient, "cantAttack", giverA.InstanceId) &&
            g.Host.HasPermission(recipient, "cantAttack", giverB.InstanceId) &&
            g.Host.HasPermission(recipient, "cantAttack"), string.Join(",",g.Host.Unhandled.Keys));
        Take(giverB);
        Check("同一授予者不重复登记，移除最后一方后解除限制",
            !g.Host.HasPermission(recipient, "cantAttack") && g.Host.Unhandled.Count == 0, string.Join(",",g.Host.Unhandled.Keys));
        g.ValidateState();

        g = Scenario();
        var allowed = g.Muster(Side.Left, "card_unit_infantry_regiment_36");
        var blocked = g.Muster(Side.Left, "card_unit_raaf_walrus");
        List<int> EndListeners()
        {
            var ids = new List<int>();
            g.Host.CardEvent("FetchAllCardsWithEventTrigger", Val.Of((int)Trigger.OnEndOfTurn),
                Val.Out(v => { if (v.O is KArr arr) foreach (var x in arr.Items)
                    if (x.O is KObj obj) ids.Add(obj.Id); }));
            return ids;
        }
        var beforeMute = EndListeners();
        allowed.Suppressed = blocked.Suppressed = true;
        var afterMute = EndListeners();
        Check("压制后只保留蓝图允许的回合结束监听",
            beforeMute.Contains(allowed.InstanceId) && beforeMute.Contains(blocked.InstanceId) &&
            afterMute.Contains(allowed.InstanceId) && !afterMute.Contains(blocked.InstanceId),
            $"before={string.Join(",",beforeMute)} after={string.Join(",",afterMute)}");
        g.ValidateState();

        g = Scenario();
        p = g.S.Left;
        var scout = Play(g, "aX");
        g.Apply(new() { Type = ActionType.EndTurn });
        g.Apply(new() { Type = ActionType.EndTurn });
        Check("E7K 出场隐蔽，仅向敌方隐藏，未触发揭示增益",
            scout.Covert && !scout.IsRevealed && Ai.Encoder.Concealed(scout, Side.Right)
            && !Ai.Encoder.Concealed(scout, Side.Left) && scout.TotalAttack == 1, $"attack={scout.TotalAttack}");
        var strike = g.Apply(new() { Type = ActionType.Attack, SourceId = scout.InstanceId, TargetId = 0 });
        Check("E7K 己方回合攻击先揭示，再以 3 攻结算伤害",
            strike && scout.IsRevealed && !scout.Covert && !Ai.Encoder.Concealed(scout, Side.Right)
            && scout.TotalAttack == 3 && g.S.Right.Hq == 17 && g.Host.Unhandled.Count == 0,
            $"attack={scout.TotalAttack} hq={g.S.Right.Hq} revealed={scout.IsRevealed}");
        g.ValidateState();

        g = Scenario();
        var legion = g.Muster(Side.Left, ByCode("iG").Id);
        PlaceInHand(g, Side.Right, ByCode("1r"));
        Play(g, "jP");
        Check("情报牌经 CardPlayedFromHand 通知军团并获得 +1/+1",
            legion.TotalAttack == 3 && legion.TotalDefense == 3 && g.Host.Unhandled.Count == 0,
            $"legion={legion.TotalAttack}/{legion.TotalDefense}");
        g.ValidateState();

        g = Scenario();
        var brigade = g.Muster(Side.Right, ByCode("DG").Id);
        var lastInHand = PlaceInHand(g, Side.Right, ByCode("1r"));
        Play(g, "0l");
        Check("军情五处将敌方最后一张手牌移回牌库，触发第七旅老兵并抽两张牌",
            brigade.Veteran && g.S.Right.Hand.Count == 2 && g.S.Right.Hand.Contains(lastInHand)
            && g.Host.Unhandled.Count == 0 && g.Unhandled.Count == 0,
            $"veteran={brigade.Veteran} hand={g.S.Right.Hand.Count}");
        g.ValidateState();

        g = Scenario();
        p = g.S.Left;
        p.KreditSlots = 2;
        var large = PlaceInHand(g, Side.Left, ByCode("1N"));
        large.KreditCost = 4;
        var printedCost = -1;
        g.Host.Call("GetStaticKredits", new[] { Val.Ref(g.Host.Obj(large)), Val.Of(large.Id),
            Val.Out(v => printedCost = (int)v.AsInt()) });
        Check("GetStaticKredits 读取牌库原始费用，手牌现价不变",
            printedCost == 6 && g.PlayCost(large) == 4, $"base={printedCost}, current={g.PlayCost(large)}");

        // bW (Expansion1) 与卡面有出入。单一候选隔离随机选择，按交付的两段蓝图核对：
        // ExecuteUbergraph 0x04AE/0x02BE 传正槽数及类型 1，ChangeKreditCost 0x0495 相加。
        var discount = PlaceInHand(g, Side.Left, ByCode("bW"));
        var reduce = g.LegalActions().FirstOrDefault(a => a.SourceId == discount.InstanceId);
        Check("bW 复现交付蓝图费用分支（与卡面方向相反，待实机核实）",
            reduce != null && g.Apply(reduce) && g.PlayCost(large) == 6 &&
            g.Host.Unhandled.Count == 0 && g.Unhandled.Count == 0,
            $"before=4 slots=2 after={g.PlayCost(large)} missing={string.Join(",",g.Host.Unhandled.Keys)}");
        g.ValidateState();

        g = Scenario();
        var names = Val.Ref(new KArr([Val.Name("card_event_sunny1_blue_sky"), Val.Name("card_event_rain1_mist")]));
        bool Has(string id) => g.Host.Call("Set_Contains", [Val.Ref("BlueprintSetLibrary"), names, Val.Name(id)]).AsBool();
        Check("蓝图集合按名称查找，普通卡不会命中天气标记", Has("card_event_rain1_mist") && !Has("card_event_overcast"), "");
    }
}
