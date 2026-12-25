using System.Text.Json;
using KardsSim.Ai;
using KardsSim.Bridge;
using KardsSim.Core;
using KardsSim.Engine;
using KardsSim.Kismet;

namespace KardsSim;

public static partial class CardTests
{
    private static CardDef ByCode(string code) => CardDb.Get(DeckCode.Table[code][0]);

    private static GameEngine Scenario(int credits = 24)
    {
        var deck = string.Join(",", Enumerable.Repeat("card_unit_panzer_token", 24));
        var g = new GameEngine(1208, deck, deck);
        g.S.Left.Hand.Clear();
        g.S.Right.Hand.Clear();
        g.S.Left.Kredits = credits;
        return g;
    }

    private static Card Play(GameEngine g, string code, int choice = -1)
    {
        var c = PlaceInHand(g, g.S.Current, ByCode(code));
        var a = g.LegalActions().FirstOrDefault(x => x.SourceId == c.InstanceId && x.ChoiceIndex == choice);
        if (a == null || !g.Apply(a)) throw new InvalidOperationException($"无法打出 {c.Id} 分支 {choice}");
        return c;
    }

    private static void ExpansionRegression()
    {
        var all = CardDb.All;
        var cards = all.Where(d => d.CardSet == "CallToArms" && !d.IsLocation).ToList();
        Check("战火号召 95 张，五个主国各 16 张、五个盟国各 3 张",
            cards.Count == 95 && cards.GroupBy(d => d.Faction).Select(g => g.Count()).Order()
                .SequenceEqual(new[] { 3, 3, 3, 3, 3, 16, 16, 16, 16, 16 }), $"{cards.Count}");
        Check("新卡与补入的衍生牌可按大小写精确解码",
            Expansion.Current.New.All(d => DeckCode.Parse($"%%12|{d.Code}").Cards.SingleOrDefault() == d.Id),
            "码表冲突");
        Check("FT 和 md 保留独立 ID，Eb 保留旧候选",
            ByCode("FT") != ByCode("md") && ByCode("Eb").Id == "card_unit_116th_infantry_regiment" &&
            DeckCode.Table["Eb"].Contains("card_unit_yokosuka_e14y_bal"), "覆盖旧映射");
        Check("25 张回归，900 张现役，712 张预备（含 2 张临时禁牌），133 张衍生",
            all.Count(d => d.ReturnSet == "CallToArms" && d.StandardPool) == 25 &&
            all.Count(d => d.StandardPool) == 900 && all.Count(d => d.Disabled) == 2 &&
            all.Where(d => d.Disabled).All(d => d.Pool == "reserve") &&
            all.Count(d => d.Pool == "reserve") == 712 && all.Count(d => d.Pool == "derived") == 133,
            string.Join(",", all.GroupBy(x => x.Pool).Select(xs => $"{xs.Key}={xs.Count()}")));
        Check("随机牌库只来自现役可用牌",
            Enumerable.Range(1, 20).All(i => DeckLists.Resolve(null, Side.Left, new Rng(i)).All(id => CardDb.Get(id).StandardPool)), "");
        Check("预备、衍生、禁牌都可审计，禁牌不能开局",
            DeckCode.Parse("%%31|g77kFv").OutOfPool.Count == 3 && Throws(() => new GameEngine(7, "%%31|g77k")), "");
        Check("码表缺牌与未知码分别报告",
            DeckCode.Parse("%%21|0H??") is { Complete: false, MissingCards.Count: 1, UnknownCodes.Count: 1 }, "");
        Check("战火号召费用调整", new[] { "sQ", "DJ", "yV", "zo", "DV" }.Select(k => ByCode(k).Kredits)
            .SequenceEqual(new[] { 8, 5, 3, 1, 1 }), "");

        Check("新卡使用 1.61 蓝图，触发型单位不误报部署，步枪兵团保留冲击",
            cards.All(d => Generated.FnIndex.Assets.ContainsKey(d.Id) && !d.NativeRules) &&
            new[] { "DO", "E3", "ES" }.All(code => !ByCode(code).Keywords.HasFlag(Kw.Deployment)) &&
            ByCode("8F").Keywords.HasFlag(Kw.Shock), "");

        ClientTurnAndDraw();
        ClientSelectionAndPlay();
        MobilizeAndMuster();
        ReturnAndBalance();
        ExtraKredits();
        PairedTargets();
        ExpansionInteractions();
        CombatAndCosts();
        HandAndCounters();
        ActivePoolCounters();
        HostArrayAndTag();
        HttpPairRoundTrip();
        ExerciseExpansion(cards, "95 张战火号召新牌");
        ExerciseExpansion(Expansion.Current.New.Where(r => r.Set == "OceaniaStorm")
            .Select(r => ByCode(r.Code)), "补入的前版牌");
    }

