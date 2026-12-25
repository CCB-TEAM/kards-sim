using KardsSim.Ai;
using KardsSim.Core;
using KardsSim.Engine;

namespace KardsSim.Server;

internal sealed record TrainingRequest(int? Seed = null, string LeftDeck = null, string RightDeck = null);
internal sealed record Decision(long? Revision, int? Slot);
internal sealed record Restart(int? Seed = null);

// 从已公开的行动和可见牌面重建回合状态。绝不为暗牌生成这些字段。
internal readonly record struct VisibleModifiers(
    int Attacks, int Operations, int Advances, int Guards, bool Used, bool Free, bool Immobile,
    bool Discard, int MaxHp, int Monuments, int Patriotic, int Sabotage,
    int WeatherAttack, int WeatherDiscount, int BaseAttack, int BaseDefense, int BaseOperation,
    int BaseCost, int CostAdjustment, int BonusAttack, int BonusDefense, Kw Keywords, bool WhilePinned, bool Defended,
    bool GrantedMoveAttack = false)
{
    public static VisibleModifiers Of(Card c) => new(c.AttackCount, c.Operations, c.AdvanceDamage,
        c.AdvanceGuards, c.UsedOnce, c.FreeOperation, c.Immobile, c.DiscardAtEnd, c.MaxDefense,
        c.Monuments, c.Patriotic, c.Sabotage, c.WeatherAttack, c.WeatherDiscount,
        c.Attack, c.Defense, c.OperationCost, c.KreditCost, c.BuffCost,
        c.BuffAttack, c.BuffDefense, c.Keywords, c.CanOperateWhilePinned, c.DefendedThisTurn, c.GrantedMoveAttack);
}