    private static bool UniqueZones(GameEngine g) =>
        g.S.AllCards().GroupBy(c => c.InstanceId).All(group => group.Count() == 1) &&
        g.S.Frontline.Count <= 5 && g.S.Frontline.All(c => c.Owner == g.S.FrontlineOwner && c.OnFrontline && c.Loc == Loc.Frontline) &&
        new[] { g.S.Left, g.S.Right }.All(p => p.Board.Count <= Rules.MaxSupportUnits && p.HqIndex >= 0 && p.HqIndex <= p.Board.Count &&
            p.Board.All(c => c.Owner == p.Side && c.Loc == Loc.Board && !c.OnFrontline) &&
            p.Hand.Count <= Rules.MaxCardsOnHand && p.Hand.All(c => c.Loc == Loc.Hand));

    private static void MobilizeAndMuster()
    {
        var g = Scenario();
        var p = g.S.Left;
        Play(g, "EP");
        Check("召集两支有动员的中立部队，手牌没有重复实例", p.Hand.Count == 0 &&
            p.Board.Count == 2 && p.Board.All(c => c.Has(Kw.Mobilize)) && UniqueZones(g), "");
        g.Apply(new() { Type = ActionType.EndTurn });
        g.Apply(new() { Type = ActionType.EndTurn });
        var choices = g.LegalActions();
        int afterDraw = p.Deck.Count;
        Check("按蓝图在动员前抽牌", p.Hand.Count == 1 && p.Hand[0].Def == ByCode("Fm") && afterDraw == 19, "");
        Check("动员三选一，不能跳过或用错误实例确认",
            g.Pending?.Kind == "Mobilize" && choices.Count == 3 && choices.All(a => a.Type == ActionType.ChooseCard)
            && !g.Apply(new() { Type = ActionType.EndTurn }) &&
            !g.Apply(new() { Type = ActionType.ChooseCard, HandIndex = 0, TargetId = 1234 }), "");
        var original = g.Pending?.Source;
        Check("两次动员依次独立结算", g.Apply(choices[0]) && g.Pending?.Source != original &&
            g.Apply(g.LegalActions()[2]) && g.Pending == null && p.Hand.Any(x => x.Def == ByCode("Fv")) &&
            p.Hand.Any(x => x.Def == ByCode("Fx")) && p.Board.All(c => !c.Has(Kw.Mobilize)), "");
        Check("动员选择不会再次触发常规抽牌", p.Hand.Count == 3 && p.Hand[0].Def == ByCode("Fm") &&
            p.Deck.Count == afterDraw, "");
        g.Apply(new() { Type = ActionType.EndTurn });
        g.Apply(new() { Type = ActionType.EndTurn });
        Check("消耗的动员不在下一轮重复", g.Pending == null, "");

        g = Scenario();
        p = g.S.Left;
        Play(g, "EP");
        g.DestroyCard(p.Board[0]);
        while (p.Hand.Count < 9) PlaceInHand(g, Side.Left, ByCode("Fm"));
        g.Apply(new() { Type = ActionType.EndTurn });
        g.Apply(new() { Type = ActionType.EndTurn });
        Check("阵亡单位不动员，满手牌不会溢出", g.Apply(g.LegalActions()[1]) && g.Pending == null &&
            p.Hand.Count == 9 && p.Discard.Any(c => c.Def == ByCode("Fw")) && UniqueZones(g), "");
        var summoned = g.Muster(Side.Left, ByCode("Ff").Id);
        Check("满手牌仍可召集，跳过部署", summoned != null && p.Board.Count == 2 && p.Hand.Count == 9, "");
        g.Muster(Side.Left, ByCode("Fm").Id, front: true);
        Check("前线归属和行上限", g.Muster(Side.Right, ByCode("Fm").Id, front: true) == null &&
            Enumerable.Range(0, 4).Count(_ => g.Muster(Side.Left, ByCode("Fm").Id) != null) == 2 && p.Board.Count == 4 && UniqueZones(g), "");
    }

    private static void ReturnAndBalance()
    {
        var g = Scenario();
        var first = Play(g, "10");
        Play(g, "Fw");
        Play(g, "Fv");
        Check("第 1 空降师只响应本回合首张中立牌", first.TotalAttack == 2 && first.TotalDefense == 2 &&
            first.TotalOperationCost == 3, "");

        g = Scenario();
        var chaffee = Play(g, "cY");
        Check("霞飞部署时没有前线，随后进军不再复制", g.Apply(new() {
            Type = ActionType.MoveToFrontline, SourceId = chaffee.InstanceId }) && g.S.Left.Board.Count == 0, "");
        Play(g, "cY");
        Check("已有前线时部署霞飞仅召集一次", g.S.Left.Board.Count == 2 &&
            g.S.Left.Board.All(u => u.Def == ByCode("cY") && u.Has(Kw.Blitz)), "");

        g = Scenario();
        var plane = Play(g, "jb");
        g.SetSlots(Side.Left, g.S.Left.KreditSlots + 1);
        Check("额外加槽召集闪击地狱俯冲者，原单位不获得闪击", g.S.Left.Board.Count == 2 &&
            !plane.Has(Kw.Blitz) && g.S.Left.Board[1].Has(Kw.Blitz) && g.S.Left.Hand.Count == 0, "");

        g = Scenario();
        Play(g, "jF");
        var shot = PlaceInHand(g, Side.Left, ByCode("Fs"));
        g.Apply(g.LegalActions().Single(a => a.SourceId == shot.InstanceId && a.TargetId == 0));
        Check("基弗突击队在总部增防后额外打一点，敌场空时命中总部",
            g.S.Right.Hq == 17 && g.S.Left.Hq == 22, "");
        var discounted = g.SpawnByName(Side.Left, ByCode("Fs").Id);
        int before = g.S.Left.Kredits;
        Check("红海舰队在己方总部领先时从展示到扣款均为 1 费",
            g.PlayCost(discounted) == 1 && g.Apply(g.LegalActions().Single(a =>
                a.SourceId == discounted.InstanceId && a.TargetId == 0)) && g.S.Left.Kredits == before - 1, "");

        g = Scenario();
        var bomber = g.Muster(Side.Left, ByCode("Fy").Id);
        Play(g, "Do");
        Play(g, "zo");
        Check("晴天后逆光攻击只加一点攻击并降低行动费", bomber.Attack == 5 &&
            bomber.TotalOperationCost == 1 && g.S.Left.PlayedSunny, "");
        g.Apply(new() { Type = ActionType.EndTurn });
        g.Apply(new() { Type = ActionType.EndTurn });
        Play(g, "zo");
        Check("晴天判定每回合重置", bomber.Attack == 5 && bomber.TotalOperationCost == 0 &&
            !g.S.Left.PlayedSunny, "");

        g = Scenario();
        var wasFront = g.Muster(Side.Right, ByCode("Fw").Id, front: true);
        var wasSupport = g.Muster(Side.Right, ByCode("Fv").Id);
        Play(g, "DV");
        var routed = g.S.Left.Board.Single();
        Check("溃军按当时的敌军数量强化且有闪击", routed.TotalAttack == routed.Def.Attack + 2 &&
            routed.TotalDefense == routed.Def.Defense + 2 && routed.Has(Kw.Blitz), "");
        var repel = PlaceInHand(g, Side.Left, ByCode("DJ"));
        PlaceInHand(g, Side.Left, ByCode("Fk"));
        Check("击退敌军来自非最右手牌时先撤退再交回合",
            g.Apply(g.LegalActions().Single(a => a.SourceId == repel.InstanceId)) &&
            g.S.Current == Side.Right && g.S.Frontline.Count == 0 && g.S.Right.Board.Single() == wasFront &&
            g.S.Right.Hand.Contains(wasSupport) && UniqueZones(g), "");
        g = Scenario();
        wasFront = g.Muster(Side.Right, ByCode("Fw").Id, front: true);
        Play(g, "DJ");
        Check("击退敌军从最右手牌打出，撤退后保留回合", g.S.Current == Side.Left &&
            g.S.Right.Board.Single() == wasFront && g.S.FrontlineOwner == Side.None, "");
    }