/// <summary>不同于调试 API，候选位置取自当前回合的完整合法表，随观测失效。</summary>
internal sealed class TrainingGame
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public DateTime LastAccess { get; private set; } = DateTime.UtcNow;
    public long Revision { get; private set; }
    public GameEngine Engine { get; private set; }
    public List<GameAction> Actions { get; private set; }
    private readonly string left, right;
    private readonly string leftMain, rightMain;
    private int seed;
    public Side Current => !Engine.IsDone && Engine.Pending?.Source?.Owner is Side.Left or Side.Right
        ? Engine.Pending.Source.Owner : Engine.S.Current;

    public TrainingGame(TrainingRequest spec)
    {
        left = Validate(spec.LeftDeck);
        right = Validate(spec.RightDeck);
        leftMain = MainFaction(left);
        rightMain = MainFaction(right);
        seed = spec.Seed ?? Random.Shared.Next();
        Start(seed);
    }

    private static string MainFaction(string code)
    {
        try { return DeckCode.Parse(code).Main.ToString(); }
        catch { return Faction.Neutral.ToString(); }
    }

    private static string Validate(string spec)
    {
        spec = spec?.Trim();
        if (string.IsNullOrEmpty(spec) || spec.Equals("random", StringComparison.OrdinalIgnoreCase))
            return "random";
        var code = DeckCode.IsDeckCode(spec) ? spec : DeckPresets.Find(spec)?.Code;
        if (code == null) throw new ArgumentException("无法识别卡组，请使用 /decks 中的 Key 或卡组码。");
        var deck = DeckCode.Parse(code);
        if (!deck.Legal || deck.IllegalFaction.Count != 0)
            throw new ArgumentException($"卡组缺牌或构筑有误，已解析 {deck.Total}/{Rules.StandardDeckSize} 张。");
        return code;
    }

    private void Start(int newSeed)
    {
        var engine = new GameEngine(newSeed, left, right, log: false, enableMulligan: true);
        engine.OfferPlacement = true;
        var options = engine.LegalActions();
        Engine = engine;
        Actions = options;
        seed = newSeed;
    }

    public void Reset(int? newSeed)
    {
        Start(newSeed ?? seed);
        Revision++;
    }

    public void Apply(int slot)
    {
        if (!Engine.Apply(Actions[slot]))
            throw new InvalidOperationException("引擎拒绝了已列出的合法动作。");
        Revision++;
        Actions = Engine.LegalActions();
    }

    private object Describe(Card c, string position, Side side)
    {
        if (Encoder.Concealed(c, side)) return new { position, hidden = true };
        return new
        {
            position, c.Id, c.Type, attack = c.TotalAttack, defense = c.TotalDefense,
            cost = Engine.PlayCost(c), operationCost = c.TotalOperationCost,
            keywords = (c.Keywords | c.AuraKeywords | c.GrantedKeywords).ToString(), c.PinnedTurns,
            c.AttacksLeft, c.MovesLeft, c.Cipher,
            status = VisibleModifiers.Of(c),
            c.Range, c.HeavyArmor, c.Veteran, c.Suppressed, c.Pinned, c.MovedThisTurn,
            c.AttackedThisTurn, c.SummonedThisTurn
        };
    }

    // 不将洗牌前分配的实例编号、随机种子、牌库顺序或引擎日志作为特征传出。
    public object Observe(Side actor = Side.None)
    {
        LastAccess = DateTime.UtcNow;
        var g = Engine;
        var current = Current;
        var me = g.S.Player(current);
        var foe = g.S.Opponent(current);
        var positions = new Dictionary<int, string> { [0] = "enemyHq" };
        positions[-2] = "selfHq";
        object[] Zone(IEnumerable<Card> cards, string prefix) => cards.Select((c, i) =>
        {
            var pos = $"{prefix}{i}";
            positions[c.InstanceId] = pos;
            return Describe(c, pos, current);
        }).ToArray();
        var hand = Zone(me.Hand, "hand");
        var frontline = Zone(g.S.Frontline, "front");
        var support = Zone(me.Board, "support");
        var enemySupport = Zone(foe.Board, "enemy");
        var actions = Actions.Select((a, slot) => new
        {
            slot, a.Type,
            source = positions.GetValueOrDefault(a.SourceId),
            target = a.Type == ActionType.ChooseCard ? null : positions.GetValueOrDefault(a.TargetId),
            secondTarget = positions.GetValueOrDefault(a.SecondTargetId), a.Placement,
            a.HandIndex, a.ChoiceIndex,
            option = a.Type == ActionType.ChooseCard ? g.Pending.Options[a.HandIndex].Name : null
        }).ToArray();
        return new
        {
            sessionId = Id, revision = Revision, version = TrainingApi.Edition,
            g.S.Turn, currentSide = current, turnSide = g.S.Current,
            openingMulligan = g.OpeningMulligan,
            g.OfferPlacement,
            g.S.ClientTurn,
            state = Encoder.EncodeForPlayer(g, current), stateSize = Encoder.StateSize,
            hand, frontline, frontlineOwner = g.S.FrontlineOwner,
            self = new
            {
                me.Hq, me.Kredits, me.KreditSlots, deckCount = me.Deck.Count, me.Fatigue,
                mainFaction = current == Side.Left ? leftMain : rightMain, support,
                counters = me.Counters.Select(c => c.Id).ToArray(),
                me.HqIndex, me.PlayedWeather, me.KreditsSpentThisTurn, me.StartHq, me.LossesSinceEnd,
                ordersBlocked = me.OrdersBlocked || g.Host.Restricted(current, 2),
                deploymentBlocked = g.Host.Restricted(current, 3),
                groundAttacksBlocked = g.Host.Restricted(current, 4),
            },
            opponent = new
            {
                foe.Hq, foe.KreditSlots, handCount = foe.Hand.Count, deckCount = foe.Deck.Count, foe.Fatigue,
                mainFaction = current == Side.Left ? rightMain : leftMain, support = enemySupport,
                foe.HqIndex,
                revealedHand = foe.Hand.Select((c, i) => new { card = c, position = i })
                    .Where(item => item.card.CardSeen)
                    .Select(item => new { item.position, item.card.Id }).ToArray(),
            },
            pendingChoice = g.IsDone ? null : g.Pending?.Kind, actions,
            done = g.IsDone, g.S.Winner, actor,
            reward = !g.IsDone || g.S.Winner == Side.None || actor == Side.None
                ? 0 : g.S.Winner == actor ? 1 : -1,
            diagnostics = g.IsDone ? new
            {
                unresolved = g.Unhandled.Count, missedCalls = g.Host.Unhandled.Values.Sum(),
                missingTables = g.Host.MissingTables.Count,
            } : null
        };
    }
}