    private static void ExtraKredits()
    {
        foreach (var spare in new[] { false, true })
        {
            var g = Scenario(spare ? 2 : 1);
            var fighter = g.Muster(Side.Left, ByCode("6I").Id);
            var bomber = g.Muster(Side.Left, ByCode("Fy").Id);
            var card = PlaceInHand(g, Side.Left, ByCode("Et"));
            var action = g.LegalActions().Single(a => a.SourceId == card.InstanceId);
            Check($"战轰协同按余款确定第二目标与实际扣款（余款 {(spare ? 1 : 0)}）",
                action.TargetId == fighter.InstanceId && action.SecondTargetId == (spare ? bomber.InstanceId : -1) &&
                g.Apply(action) && g.S.Left.Kredits == 0 && fighter.Attack == fighter.Def.Attack + 1 &&
                bomber.Attack == bomber.Def.Attack + (spare ? 2 : 0), "");

            g = Scenario(spare ? 8 : 7);
            var ally = g.Muster(Side.Left, ByCode("Fv").Id);
            var foe = g.Muster(Side.Right, ByCode("Fx").Id);
            var small = g.Muster(Side.Right, ByCode("Fw").Id);
            card = PlaceInHand(g, Side.Left, ByCode("Eu"));
            var actions = g.LegalActions().Where(a => a.SourceId == card.InstanceId).ToList();
            Check($"阿兹特克之鹰按余款选择单体或全体（余款 {(spare ? 3 : 2)}）",
                actions.Count == 2 && actions.Select(a => a.TargetId).ToHashSet().SetEquals([ally.InstanceId, foe.InstanceId]) &&
                g.Apply(actions[0]) && g.S.Left.Kredits == (spare ? 0 : 2) && !small.Destroyed &&
                new[] { ally, foe }.All(u => u.Destroyed == (spare || u.InstanceId == actions[0].TargetId)) &&
                g.S.AllOnBoard().Count() == (spare ? 1 : 2) && UniqueZones(g), "");
        }
    }

    private static void PairedTargets()
    {
        var g = Scenario();
        var p = g.S.Left;
        var a = g.Muster(Side.Left, ByCode("Fx").Id);
        var b = g.Muster(Side.Left, ByCode("Fm").Id);
        var enemy = g.Muster(Side.Right, ByCode("Fv").Id);
        for (int i = 0; i < 8; i++) PlaceInHand(g, Side.Left, ByCode("F0"));
        var c = PlaceInHand(g, Side.Left, ByCode("EW"));
        var legal = g.LegalActions();
        var (mask, actions) = Encoder.Mask(g);
        Check("第九张手牌和有序双目标的动作下标唯一，旧 EndTurn 下标保留",
            actions.Count == legal.Count && mask.Count(x => x != 0) == legal.Count &&
            legal.Count(x => x.SourceId == c.InstanceId) == 2 && Encoder.EndTurnIndex == 290, $"{legal.Count}/{actions.Count}");
        var move = legal.First(x => x.SourceId == c.InstanceId && x.TargetId == a.InstanceId);
        move.SecondTargetId = move.TargetId;
        bool rejected = !g.Apply(move);
        move.SecondTargetId = enemy.InstanceId;
        Check("重复或阵营错误的目标均在扣费前拒绝", rejected && !g.Apply(move) &&
            p.Kredits == 24 && p.Hand.Count == 9 && a.Attack == 4, "");
        move.SecondTargetId = b.InstanceId;
        a.KreditCost = 8; // 两张牌原费用相同，单独设一个可辨别的数值。
        (int, int, int, int) Stats(Card c) => (c.TotalAttack, c.TotalDefense, c.TotalOperationCost, g.PlayCost(c));
        var beforeA = Stats(a);
        var beforeB = Stats(b);
        Check("两友军交换攻击、防御、行动费和出牌费", g.Apply(move) &&
            Stats(a) == beforeB && Stats(b) == beforeA && p.Kredits == 17, "");
        var strike = g.LegalActions().First(x => x.Type == ActionType.PlayCard && x.ChoiceIndex == 1 &&
            x.TargetId == b.InstanceId && x.SecondTargetId == enemy.InstanceId);
        Check("同一指令的单目标与双目标分支", g.LegalActions().Any(x => x.ChoiceIndex == 0 && x.SecondTargetId == -1) &&
            g.Apply(strike) && b.Defense == 2 && enemy.Defense == 2, "");
        g = Scenario();
        a = g.Muster(Side.Left, ByCode("Fm").Id, front: true);
        b = g.Muster(Side.Right, ByCode("Fx").Id);
        Play(g, "Es");
        Check("交换控制权，保留原持有者和共享前线", a.Owner == Side.Right && b.Owner == Side.Left &&
            a.OriginalOwner == Side.Left && b.OriginalOwner == Side.Right && g.S.Frontline.Single() == a &&
            g.S.FrontlineOwner == Side.Right && g.S.Left.Board.Single() == b && UniqueZones(g), "");
        Play(g, "sQ");
        Check("交换后回到原持有者牌库顶", g.S.Right.Deck[0] == b && UniqueZones(g), "");
    }

    private static void ExpansionInteractions()
    {
        var g = Scenario(9);
        var rock = Play(g, "Ek");
        Check("进军先付行动费，再支付 6K，伤及敌 HQ",
            g.Apply(new() { Type = ActionType.MoveToFrontline, SourceId = rock.InstanceId }) &&
            g.S.Left.Kredits == 0 && g.S.Left.KreditsSpentThisTurn == 9 && g.S.Right.Hq == 17, "");
        g = Scenario(8);
        rock = Play(g, "Ek");
        Check("余款不足不扣额外费用", g.Apply(new() { Type = ActionType.MoveToFrontline, SourceId = rock.InstanceId })
            && g.S.Left.Kredits == 5 && g.S.Right.Hq == 20, "");
        g = Scenario();
        var tatra = Play(g, "Fo");
        Check("进军回手，两个坦克直接召集到前线", g.Apply(new() { Type = ActionType.MoveToFrontline,
            SourceId = tatra.InstanceId }) && g.S.Left.Hand.Contains(tatra) && g.S.Frontline.Count == 2 &&
            g.S.Frontline.All(c => c.Def == ByCode("Fm")) && UniqueZones(g), "");
        g = Scenario();
        Play(g, "FO");
        Play(g, "Fe");
        var panzer = g.S.Left.Board.Last();
        Check("德军召集增益与进军伤害", panzer.Has(Kw.Blitz) && panzer.Has(Kw.Mobilize) && panzer.Attack == 3 &&
            g.Apply(new() { Type = ActionType.MoveToFrontline, SourceId = panzer.InstanceId }) && g.S.Right.Hq == 18, "");
        g = Scenario();
        Play(g, "zC");
        Check("海军步兵部署给两张手牌", g.S.Left.Board.Count == 1 &&
            g.S.Left.Hand.Select(c => c.Id).SequenceEqual(new[] { "card_unit_light_infantry", "card_event_blast" }), "");
        Play(g, "yV", 1);
        Check("战线抉择分支召集三个强化轻步兵", g.S.Left.Board.Count(c => c.Id == "card_unit_light_infantry" &&
            c.Attack == c.Def.Attack + 1 && c.Defense == c.Def.Defense + 1 && !c.Has(Kw.Blitz)) == 3, "");
        g = Scenario();
        Play(g, "FL");
        Check("日本联合空军光环与闪击", g.S.Left.Board.Count == 2 &&
            g.S.Left.Board.All(u => u.Has(Kw.Blitz) && u.TotalAttack == u.Def.Attack + 1), "");
        g.DestroyCard(g.S.Left.Board.First(u => u.Type == CardType.Bomber));
        var claude = g.S.Left.Board.Single();
        Check("失去轰炸机后撤销光环", claude.TotalAttack == claude.Def.Attack, "");
        g = Scenario();
        var french = Play(g, "gH");
        var flotilla = PlaceInHand(g, Side.Left, ByCode("Fs"));
        Check("意大利指令伤害敌 HQ 并提升己方 HQ，触发法国回归单位增益",
            g.Apply(g.LegalActions().Single(x => x.SourceId == flotilla.InstanceId && x.TargetId == 0)) &&
            g.S.Right.Hq == 18 && g.S.Left.Hq == 22 && french.TotalAttack == 2, "");
        var counter = Play(g, "Er");
        g.Apply(new() { Type = ActionType.EndTurn });
        var attacker = g.Muster(Side.Right, ByCode("Fm").Id, front: true, grant: Kw.Blitz);
        Check("反制不占支援线，攻击前击毁攻击方并消耗一次",
            g.Apply(new() { Type = ActionType.Attack, SourceId = attacker.InstanceId, TargetId = 0 }) &&
            counter.Loc == Loc.Discard && attacker.Destroyed && g.S.Left.Hq == 22 && UniqueZones(g), "");
    }

    private static void CombatAndCosts()
    {
        var g = Scenario(1);
        var tank = g.Muster(Side.Left, ByCode("Fm").Id, grant: Kw.Blitz);
        var attack = new GameAction { Type = ActionType.Attack, SourceId = tank.InstanceId, TargetId = 0 };
        Check("射程一的坦克不能从支援线直击敌 HQ", !g.Apply(attack) && g.S.Left.Kredits == 1, "");
        Check("进军消耗最后一点行动费，无法免费再攻击", g.Apply(new() { Type = ActionType.MoveToFrontline,
            SourceId = tank.InstanceId }) && g.S.Left.Kredits == 0 && !g.CanAttack(tank) &&
            !g.Apply(attack) && g.S.Right.Hq == 20 && tank.AttackCount == 0, "");

        g = Scenario(2);
        var furious = g.Muster(Side.Left, ByCode("EK").Id, front: true, grant: Kw.Blitz);
        var enemy = g.Muster(Side.Right, ByCode("Fx").Id);
        enemy.Pinned = true;
        attack = new GameAction { Type = ActionType.Attack, SourceId = furious.InstanceId, TargetId = enemy.InstanceId };
        Check("奋战可攻击单位两次，每次扣费并按伤害给总部增防",
            g.Apply(attack) && g.Apply(attack) && g.S.Left.Kredits == 0 && g.S.Left.Hq == 22 &&
            enemy.TotalDefense == 2 && furious.AttacksLeft == 0, g.ToString());
        g.S.Left.Kredits = 5;
        Check("奋战第三次攻击仍被拒绝", !g.Apply(attack) && g.S.Left.Kredits == 5, "");

        g = Scenario();
        tank = g.Muster(Side.Left, ByCode("Fm").Id, grant: Kw.Blitz);
        tank.Pinned = true;
        enemy = g.Muster(Side.Right, ByCode("Fx").Id, front: true);
        bool blocked = !g.CanAttack(tank);
        var veteran = g.Muster(Side.Left, ByCode("E2").Id);
        Check("老兵光环允许被压制的友军行动，保留压制状态", blocked && tank.Pinned &&
            g.CanAttack(tank) && tank.TotalAttack == 2, "");
        g.DestroyCard(veteran);
        Check("失去老兵后恢复压制限制", !g.CanAttack(tank) && tank.Pinned, "");

        g = Scenario(2);
        g.Muster(Side.Left, ByCode("Fi").Id);
        tank = g.Muster(Side.Left, ByCode("Fm").Id);
        enemy = g.Muster(Side.Right, ByCode("Fm").Id);
        var force = PlaceInHand(g, Side.Left, ByCode("F8"));
        var fight = g.LegalActions().Single(x => x.SourceId == force.InstanceId && x.TargetId == tank.InstanceId);
        Check("强制战斗跳过常规射程与行动费，先增益再互伤",
            g.Apply(fight) && enemy.Destroyed && tank.TotalAttack == 4 && tank.TotalDefense == 2 &&
            tank.AttackCount == 0 && g.S.Left.Kredits == 0 && UniqueZones(g), "");
    }

    private static void HandAndCounters()
    {
        var g = Scenario(2);
        var top = g.S.Left.Deck[0];
        var spare = PlaceInHand(g, Side.Left, ByCode("Fw"));
        Play(g, "Em");
        Check("额外支付不足时，先抽再由玩家选择回牌库顶的牌",
            g.Pending?.Kind == "HandTarget" && g.Pending.Options.Count == 2 && g.S.Left.Hand.Contains(top) &&
            g.Apply(g.LegalActions().Single(x => x.TargetId == spare.InstanceId)) &&
            g.S.Left.Deck[0] == spare && g.S.Left.Hand.Single() == top && UniqueZones(g), "");

        g = Scenario();
        Play(g, "FI");
        Check("突袭队先发起开发并扣 3 点总部防御，选卡时不重复扣除",
            g.Pending?.Options.Select(x => x.Name).SequenceEqual(
                ["card_unit_2nd_raiding_brigade", "card_unit_demons_of_tanba", "card_unit_giretsu"]) == true &&
            g.S.Left.Hq == 17 && g.Apply(g.LegalActions()[2]) &&
            g.S.Left.Hand.Single().Def == ByCode("FB") && g.S.Left.Hq == 17, "");

        g = Scenario();
        g.Muster(Side.Right, ByCode("EL").Id);
        var first = Play(g, "EP");
        Check("铁背团反制首个敌方指令，照常扣费并进入弃牌堆", first.Loc == Loc.Discard &&
            g.S.Left.Kredits == 24 - first.KreditCost && g.S.Left.Board.Count == 0, "");
        Play(g, "EP");
        Check("本回合第二个指令正常生效", g.S.Left.Board.Count == 2, "");

        g = Scenario();
        var tank = g.Muster(Side.Left, ByCode("Fm").Id, front: true);
        var captive = g.Muster(Side.Right, ByCode("Fx").Id);
        Play(g, "Es");
        Check("旧效果送回手牌时按原持有者归还", g.ApplyEffectDrivenLocationChange(captive, 4) &&
            g.S.Right.Hand.Single() == captive && captive.Owner == Side.Right && tank.Owner == Side.Right &&
            g.S.Frontline.Single() == tank && g.S.FrontlineOwner == Side.Right && UniqueZones(g), "");
    }

    private static void ActivePoolCounters()
    {
        var g = Scenario();
        var radar = Play(g, "0r");
        Play(g, "Fw");
        var p = g.S.Left;
        Check("雷达预警不响应己方部署", radar.Loc == Loc.Counter && p.Board.Count == 1, "");
        g.Apply(new() { Type = ActionType.EndTurn });
        g.S.Right.Kredits = 8;
        Play(g, "cY");
        var plane = p.Board.Last();
        Check("旧反制从新版现役卡池召集相近费用的英国空军",
            p.Board.Count == 2 && plane.Def.StandardPool && plane.Def.Faction == Faction.Britain &&
            plane.Type is CardType.Fighter or CardType.Bomber && plane.Def.Kredits == 3 &&
            radar.Loc == Loc.Discard && radar.GotchaActivated == 0 && p.Counters.Count == 0 &&
            g.Host.Unhandled.Count == 0 && g.Unhandled.Count == 0 && UniqueZones(g),
            $"board={p.Board.Count} plane={plane.Id} radar={radar.Loc} miss={string.Join(",", g.Host.Unhandled.Keys)}");
        Play(g, "Fw");
        Check("雷达预警消耗后不再触发", p.Board.Count == 2 && p.Discard.Count(x => x == radar) == 1, "");

        var h = g.Host;
        var a = Val.Nothing;
        h.Call("GetAllActiveStaticCards", [Val.Ref(h.CardFunctions), Val.False, Val.False, Val.Out(v => a = v)]);
        var pool = Host.AsArr(a);
        Check("静态查询返回 900 张现役牌，含新版牌且排除临时禁牌", pool?.Count == 900 &&
            pool.Items.Any(v => h.GetMember(v, "name").AsStr() == ByCode("FT").Id) &&
            pool.Items.All(v => CardDb.Get(h.GetMember(v, "name").AsStr())?.StandardPool == true), "");
        var roll = h.Call("RandomIntegerInRangeFromStream", [Val.Ref("KismetMathLibrary"), Val.Nothing, Val.Of(3), Val.Of(3)]);
        Check("随机区间函数通过返回值传递闭区间结果", roll.AsInt() == 3, "");
    }

    private static void HostArrayAndTag()
    {
        var host = new Host();
        var array = host.MakeArray([Val.Of(10), Val.Of(15), Val.Of(10)]);
        long Find(int id) => host.Call("Array_Find", [Val.Nothing, array, Val.Of(id)]).AsInt();
        Check("宿主数组查找取首个下标，删除返回是否命中", Find(10) == 0 && Find(15) == 1 && Find(11) == -1 &&
            host.Call("Array_RemoveItem", [Val.Nothing, array, Val.Of(10)]).AsBool() &&
            Find(10) == -1 && !host.Call("Array_RemoveItem", [Val.Nothing, array, Val.Of(10)]).AsBool(), "");
        var tag = host.MakeArray([Val.Name("subtype.navy")]);
        Check("标签结构可以读取名称并判断有效性",
            host.Call("GetTagName", [Val.Nothing, tag]).AsStr() == "subtype.navy" &&
            host.Call("IsGameplayTagValid", [Val.Nothing, tag]).AsBool() &&
            !host.Call("IsGameplayTagValid", [Val.Nothing, Val.Nothing]).AsBool(), "");
    }

    private static void HttpPairRoundTrip()
    {
        var srv = new Server.HttpServer("http://127.0.0.1:8642/");
        var q = new Dictionary<string, string> { ["set"] = "CallToArms" };
        using var list = JsonDocument.Parse(srv.Route("GET", "/cards", q, null).Json);
        Check("HTTP 战火号召全表含两张总部", list.RootElement.GetProperty("matched").GetInt32() == 97, "");
        q["collectible"] = "true";
        using var collectible = JsonDocument.Parse(srv.Route("GET", "/cards", q, null).Json);
        Check("HTTP 可筛选新版 95 张可收集牌", collectible.RootElement.GetProperty("matched").GetInt32() == 95, "");
        using var detail = JsonDocument.Parse(srv.Route("GET", "/cards/" + ByCode("E3").Id, q, null).Json);
        var info = detail.RootElement;
        Check("HTTP 新卡详情提供规则来源、效果摘要与老兵目标",
            !info.GetProperty("NativeRules").GetBoolean() && info.GetProperty("Text").GetString().Length > 0 &&
            info.GetProperty("VeteranUpgradeId").GetString() == ByCode("E2").Id, "");
        var deck = string.Join(",", Enumerable.Repeat("card_event_invasion,card_event_strike_at_the_rear", 10));
        string body = JsonSerializer.Serialize(new { seed = 5, leftDeck = deck, rightDeck = deck });
        using var game = JsonDocument.Parse(srv.Route("POST", "/games", q, body).Json);
        string path = "/games/" + game.RootElement.GetProperty("sessionId").GetString();
        bool Step(string data)
        {
            using var result = JsonDocument.Parse(srv.Route("POST", path + "/step", q, data).Json);
            return result.RootElement.GetProperty("ok").GetBoolean();
        }
        JsonElement ActionFor(string code)
        {
            using var state = JsonDocument.Parse(srv.Route("GET", path, q, null).Json);
            var root = state.RootElement;
            var id = root.GetProperty("left").GetProperty("hand").EnumerateArray()
                .First(c => c.GetProperty("id").GetString() == ByCode(code).Id).GetProperty("instanceId").GetInt32();
            return root.GetProperty("legalActions").EnumerateArray().First(x => x.GetProperty("SourceId").GetInt32() == id &&
                (code != "F0" || x.GetProperty("SecondTargetId").GetInt32() > 0)).Clone();
        }
        Step(JsonSerializer.Serialize(new { action = ActionFor("Fb") }));
        Step("{\"index\":290}");
        Step("{\"index\":290}");
        var action = ActionFor("F0");
        Check("HTTP 双目标与抉择分支原样回传 /step", action.GetProperty("ChoiceIndex").GetInt32() == 1 &&
            Step(JsonSerializer.Serialize(new { action })), action.ToString());
    }

    private static void ExerciseExpansion(IEnumerable<CardDef> cards, string group)
    {
        // 为每张牌提供合法的目标，并从真实动作入口运行。该检查只验证流程与占位。
        var failures = new List<string>();
        foreach (var d in cards)
        {
            try
            {
                var g = Scenario();
                g.Muster(Side.Left, ByCode("Fm").Id);
                g.Muster(Side.Left, ByCode("Fv").Id);
                g.Muster(Side.Right, ByCode("6I").Id);
                g.Muster(Side.Right, ByCode("6X").Id);
                if (d.Id == "card_event_forward_base_anzac")
                    g.SpawnByName(Side.Left, ByCode("Fw").Id); // 要求手中另有可弃的牌
                var c = g.SpawnByName(Side.Left, d.Id);
                var play = g.LegalActions().First(x => x.SourceId == c.InstanceId);
                if (!g.Apply(play)) failures.Add(d.Id);
                for (int i = 0; g.Pending != null && i < 5; i++) g.Apply(g.LegalActions()[0]);
                if (g.Pending != null || !UniqueZones(g) || g.Unhandled.Count > 0) failures.Add(d.Id);
            }
            catch (Exception e) { failures.Add($"{d.Id} {e.Message}"); }
        }
        Check($"{group}逐张从手牌打出并验证区域一致性", failures.Count == 0, string.Join(", ", failures));
    }
}
