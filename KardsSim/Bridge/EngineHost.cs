using KardsSim.Core;
using KardsSim.Engine;
using KardsSim.Generated;
using KardsSim.Kismet;

namespace KardsSim.Bridge;

/// <summary>Executes generated client blueprints against one game's state.</summary>
public sealed partial class EngineHost : Host
{
    public readonly GameEngine Engine;

    /// <summary>Card.InstanceId ↔ KObj 双向映射（蓝图侧到处用 cardID 找人）。</summary>
    private readonly Dictionary<int, KObj> _byId = new();
    private readonly Dictionary<KObj, Card> _byObj = new();

    /// <summary>cardFunction 单例（对应蓝图里的 BP_CardFunctions 实例）。</summary>
    public readonly KObj CardFunctions = new("BP_CardFunctions_C");
    /// <summary>GameStateRef 单例（对应 BP_GameState_Battle）。</summary>
    public readonly KObj GameStateRef = new("BP_GameState_Battle_C");
    /// <summary>CardFunctionsNotifier 单例（Notify* 的接收者，全部 no-op 但要有实体）。</summary>
    public readonly KObj Notifier = new("U_CardFunctionsNotifier_C");

    /// <summary>
    /// BP_Logic 单例（游戏模式对象）。
    ///
    /// <para>
    /// 客户端规则库要经它取 <c>GameStateRef</c> 和 <c>myRealSide</c>：
    /// <c>CanAttack</c> 的「地面单位不能攻击」判定就是
    /// <c>GetLogic() -> IsThereGameplayRestriction(GameStateRef, myRealSide, 4)</c>。
    /// 少了它整条判定落空，那一步会因「拿不到限制状态」而静默走偏。
    /// </para>
    /// </summary>
    public readonly KObj Logic = new("BP_Logic_C");

    /// <summary>
    /// HQ 的合成镜像对象（每边一个）。
    ///
    /// <para><b>为什么需要</b>：引擎把 HQ 建模成 <c>GameState.Player(side).Hq</c> 一个整数，
    /// 没有卡对象；而客户端把 HQ 当成场上的一张「位置卡」——
    /// <c>GetLocationCardBySide(side)</c> 取它、<c>DamageCard(hqCard, n, …)</c> 打它。
    /// 穿透伤害（多余伤害转打 HQ）和「变老兵时打敌方 HQ 3 点」都走这条路径。
    /// 缺了这两个对象，那些效果会静默变成空操作：不报错、不进 Unhandled，
    /// 只是 HQ 永远不掉血。</para>
    ///
    /// <para>标记字段 <c>isHq</c> 让 <c>DamageCard</c> 把伤害路由回
    /// <c>Engine.DamageHq</c>。</para>
    /// </summary>
    public readonly KObj HqLeft = new("UBaseCardObject_HQ");

    /// <summary>HQ 的合成镜像对象（右方）。见 <see cref="HqLeft"/>。</summary>
    public readonly KObj HqRight = new("UBaseCardObject_HQ");

    /// <summary>按阵营取 HQ 的合成对象（客户端 ECardLocationEnum: 5=HQLeft 6=HQRight）。</summary>
    public KObj HqOf(Side s) => s == Side.Left ? HqLeft : HqRight;

    /// <summary>这个镜像对象是不是合成的 HQ。</summary>
    public bool IsHqObj(KObj k) => ReferenceEquals(k, HqLeft) || ReferenceEquals(k, HqRight);

    /// <summary>合成 HQ 对象对应的阵营。</summary>
    public Side HqSideOf(KObj k) => ReferenceEquals(k, HqLeft) ? Side.Left : Side.Right;

    /// <summary>
    /// 按**客户端位置枚举**取该位置上的卡。
    ///
    /// <para>两套位置语义必须在这里对齐：引擎用 <c>Loc</c>（Board/Frontline/Hand…）
    /// 加 <c>Owner</c>，客户端用 <c>ECardLocationEnum</c>（5=HQLeft 6=HQRight
    /// 7=Frontline 3/4=Hand 1/2=Deck 8=Discard）。
    /// <c>FetchCardsByLocation</c> 与 <c>GetAdjacentCards</c> 都按客户端枚举问，
    /// 所以这个映射只能有一份，写两处迟早对不上。</para>
    /// </summary>
    public List<Card> CardsInClientLocation(int loc)
    {
        var side = loc is 1 or 3 or 5 ? Side.Left : Side.Right;
        var p = Engine.S.Player(side);
        return loc switch
        {
            1 or 2 => p.Deck,
            3 or 4 => p.Hand,
            5 or 6 => p.Board,
            7 => Engine.S.Frontline,
            8 => p.Discard,
            _ => new List<Card>(),
        };
    }

    /// <summary>统计：各来源的分派次数，便于看出瓶颈在哪。</summary>
    public readonly Dictionary<string, int> DispatchByClass = new(StringComparer.Ordinal);

    /// <summary>
    /// 每次分派前的调用轨迹钩子。排查「效果跑了但什么都没发生」时用：
    /// 直译产物里的守卫都是静默 return，只有把真实的调用顺序打出来，
    /// 才能看出它是在哪一道门提前退出的。默认不接。
    /// </summary>
    public Action<string> CallTrace;

    /// <summary>
    /// 三选一（WhichChooseOne）的决策器，返回 0 或 1。
    ///
    /// <para>
    /// 这是蓝图里少数真正需要「选择」的地方：卡的逻辑按返回值分两支。
    /// 默认取第 0 支，保证同一 seed 可复现；训练时由 AI 后端接管这个钩子，
    /// 否则这个动作维度对模型就是不可见的。
    /// </para>
    /// </summary>
    public Func<Card, int> ChooseOne = _ => 0;

    public EngineHost(GameEngine engine)
    {
        Engine = engine;
        ShuffleRng = engine.S.Rng;
        Globals["GameStateRef"] = Val.Ref(GameStateRef);

        // 两个单例必须互相知道对方。蓝图里的转发壳就是这么写的：
        //   BP_CardFunctions.GetClientSide  ->  GameStateRef.GetClientSide
        // 少了 CardFunctions 这一侧的反向指针，转发壳里的接收者会算成 none，
        // 分派器只好回落到「没有接收者」的兜底分支，又找回 BP_CardFunctions 的
        // 同名壳 —— 无限递归到栈溢出。
        _match.Set("GameStateRef", Val.Ref(GameStateRef));
        _match.Set("cardFunctions", Val.Ref(CardFunctions));
        GameStateRef.Set("cardFunction", Val.Ref(CardFunctions));
        // The reflected right-hand field is spelled SidEffectHolderRight in the client.
        GameStateRef.Set("SideEffectHolderLeft", Val.Ref(_leftEffects));
        GameStateRef.Set("SidEffectHolderRight", Val.Ref(_rightEffects));
        CardFunctions.Set("GameStateRef", Val.Ref(GameStateRef));
        CardFunctions.Set("CardFunctionsNotifier", Val.Ref(Notifier));
        CardFunctions.Set("GameState_Battle", Val.Ref(GameStateRef));
        // 不同的空字符串键会互相覆盖。两个边缘位置需能独立置位及清除。
        CardFunctions.Set("WasLeftMostWhenPlayedFromHandKey", Val.Of("WasLeftMostWhenPlayedFromHand"));
        CardFunctions.Set("WasRightMostWhenPlayedFromHandKey", Val.Of("WasRightMostWhenPlayedFromHand"));

        // BP_Logic 是「游戏模式」，规则库经它拿 GameStateRef 和当前阵营。
        // 镜像成引擎侧的权威对象，规则库读到的就是真实状态。
        Logic.Set("GameStateRef", Val.Ref(GameStateRef));
        Logic.Set("cardFunction", Val.Ref(CardFunctions));
        Logic.Set("myRealSide", Val.Of((int)engine.S.Current));

        // HQ 合成对象：标记 + 阵营 + 客户端位置枚举（5=HQLeft 6=HQRight）。
        // location 必须给对 —— 规则库会拿它做位置比较（Guard / 射程判定）。
        HqLeft.Set("isHq", Val.True);
        HqLeft.Set("side", Val.Of((int)Side.Left));
        HqLeft.Set("location", Val.Of(5));
        HqLeft.Set("cardID", Val.Of(LeftHqId));
        HqRight.Set("isHq", Val.True);
        HqRight.Set("side", Val.Of((int)Side.Right));
        HqRight.Set("location", Val.Of(6));
        HqRight.Set("cardID", Val.Of(RightHqId));
        foreach (var hq in new[] { HqLeft, HqRight })
        {
            hq.Id = (int)hq.Get("cardID").AsInt();
            hq.Set("originalSide", hq.Get("side"));
            hq.Set("type", Val.Of(ClientType(CardType.Location)));
            hq.Set("cardFunction", Val.Ref(CardFunctions));
            hq.Set("GameStateRef", Val.Ref(GameStateRef));
        }

        RuleDispatch = Handle;
        Logger = _ => { };
        InitializeTriggerRegistry();
    }

    // ===================== 对象映射 =====================

    public KObj Obj(Card c)
    {
        if (c is null) return null;
        if (_byId.TryGetValue(c.InstanceId, out var k)) return k;
        k = new KObj("BaseCardObject_C", c.InstanceId);
        k.Set("cardID", Val.Of(c.InstanceId));
        k.Set("side", Val.Of((int)c.Owner));
        k.Set("cardFunction", Val.Ref(CardFunctions));
        k.Set("GameStateRef", Val.Ref(GameStateRef));
        k.Set("CardFunctionsNotifier", Val.Ref(Notifier));
        k.Set("defId", Val.Of(c.Id ?? ""));
        // 卡的 name 就是它的资产名（cards.json 里 id == name），蓝图大量按名字判卡
        //（Develop 的候选列表就是 GetMember(item,"name")；天气卡判定也是拿 name 去比集合）。
        // 不写的话读出来是空值，候选列表变成一串空串。
        k.Set("name", Val.Of(c.Id ?? ""));
        SeedCdoFields(k, c.Def);
        if (c.GrantedMoveAttack)
        {
            var current = k.Get("customName1").AsStr();
            if (!current.Contains(MoveAttackTag, StringComparison.OrdinalIgnoreCase))
                k.Set("customName1", Val.Of(current.Length == 0 ? MoveAttackTag : current + "," + MoveAttackTag));
        }
        k.Set("isBeingGuarded", Val.Of(c.IsBeingGuarded));
        _byId[c.InstanceId] = k;
        _byObj[k] = c;
        return k;
    }

    // An unreferenced card need not acquire a complete script object just
    // because a neighbour moved. Obj initializes this field on first use.
    internal void SyncGuarded(Card c)
    {
        if (_byId.TryGetValue(c.InstanceId, out var obj))
            obj.Set("isBeingGuarded", Val.Of(c.IsBeingGuarded));
    }

    internal Val CurrentHq(Side side)
    {
        var obj = HqOf(side);
        obj.Set("defense", Val.Of(Engine.S.Player(side).Hq));
        obj.Set("locationNumber", Val.Of(Engine.S.Player(side).HqIndex));
        if (!obj.Has("maxDefense")) obj.Set("maxDefense", Val.Of(Rules.HqDefense));
        return Val.Ref(obj);
    }

    private Val CardList(Val[] args, IEnumerable<Card> cards, bool includeCovert,
        Side hq = Side.None, bool bothHqs = false)
    {
        var list = new KArr();
        foreach (var c in cards)
            if (includeCovert || !c.Covert) list.Items.Add(Val.Ref(Obj(c)));
        if (bothHqs || hq == Side.Left) list.Items.Add(CurrentHq(Side.Left));
        if (bothHqs || hq == Side.Right) list.Items.Add(CurrentHq(Side.Right));
        Val.TrySetOut(args[^1], Val.Ref(list));
        return Val.Nothing;
    }

    /// <summary>
    /// 把 CDO 上的实例变量种子灌进镜像。
    ///
    /// <para>
    /// 客户端把大量「卡牌自身的静态属性」直接初始化在 CDO 里，蓝图读的是实例变量
    /// （<c>H.GetMember(card, "…")</c>）。不 seed 的话它们全是空值。实测影响面：
    /// </para>
    /// <list type="bullet">
    /// <item><c>selectTargetOnPlayedFromHand</c> —— <b>401 张卡</b>用它表示
    ///   「出牌时要指定目标」，是「需要目标」的权威信号；</item>
    /// <item><c>customName1</c> / <c>customName</c> —— 62 张卡的数据驱动能力标记
    ///   （如 <c>CanMoveAndAttackInTheSameTurn</c>）；</item>
    /// <item>其余 bool / int / string 型 CDO 字段（阵营、名称、文案、费用修正等）。</item>
    /// </list>
    ///
    /// <para>
    /// 只灌标量：嵌套结构 / 数组在这里没有蓝图侧的读取者，灌进去也只是占内存。
    /// 引擎权威的字段（attack/defense/location/关键字…）会在每次读成员时被
    /// <see cref="RefreshMirror"/> 覆盖，所以重复灌不会有害。
    /// </para>
    /// </summary>
    private static void SeedCdoFields(KObj k, CardDef def)
    {
        if (def is null) return;
        k.Set("GameplayTags", Val.Ref(new KArr(def.GameplayTags.Select(Val.Name))));
        if (def.Raw is null) return;
        foreach (var kv in def.Raw)
        {
            switch (kv.Value.ValueKind)
            {
                case System.Text.Json.JsonValueKind.True: k.Set(kv.Key, Val.True); break;
                case System.Text.Json.JsonValueKind.False: k.Set(kv.Key, Val.False); break;
                case System.Text.Json.JsonValueKind.Number:
                    if (kv.Value.TryGetInt32(out var n)) k.Set(kv.Key, Val.Of(n));
                    break;
                case System.Text.Json.JsonValueKind.String:
                    var s = kv.Value.GetString();
                    if (!string.IsNullOrEmpty(s)) k.Set(kv.Key, Val.Of(s));
                    break;
            }
        }
    }

    public Card Card_(Val v)
    {
        if (v.O is KObj k && _byObj.TryGetValue(k, out var c)) return c;
        if (v.K is VKind.Int or VKind.Float) return Engine.S.FindCard((int)v.AsInt());
        return null;
    }

    /// <summary>
    /// 从镜像对象上取数值，**静态卡也认**。
    ///
    /// <para>
    /// 静态卡（<see cref="ObjStatic"/> 造的，如老兵版本）没有对应的 <see cref="Card"/> 实体，
    /// <see cref="Card_"/> 对它返回 null。如果所有读数值的原语都走 <c>Card_</c>，
    /// 老兵版本就会读出一堆 0 —— <c>MakeVeteran</c> 会把攻防清成 0，
    /// 而且不报错。
    /// </para>
    ///
    /// <para>
    /// 所以数值读取统一走这里：先按实体卡取，取不到就退回镜像字段本身。
    /// </para>
    /// </summary>
    private static int Num(Val v, string field, int dflt = 0)
    {
        if (v.K == VKind.Nothing) return dflt;
        var f = v.O is KObj k ? k.Get(field) : Val.Nothing;
        return f.K == VKind.Nothing ? dflt : (int)f.AsInt();
    }

    private static bool Flag(Val v, string field)
    {
        if (v.K == VKind.Nothing) return false;
        var f = v.O is KObj k ? k.Get(field) : Val.Nothing;
        return f.AsBool();
    }

    private int _staticSeq = -1;

    /// <summary>
    /// 造一个「静态卡」镜像对象：只当数值来源，不代表场上的实体
    /// （典型用途是老兵版本卡：<c>MakeVeteran</c> 从它身上抄攻防与关键字）。
    ///
    /// <para>
    /// 用负数 instanceId 起号，保证不与真实卡（&gt;0）撞上 ——
    /// 撞上的话 <see cref="Card_"/> 会把静态卡解析成场上的另一张牌。
    /// </para>
    /// </summary>
    public KObj ObjStatic(CardDef def)
    {
        if (def is null) return null;
        if (_staticCache.TryGetValue(def.Id, out var cached)) return cached;

        var k = new KObj("BaseCardObject_C", _staticSeq--);
        k.Set("cardID", Val.Of(k.Id));
        k.Set("side", Val.Of(0));
        k.Set("cardFunction", Val.Ref(CardFunctions));
        k.Set("GameStateRef", Val.Ref(GameStateRef));
        k.Set("CardFunctionsNotifier", Val.Ref(Notifier));
        k.Set("defId", Val.Of(def.Id));
        k.Set("name", Val.Of(def.Id));
        SeedCdoFields(k, def);
        k.Set("attack", Val.Of(def.Attack));
        k.Set("defense", Val.Of(def.Defense));
        k.Set("kredits", Val.Of(def.Kredits));
        k.Set("operationCost", Val.Of(def.OperationCost));
        k.Set("heavyArmor", Val.Of(def.HeavyArmor));
        k.Set("range", Val.Of(def.Range));
        k.Set("type", Val.Of(ClientType(def.Type)));
        k.Set("faction", Val.Of(ClientFaction(def.Faction)));
        k.Set("rarity", Val.Of((int)def.Rarity));
        k.Set("customName", Val.Of(""));
        WriteKeywords(k, def.Keywords);
        _staticCache[def.Id] = k;
        _staticById[k.Id] = k;
        return k;
    }

    private readonly Dictionary<string, KObj> _staticCache = new(StringComparer.Ordinal);

    /// <summary>静态卡的负数 instanceId → KObj。用于让 <c>GetCardFromID</c> 找回静态卡。</summary>
    private readonly Dictionary<int, KObj> _staticById = new();

    /// <summary>
    /// 把关键字位写成蓝图读的 <c>has*</c> 布尔字段。
    /// 直译产物不做位运算，它读的就是这些具名字段，所以必须逐项写出来。
    /// </summary>
    private static void WriteKeywords(KObj k, Kw kw)
    {
        k.Set("hasGuard", Val.Of(kw.HasFlag(Kw.Guard)));
        k.Set("hasBlitz", Val.Of(kw.HasFlag(Kw.Blitz)));
        k.Set("hasSmokescreen", Val.Of(kw.HasFlag(Kw.Smokescreen)));
        k.Set("hasAmbush", Val.Of(kw.HasFlag(Kw.Ambush)));
        k.Set("hasMobilize", Val.Of(kw.HasFlag(Kw.Mobilize)));
        k.Set("hasFury", Val.Of(kw.HasFlag(Kw.Fury)));
        k.Set("hasCovert", Val.Of(kw.HasFlag(Kw.Covert)));
        k.Set("hasVeteran", Val.Of(kw.HasFlag(Kw.Veteran)));
        k.Set("hasDeployment", Val.Of(kw.HasFlag(Kw.Deployment)));
        k.Set("hasHeavyArmor", Val.Of(kw.HasFlag(Kw.HeavyArmor)));
        // Shock / Immune 也是 CDO 的 has* 字段，且直译产物里有直接读镜像的地方
        // （`H.GetMember(card, "hasShock")`），漏写会让 Shock 判定恒假。
        k.Set("hasShock", Val.Of(kw.HasFlag(Kw.Shock)));
        k.Set("hasImmune", Val.Of(kw.HasFlag(Kw.Immune)));
        k.Set("hasPincer", Val.Of(kw.HasFlag(Kw.Pincer)));
        k.Set("hasSalvage", Val.Of(kw.HasFlag(Kw.Salvage)));
        k.Set("hasAlpine", Val.Of(kw.HasFlag(Kw.Alpine)));
    }

    /// <summary>
    /// 镜像字段名 → 关键字位。用于把蓝图对 <c>has*</c> 的写入落到卡牌实体上。
    ///
    /// <para>
    /// <b>为什么必须拦</b>：蓝图给单位加关键字是直接写镜像成员的
    /// （<c>H.SetMember(card, "hasShock", true)</c>）。而 <see cref="RefreshMirror"/>
    /// 每次读成员都会用实体关键字回填镜像 —— 只写镜像的话，下一次读就被覆盖掉，
    /// 表现是「给了 Shock/Ambush，但一点效果都没有」，且不报错。
    /// </para>
    /// </summary>
    private static readonly Dictionary<string, Kw> KeywordFields = new(StringComparer.Ordinal)
    {
        ["hasGuard"] = Kw.Guard,
        ["hasBlitz"] = Kw.Blitz,
        ["hasSmokescreen"] = Kw.Smokescreen,
        ["hasAmbush"] = Kw.Ambush,
        ["hasMobilize"] = Kw.Mobilize,
        ["hasFury"] = Kw.Fury,
        ["hasCovert"] = Kw.Covert,
        ["hasDeployment"] = Kw.Deployment,
        ["hasHeavyArmor"] = Kw.HeavyArmor,
        ["hasShock"] = Kw.Shock,
        ["hasImmune"] = Kw.Immune,
        ["hasPincer"] = Kw.Pincer,
        ["hasSalvage"] = Kw.Salvage,
        ["hasAlpine"] = Kw.Alpine,
    };

    /// <summary>
    /// 把引擎的位置翻译成客户端的 <c>ECardLocationEnum</c>。
    ///
    /// <para>
    /// 两套枚举<b>不是一回事</b>，这是接客户端规则时最容易搞错的地方：
    /// 引擎的 <see cref="Loc"/> 只说「在哪」（Board/Hand/Deck…），
    /// 而客户端的 location 把<b>哪一侧、哪一行</b>一起编码进去了：
    /// </para>
    ///
    /// <code>
    /// 0 NotAvailable  1 Deck_Left   2 Deck_Right
    /// 3 Hand_Left     4 Hand_Right
    /// 5 Board_HQLeft  6 Board_HQRight  7 Board_Frontline
    /// 8 Discard       9 Deck
    /// </code>
    ///
    /// <para>
    /// 客户端规则库靠这个值区分敌我行与前线，写错会让规则整体判错。
    /// </para>
    /// </summary>
    public static int ClientLocation(Card c)
    {
        if (c is null) return 0;   // NotAvailable
        var left = c.Owner == Core.Side.Left;
        return c.Loc switch
        {
            Core.Loc.Deck => left ? 1 : 2,
            Core.Loc.Hand => left ? 3 : 4,
            Core.Loc.Frontline => 7,
            Core.Loc.Board => left ? 5 : 6,
            Core.Loc.Discard or Core.Loc.Removed => 8,
            _ => 0,
        };
    }

    /// <summary>
    /// 把引擎的 <see cref="CardType"/> 翻译成客户端的 <c>ETypeEnum</c> 数值。
    ///
    /// <para>
    /// 两套编号不一样，而直译产物里读镜像 <c>type</c> 的地方按客户端编号比较 ——
    /// 例如规则库 <c>cardsCheckFunctions</c> 里写的是 <c>type == 4</c>（客户端 fighter），
    /// 而我们的 <c>CardType.Bomber</c> 恰好也是 4。直接写 <c>(int)c.Type</c> 的话，
    /// 「战斗机保护」这条规则会被套到轰炸机身上，且不报错。
    /// </para>
    /// </summary>
    public static int ClientType(CardType t) => t switch
    {
        CardType.Location => 1,
        CardType.Order => 2,
        CardType.Tank => 3,
        CardType.Fighter => 4,
        CardType.Bomber => 5,
        CardType.Infantry => 6,
        CardType.Artillery => 7,
        CardType.AntiAir => 8,
        CardType.Gotcha => 11,
        _ => 0,
    };

    // 蓝图阵营常量与本地 Faction 的编号不同，例如英国为 2、苏联为 4。
    private static int ClientFaction(Faction f) => f switch
    {
        Faction.Britain => 2,
        Faction.Soviet => 4,
        Faction.Neutral => 12,
        _ => (int)f,
    };

    private CardDef Definition(Val v) => Card_(v)?.Def ??
        (v.O is KObj obj ? CardDb.Get(obj.Get("defId").AsStr()) : null);

    /// <summary>
    /// 客户端规则库要读的字段里，有一部分引擎侧才是权威（位置、Guard 掩护状态、
    /// 本回合攻击次数…）。这里按需回填，避免镜像里的值过期。
    /// </summary>
    private void RefreshMirror(KObj k)
    {
        // BP_Logic 的 myRealSide 也要跟着当前行动方走，
        // 否则规则库会按「上一回合的阵营」判限制（IsThereGameplayRestriction 用它）。
        if (ReferenceEquals(k, Logic)) k.Set("myRealSide", Val.Of((int)Engine.S.Current));
        if (IsHqObj(k)) { CurrentHq(HqSideOf(k)); return; }
        if (!_byObj.TryGetValue(k, out var c)) return;
        k.Set("location", Val.Of(ClientLocation(c)));
        k.Set("locationNumber", Val.Of(c.Loc == Loc.Hand ? Engine.S.Player(c.Owner).Hand.IndexOf(c) : c.LocationNumber));
        k.Set("isBeingGuarded", Val.Of(c.IsBeingGuarded));

        // 客户端规则库读的其余卡面字段。它们原本只在 Obj() 里写一次，
        // 之后的增益/关键字变更不会反映过去 —— 而未回填的字段读出来是 none，
        // 规则库把它当 0/false 用，判定就静默走偏（不是报错）。
        // 所以凡是规则库会读的，都要在这里按引擎权威值回填。
        k.Set("defId", Val.Of(c.Id));
        k.Set("name", Val.Of(c.Id));
        k.Set("range", Val.Of(c.Range));
        k.Set("type", Val.Of(ClientType(c.Type)));
        k.Set("faction", Val.Of(ClientFaction(c.Def.Faction)));
        k.Set("attack", Val.Of(c.Attack));
        k.Set("attackBuff", Val.Of(c.BuffAttack));
        k.Set("defense", Val.Of(c.Defense));
        k.Set("kredits", Val.Of(c.KreditCost));
        k.Set("operationCost", Val.Of(c.OperationCost));
        k.Set("operationCostBuff", Val.Of(c.BuffOperationCost));
        k.Set("heavyArmor", Val.Of(c.HeavyArmor));
        k.Set("enterPlayOnTurn", Val.Of(c.EnterPlayTurn));
        k.Set("pinnedTurns", Val.Of(c.PinnedTurns));
        k.Set("cipher", Val.Of(c.Cipher));
        k.Set("cardSeen", Val.Of(c.CardSeen));
        k.Set("maxDefense", Val.Of(c.MaxDefense));
        k.Set("isSuppressed", Val.Of(c.Suppressed));
        k.Set("isRevealed", Val.Of(c.IsRevealed));
        k.Set("side", Val.Of((int)_pendingOwner.GetValueOrDefault(c.InstanceId, c.Owner)));
        // originalSide：卡牌「原本属于哪一方」。客户端用它算落点（回手牌走哪个位置、
        // 洗回谁的牌库）。宿主以前没 seed，读出来是空 → GetHandLocationBySide(Nothing)
        // 落到 else 分支返回 4（右手牌），于是「送回手牌」这条链会把牌算到对面去，
        // 甚至因为落点非法而整段不动（撤退在支援线满时的回手牌分支就是这样）。
        k.Set("originalSide", Val.Of((int)c.OriginalOwner));

        // 行动次数：引擎侧用两个布尔建模，客户端读的是计数/标志位，这里换算过去。
        // 规则库的 has_already_attacked 读 attackCountThisTurn，
        // 卡牌逻辑的移动/攻击检查读 attackLeft / movementLeft。
        k.Set("attackCountThisTurn", Val.Of(c.AttackCount));
        k.Set("hasAttackedThisTurn", Val.Of(c.AttackedThisTurn));
        if (c.AttackedThisTurn) k.Set("hasEverAttacked", Val.True);
        k.Set("attackLeft", Val.Of(c.AttacksLeft));
        k.Set("movementLeft", Val.Of(c.MovesLeft));
        // 反制指令的激活序号（>0 = 已激活），客户端拿它当 activeGotchas 的键。
        k.Set("gotchaActivated", Val.Of(c.GotchaActivated));
        // 必须用 c.Keywords（实体当前值），不能用 c.Def.Keywords（卡面静态值）：
        // 关键字会被效果动态增删（CampaignAddGuard / 给单位 Shock …），
        // 用静态值回填会把刚加上的关键字冲掉。
        WriteKeywords(k, c.Keywords | c.AuraKeywords | c.GrantedKeywords);
    }

    /// <summary>
    /// 把蓝图对 <c>has*</c> 关键字的写入落到卡牌实体的 <see cref="Card.Keywords"/> 上，
    /// 其余成员仍走镜像。见 <see cref="KeywordFields"/> 的说明。
    /// </summary>
    public override void SetMember(Val obj, string property, Val v)
    {
        var o = Resolve(obj);
        if (ReferenceEquals(o, GameStateRef) && property is "FatigueDamageLeft" or "FatigueDamageRight")
            (property == "FatigueDamageLeft" ? Engine.S.Left : Engine.S.Right).Fatigue = (int)v.AsInt() - 1;
        if (o is not null && KeywordFields.TryGetValue(property, out var kw) && _byObj.TryGetValue(o, out var c))
        {
            if (v.AsBool()) c.Keywords |= kw; else c.Keywords &= ~kw;
            WriteKeywords(o, c.Keywords);
            return;
        }
        if (o != null && _byObj.TryGetValue(o, out var card))
        {
            switch (property)
            {
                // DrawTopCardFromDeck removes the ID from the deck, dispatches deck-change
                // events and only then writes the destination (hand or full-hand discard).
                case "location" when card.Loc == Loc.Hand && v.AsInt() == 8:
                case "location" when card.Loc == Loc.Removed && v.AsInt() is 3 or 4 or 8:
                    if (!Engine.WriteClientLocation(card, (int)v.AsInt(), (int)o.Get("locationNumber").AsInt(), card.Owner, 0))
                        Engine.Unhandled.Add($"Invalid client destination {v} for {card}");
                    break;
                case "cipher": card.Cipher = (int)v.AsInt(); break;
                case "cardSeen": card.CardSeen = v.AsBool(); break;
                case "isSuppressed": card.Suppressed = v.AsBool(); break;
                case "isRevealed": card.IsRevealed = v.AsBool(); break;
                case "range": card.Range = (int)v.AsInt(); break;
                case "maxDefense": card.MaxDefense = (int)v.AsInt(); break;
                case "customJson":
                    if (v.O is KObj json && json.Has("veteran"))
                        card.Veteran = json.Get("veteran").AsBool();
                    break;
                case "attack": card.Attack = (int)v.AsInt(); break;
                case "defense": card.Defense = (int)v.AsInt(); break;
                case "kredits": card.KreditCost = (int)v.AsInt(); break;
                case "operationCost": card.OperationCost = (int)v.AsInt(); break;
                case "operationCostBuff": card.BuffOperationCost = (int)v.AsInt(); break;
                case "enterPlayOnTurn": card.EnterPlayTurn = (int)v.AsInt(); break;
                case "pinnedTurns":
                    card.PinnedTurns = (int)v.AsInt();
                    card.Pinned = card.PinnedTurns > 0;
                    break;
                case "movementLeft":
                    card.ClientMovementLeft = Math.Max(0, (int)v.AsInt());
                    if (card.ClientMovementLeft > 0) card.MovedThisTurn = false;
                    break;
                case "attackLeft": card.ClientAttackLeft = Math.Max(0, (int)v.AsInt()); break;
                case "attackCountThisTurn": card.AttackCount = (int)v.AsInt(); break;
                case "hasAttackedThisTurn": card.AttackedThisTurn = v.AsBool(); break;
                case "side" when v.AsInt() is 1 or 2:
                    if ((int)card.Owner != v.AsInt()) _pendingOwner[card.InstanceId] = (Side)v.AsInt();
                    break;
            }
        }
        base.SetMember(obj, property, v);
    }

    /// <summary>
    /// 重新读取实体状态，保留嵌套效果对同一张牌的修改。
    /// </summary>
    public void SyncBack(KObj k)
    {
        // SetMember 已同步写回。回调中可能有嵌套伤害或增益，不能再用入口快照覆盖实体。
        RefreshMirror(k);
    }

    // ===================== 出牌管线 =====================

    // None (-1), the enemy HQ (0), the friendly HQ (-2), or a real instance (>0).
    private Val Target(Card played, int id) => id switch
    {
        0 => CurrentHq(GameState.Foe(played.Owner)),
        -2 => CurrentHq(played.Owner),
        > 0 when Engine.S.FindCard(id) is { } c => Val.Ref(Obj(c)),
        _ => Val.Nothing
    };

    internal void BeginTargets(Card c, int first, int second)
    {
        var k = Obj(c);
        k.Set("targetOverride", Val.Nothing);
        k.Set("secondTargetOverride", Val.Nothing);
        k.Set("currentTarget", Target(c, first));
        k.Set("secondTarget", Target(c, second));
    }

    /// <summary>Execute the client's play, counter, deployment and observer sequence once.</summary>
    public bool PlayCardFromHand(Card played, int targetCardId, int secondId = -1)
    {
        if (played == null) return false;
        int Id(int target) => (Target(played, target).O as KObj)?.Id ?? 0;
        BeginTargets(played, targetCardId, secondId);
        try
        {
            RunEvent("BP_GameState_Battle", GameStateRef, "updateCardsPlayedFromHandByTurn",
                [Val.Of(Engine.S.ClientTurn), Val.Of(played.InstanceId)]);
            CardEvent("CardPlayedFromHand", Val.Ref(Obj(played)), Val.Of(Id(targetCardId)), Val.Of(Id(secondId)));
            if (!Engine.IsDone && !Engine.StopFurtherActions)
            {
                if (GameStateRef.Get("ShouldExecuteWaitPlayFromHand").AsBool())
                {
                    _waitingPlay = played;
                    CompletePlayAfterChoice();
                }
                else if (played.Has(Kw.Alpine)) CardEvent("GiveAlpineBonus", Val.Ref(Obj(played)));
            }
            return true;
        }
        finally { BeginTargets(played, -1, -1); }
    }

    private Card _waitingPlay;
    internal void CompletePlayAfterChoice(Card source = null, int target = 0)
    {
        if (_waitingPlay == null || Engine.IsDone ||
            (source == null ? Engine.Pending != null : _waitingPlay != source)) return;
        var card = _waitingPlay;
        _waitingPlay = null;
        CardEvent("AfterWaitCardPlayFromHand", Val.Ref(Obj(card)), Val.Of(target));
    }

    public void SetCurrentTarget(Card c, Card target)
    {
        var k = Obj(c);
        if (k is not null) k.Set("currentTarget", target is null ? Val.Nothing : Val.Ref(Obj(target)));
    }

    /// <summary>这张卡有没有自己的出牌合法性判定（有就说明它可能需要目标）。</summary>
    public bool HasCanPlayFromHand(Card c) => c?.Id is not null && FnIndex.Find(c.Id, "CanPlayFromHand") is not null;

    /// <summary>
    /// 问卡牌自己「打向这个目标合不合法」（客户端 <c>CanPlayFromHand</c>）。
    ///
    /// <para>
    /// 判定完全交给卡牌自己的实现（例如 ambush 要求目标是单位），引擎不重写一份 ——
    /// 与攻击目标判定走 <c>cardsCheckFunctions.CanAttack</c> 是同一原则。
    /// 卡上没有这个函数时返回 true（表示不需要目标）。
    /// </para>
    /// </summary>
    public bool CanPlayFromHand(Card c, Card target, out string reason)
        => CheckPlay(c, target?.InstanceId ?? -1, -1, -1, out reason);

    internal bool NeedsSecond(Card c, bool selected)
    {
        if (!selected) return false;
        var fn = FnIndex.Find(c.Id, "ShouldUseSecondTarget");
        if (fn == null) return true;
        bool required = false;
        ResetBudget();
        try { fn(this, Val.Ref(Obj(c)), [Val.Out(v => required = v.AsBool())]); }
        catch (EffectBudgetException) { NoteBudgetTrip(); }
        return required;
    }

    // CanPlayFromHand may write targetOverride and choose-one state, even for a
    // rejected candidate. A legality probe must not select a target for the next probe.
    internal bool CheckPlay(Card c, int first, int second, int choice, out string reason)
    {
        reason = null;
        if (c?.Id is null) return false;
        var fn = FnIndex.Find(c.Id, "CanPlayFromHand");
        if (fn == null) return true;
        var k = Obj(c);
        var current = k.Get("currentTarget");
        var other = k.Get("secondTarget");
        var ov = k.Get("targetOverride");
        var ov2 = k.Get("secondTargetOverride");
        var branch = k.Get("ChooseOne");
        BeginTargets(c, first, second);
        if (choice >= 0) SetChooseOne(c, choice);
        ResetBudget();
        try
        {
            bool can = false;
            Val why = Val.Nothing;
            fn(this, Val.Ref(k), [Val.Out(v => can = v.AsBool()), Val.Out(v => why = v),
                Val.Out(_ => { }), Val.Out(_ => { }), Val.Out(_ => { })]);
            reason = why.AsStr();
            return can;
        }
        catch (EffectBudgetException) { NoteBudgetTrip(); return false; }
        finally
        {
            k.Set("currentTarget", current);
            k.Set("secondTarget", other);
            k.Set("targetOverride", ov);
            k.Set("secondTargetOverride", ov2);
            k.Set("ChooseOne", branch);
        }
    }

    public void NotifyCardLocationChanged(Card c, int newLocation)
    {
        if (c?.Id is null) return;
        var fn = FnIndex.Find("BP_CardFunctions", "SetRightLeftMostWhenPlayed");
        if (fn is null) return;
        try { fn(this, Val.Ref(CardFunctions), new Val[] { Val.Ref(Obj(c)), Val.Of(newLocation) }); }
        catch (EffectBudgetException) { NoteBudgetTrip(); }
        catch (Exception ex)
        {
            var key = $"SetRightLeftMostWhenPlayed 抛异常: {ex.GetType().Name}";
            Unhandled[key] = Unhandled.TryGetValue(key, out var n) ? n + 1 : 1;
        }
    }

    /// <summary>
    /// 调一张卡自己的裸事件 stub（不是 ERegisteredCardFunction 触发点）。
    ///
    /// <para>
    /// 客户端 BP_CardFunctions 的分派器会调这些名字：OnEnterPlay、OnLeaveBoardOrOwner、
    /// OnMoveToFrontline、OnMoveFromFrontline。无头模拟不走它依赖的
    /// CardFunctionTriggers / FetchAllCardsWithEventTrigger（那张表没有被蓝图初始化），
    /// 所以引擎在真实时机直接补调。
    /// </para>
    /// </summary>
    internal void InvokeBareEvent(Card card, string name, params Val[] args)
    {
        if (card?.Id is null) return;
        var fn = FnIndex.Find(card.Id, name);
        if (fn is null) return; // 该卡没覆盖这个可选事件，正常 no-op
        ResetBudget();
        try
        {
            fn(this, Val.Ref(Obj(card)), args ?? Array.Empty<Val>());
            SyncBack(Obj(card));
        }
        catch (EffectBudgetException) { NoteBudgetTrip(); }
        catch (Exception ex)
        {
            var key = $"{name}({card.Id}) 抛异常: {ex.GetType().Name}";
            Unhandled[key] = Unhandled.TryGetValue(key, out var n) ? n + 1 : 1;
        }
    }

    /// <summary>卡牌进场时的裸自事件。method 对齐 EOnEnterPlayMethod：1=OnPlayedFromHand。</summary>
    public void InvokeOnEnterPlay(Card card, int method = 1)
        => InvokeBareEvent(card, "OnEnterPlay", Val.Of(method));

    /// <summary>卡牌离场时的裸自事件。method 对齐 EOnLeavePlayMethod：1=OnDestroyed。</summary>
    public void InvokeOnLeaveBoardOrOwner(Card card, int goingToLocation, int method = 1)
        => InvokeBareEvent(card, "OnLeaveBoardOrOwner", Val.Of(goingToLocation), Val.Of(method));

    /// <summary>卡牌进入前线时的裸自事件。</summary>
    public void InvokeOnMoveToFrontline(Card card, bool forceMove = false, int moveCost = 0)
        => InvokeBareEvent(card, "OnMoveToFrontline", Val.Of(forceMove), Val.Of(moveCost));

    /// <summary>卡牌离开前线时的裸自事件。</summary>
    public void InvokeOnMoveFromFrontline(Card card)
        => InvokeBareEvent(card, "OnMoveFromFrontline");

    /// <summary>二段式选牌回调的公用入口。</summary>
    ///
    /// <para>
    /// 这是客户端 UI 在玩家点完之后做的事，无头模拟里由引擎代劳
    /// （见 <see cref="Engine.PendingChoice"/>）。回调里可能再发起下一次选择
    /// （例如「Develop 两次」），所以调用方不能假设一次就结束。
    /// </para>
    /// </summary>
    public bool ResolveHandTargetSelected(Card source, int chosenCardId)
    {
        if (source?.Id is null) return false;
        var fn = FnIndex.Find(source.Id, "OnHandTargetSelected");
        if (fn is null)
        {
            // 这张卡没有自己的回调。和 Handle 里同一套判据：
            // 「某个资产定义过这个名字」→ 只是这张卡没实现（蓝图里调用未实现的
            // BlueprintImplementableEvent 就是空操作），不该记成宿主缺口。
            // 客户端这类卡（例如 card_unit_hampshire_regiment）的 Develop 结果是**UI 直接做的**，
            // 无头模拟里没有 UI，所以效果不落地 —— 这是已知偏差，不是崩溃。
            if (!KnownAssetFunctions.Contains("OnHandTargetSelected"))
            {
                var k1 = "OnHandTargetSelected 无任何实现";
                Unhandled[k1] = Unhandled.TryGetValue(k1, out var c1) ? c1 + 1 : 1;
            }
            return false;
        }

        if (!Engine.ActionInProgress) ResetBudget();
        try
        {
            fn(this, Val.Ref(Obj(source)), new Val[] { Val.Of(chosenCardId), Val.Of(source.InstanceId) });
            SyncBack(Obj(source));
            return true;
        }
        catch (EffectBudgetException) { NoteBudgetTrip(); return true; }
        catch (Exception ex)
        {
            var key = $"OnHandTargetSelected 抛异常: {ex.GetType().Name}";
            Unhandled[key] = Unhandled.TryGetValue(key, out var n) ? n + 1 : 1;
            return true;
        }
    }

    /// <summary>
    /// 卡上有没有 <c>CanMoveAndAttackInTheSameTurn</c> 能力标记。
    ///
    /// <para>
    /// 标记由卡自己用 <c>CustomName1Add</c> 写（token 字符串直接取自
    /// <c>card_event_lightning_conquest_new</c> 与 BP_CardFunctions 的调用点，不是猜的），
    /// 也可能直接初始化在 CDO 的 <c>customName1</c> 里
    /// （例如 <c>card_unit_panzergrenadier</c>）。
    /// </para>
    /// </summary>
    public bool HasMoveAndAttackToken(Card c)
    {
        if (c?.Id is null) return false;
        return HasPermission(c, MoveAttackTag) ||
            Obj(c).Get("customName1").AsStr().Contains(MoveAttackTag, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 设置本次出牌的「三选一」分支。必须在效果体执行之前写 ——
    /// 卡牌逻辑是同步的，没有挂起/恢复机制，所以选择只能是**出牌前**的决策。
    /// </summary>
    public void SetChooseOne(Card c, int branch)
    {
        var k = Obj(c);
        if (k is not null) k.Set("ChooseOne", Val.Of(branch));
    }

    /// <summary>这张卡是不是「三选一」卡（卡池里 48 张，每张 2 个分支）。</summary>
    public static int ChooseOneCount(Card c) => c?.Def?.ChooseOneCards?.Count ?? 0;

    /// <summary>
    /// 用客户端自己的 <c>CalculateDamageDealt</c> 结算一次战斗伤害。
    ///
    /// <para>
    /// 引擎原来手写了一份 <c>GameEngine.CalculateDamage</c>，但那份没有 Shock、
    /// 伏击、免疫，也不走伤害修正触发（id=37）—— 而客户端公式就在转译产物里，
    /// 直接调它才是忠实的。返回 false 表示拿不到客户端实现，调用方回退手写版本。
    /// </para>
    /// </summary>
    public bool TryComputeCombatDamage(Card atk, Card def,
        out int toDefender, out int toAttacker, out bool defenderDies, out bool attackerDies)
    {
        toDefender = toAttacker = 0; defenderDies = attackerDies = false;
        if (atk is null || def is null) return false;
        var fn = FnIndex.Find("BP_CardFunctions", "CalculateDamageDealt");
        if (fn is null) return false;

        try
        {
            toDefender = One(fn, atk, def, true, out defenderDies);
            toAttacker = One(fn, def, atk, false, out attackerDies);
            return true;
        }
        catch (EffectBudgetException) { NoteBudgetTrip(); return false; }
        catch (Exception ex)
        {
            var key = $"CalculateDamageDealt 抛异常: {ex.GetType().Name}";
            Unhandled[key] = Unhandled.TryGetValue(key, out var n) ? n + 1 : 1;
            return false;
        }

        int One(Func<IHost, Val, Val[], Val> f, Card dealer, Card reciever, bool dealerIsAttacker, out bool dies)
        {
            var dmg = 0; var dead = false;
            f(this, Val.Ref(CardFunctions), new Val[]
            {
                Val.Ref(Obj(dealer)),        // damageDealerCard
                Val.Ref(Obj(reciever)),      // damageRecieverCard
                Val.Of(dealerIsAttacker),    // damageDealerIsAttacker
                Val.Of(def.DefendedThisTurn), // 伏击仅限当回合第一次防御
                Val.False,                   // ignoreHeavyArmor
                Val.True,                    // applyBeforeAttackBuffs（与 BP_Logic 的调用一致）
                Val.Out(v => dmg = (int)v.AsInt()),
                Val.Out(v => dead = v.AsBool()),
                Val.Out(_ => { }),           // damageRecieverKilledBeforeAattack
                Val.Out(_ => { }),           // wasShockAttack
            });
            dies = dead;
            return dmg;
        }
    }

    // ===================== 分派 =====================

    /// <summary>
    /// 读成员前先把引擎侧的权威值回填进镜像 —— 客户端的规则库
    /// （<c>cardsCheckFunctions</c>）读的就是这些字段，不回填它会一直读到空值，
    /// 表现是规则静默失效（Guard 就是这么被发现整条不生效的）。
    /// </summary>
    private static readonly HashSet<string> InstanceArrays = new(StringComparer.Ordinal)
    {
        "1CostUnits", "24thCards", "32ndCardid", "AffectedCards", "AncientEmpires",
        "BuffsToRemoveEndOfTurn", "cardsBuffedByThisCard", "buffsFromCards", "receivedAbilitiesFromCards", "BuffMap", "cardsGivingAbility",
        "Card IDs", "CardsToChek", "FriendlyAirUnits", "OppositeUnits", "OppositeUnitsFrontline",
        "Possible Targets", "PossibleCards", "PossibleUnits", "ReceiverIDs", "Units",
        "Units_InSameDeck", "_cardsToDamage", "_forecastOptions", "_possibleCardsToRetreat", "affectedCards",
        "affectedCardsID", "affectedUnits", "alpineCards", "artilleryCardid", "boardFrontlineCardIDs",
        "boardRightCardIDs", "bordLeftCardIDs", "cardIDS", "cardIDs", "cardsAffected",
        "cardsToConvert", "cardsToDamage", "cardsToDestroy", "cardsToRandom", "cardsToRetreat",
        "cardsToSpawn", "cardsToSuppress", "cards_ids_to_damage", "cards_to_damage", "cards_to_destroy",
        "damagedCards", "dauntlessCardid", "fighterCardid", "friendliesInPlay", "frontlineCards",
        "inactiveGotchasInHand", "infantryCardid", "infantryUnits", "lightInfantries", "locationIDs",
        "mikuraCardid", "my_deck_units", "newAdjacentCardIDs", "notPinnedUnits", "orderCardid",
        "possibleCards", "possibleCards1", "possibleCards2", "possibleCards3", "possibleDiscards",
        "possibleOrders", "possiblePinUnits", "possibleTargets", "possibleUnits", "possible_cards",
        "spitfireToDraw", "t34ToDraw", "tankCardid", "targets", "unitToDestroy",
        "unitsToConvert", "unitsToDamage", "unitsToPlay", "unitsToRetreat", "unitsToSuppress",
        "unitsToTrigger", "unitsToUnpin", "units_opposite",
    };

    public override Val GetMember(Val obj, string property)
    {
        var o = Resolve(obj);
        if (o is null) return Val.Nothing;
        if (ReferenceEquals(o, GameStateRef) && property is "FatigueDamageLeft" or "FatigueDamageRight")
            return Val.Of((property == "FatigueDamageLeft" ? Engine.S.Left : Engine.S.Right).Fatigue + 1);
        RefreshMirror(o);
        var value = o.Get(property);
        // 生成代码对空数组直接 Array_Add。仅在实际读取已知数组成员时分配，
        // 每个实例维持独立数组，避免把枚举、数字等其他默认值当成数组。
        if (value.K == VKind.Nothing && InstanceArrays.Contains(property))
        {
            var container = new KArr();
            value = Val.Ref(container);
            if (property == "receivedAbilitiesFromCards" && _byObj.TryGetValue(o, out var recipient))
                container.OnMapChanged = () => UpdateGrantedKeywords(recipient, container);
            if (property == "buffsFromCards" && _byObj.TryGetValue(o, out var target))
                container.OnMapChanged = () => UpdateAttackSources(target, container);
            o.Set(property, value);
        }
        return value;
    }

    /// <summary>
    /// 三级分派：GameState 原语 → BaseCardObject 原语 → 转译产物递归。
    ///
    /// 顺序很重要：原语必须在最前，否则会被转译产物的同名函数抢走（那些函数最终
    /// 又要调回原语，形成无限递归）。
    /// </summary>
    private Val? Handle(string f, Val[] a)
    {
        // 单次动作的调用预算。卡牌逻辑里有「循环重试直到找到组合」这类循环，
        // 一旦它依赖的数据（DataTable / 平台服务）在无头模拟里不存在，循环就永不退出 ——
        // 整个自对弈会挂死。超预算时抛异常把控制流拉回入口点，由那里记账并继续。
        if (++_calls > CallBudget) { BudgetTripped = true; throw new EffectBudgetException(f); }

        DispatchByClass[f] = DispatchByClass.TryGetValue(f, out var n) ? n + 1 : 1;
        CallTrace?.Invoke(f);

        // 1. 引擎状态原语（真正改 GameState 的叶子）
        //
        // 极少数名字同时存在于两张表里，且**接收者不同**：一个是卡上的原生
        // 成员函数，一个是规则库的导出静态函数。例如 CanOtherCardBeTargetted：
        //   卡版（8 个实参）：{ card, out,out,out,out, targettingCard, targetCard, byPlayFromHand }
        //   库版（9 个实参）：{ 库, cardTargetting, targetCard, byPlayFromHand, __WorldContext, out,out,out,out }
        // 只按名字查表会把库版调用错路由到卡版实现上。所以这类名字按实参个数
        // 分流：个数对不上就放行给下面的接收者分派（最终到规则库）。
        if (ClientLibrary(f, a) is { } result) return result;
        if (ZoneBinding(f, a) is { } bound) return bound;
        if (Client161(f, a) is { } handled) return handled;
        if (Primitives.TryGetValue(f, out var impl))
        {
            if (!PrimitiveArity.TryGetValue(f, out var arity) || a.Length == arity) return impl(this, a);
        }

        // 2. 接收者判定
        var recv = a.Length > 0 ? a[0] : Val.Nothing;

        // 调用约定的差异必须在这里抹平：
        // H.Call 发出来的实参数组是 {接收者, 真实参数...}，
        // 而直译产物的函数体按 args[0] 开始绑定自己的形参（接收者单独走 self 形参）。
        // 所以转进去之前要去掉第 0 位；out 回写也跟着一起对齐。
        var rest = a.Length > 0 ? a[1..] : a;

        // 重入防护：同一个函数名在栈上连续出现 8 次就判定为转发壳死循环。
        // 蓝图的转发壳（A.Foo 里调 B.Foo，B 里又没有 Foo 于是落回 A.Foo）
        // 在静态分派下会无限递归；栈溢出会把整个进程带走，比记一笔未实现糟糕得多。
        _depth.TryGetValue(f, out var depth);
        depth++;
        _depth[f] = depth;
        try
        {
            if (depth > 8)
            {
                const string key = "(转发壳递归, 已截断)";
                Unhandled[key] = Unhandled.TryGetValue(key, out var d) ? d + 1 : 1;
                if (Verbose) Log($"转发壳递归截断: {f}");
                return null;   // 记为未处理，交给上层继续
            }

            var r = Dispatch(f, a, recv, rest);

            // 卡牌原生事件的默认体优先于「这张卡没实现」的判定：
            // 没覆盖不等于没实现，默认体必须执行（见 CardEventDefaults）。
            if (r is null && CardEventDefaults.TryGetValue(f, out var dflt)) return dflt(this, a);

            // BlueprintImplementableEvent is optional on a card. Missing dispatch on a
            // library, game state or notifier should remain visible in diagnostics.
            if (r is null && recv.O is KObj obj && (_byObj.ContainsKey(obj) || IsHqObj(obj))
                && f.StartsWith("On", StringComparison.Ordinal) && KnownAssetFunctions.Contains(f))
                return Val.Nothing;
            return r;
        }
        finally
        {
            if (--depth <= 0) _depth.Remove(f);
            else _depth[f] = depth;
        }
    }

    /// <summary>同名调用的当前递归深度（转发壳防护用）。</summary>
    private readonly Dictionary<string, int> _depth = new(StringComparer.Ordinal);

    /// <summary>
    /// 单次效果调用的宿主调用预算（见 <see cref="Handle"/> 的说明）。
    /// 典型动作在千次量级，20 万是很宽的界 —— 只有死循环会碰到它。
    /// </summary>
    public int CallBudget = 200_000;

    private long _calls;

    /// <summary>本次效果调用是否因超预算被中断。</summary>
    public bool BudgetTripped { get; private set; }

    /// <summary>进入一个顶层效果调用前重置预算。</summary>
    public void ResetBudget() { _calls = 0; BudgetTripped = false; }

    /// <summary>记一次「效果超预算被中断」。这类中断意味着有卡牌效果跑不完，必须留痕。</summary>
    public void NoteBudgetTrip()
    {
        const string key = "(效果调用超预算, 已中断)";
        Unhandled[key] = Unhandled.TryGetValue(key, out var n) ? n + 1 : 1;
    }

    /// <summary>
    /// 所有直译资产定义过的函数名并集。
    /// 用来区分「真的缺宿主实现」和「这个接收者没实现该事件」，见 <see cref="Handle"/>。
    /// </summary>
    private static readonly HashSet<string> KnownAssetFunctions = BuildKnownAssetFunctions();

    private static HashSet<string> BuildKnownAssetFunctions()
    {
        var s = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in FnIndex.Assets)
            foreach (var n in kv.Value.Keys) s.Add(n);
        return s;
    }

    /// <summary>
    /// 「卡牌原生事件」的默认实现 —— 卡没有覆盖这个函数时该返回什么。
    ///
    /// <para>
    /// 这类函数是 <c>BlueprintNativeEvent</c>：C++ 侧有默认函数体，蓝图**可选**覆盖。
    /// 宿主在卡没覆盖时返回 <c>Nothing</c> 是错的 —— 那等于把默认体丢掉。
    /// 最典型的是 <c>OnCardDealDamage_ModifyDamageDealt</c>：24 张卡覆盖了它，
    /// 其余 1614 张没有；默认体是「不修改伤害」，返回 Nothing 会让伤害变成 0，
    /// 于是**所有战斗都不掉血**。
    /// </para>
    /// </summary>
    private static readonly Dictionary<string, Func<EngineHost, Val[], Val?>> CardEventDefaults =
        new(StringComparer.Ordinal)
        {
        // Query overrides on individual card assets take precedence over base-class defaults.
        ["GetBeforeAttackDamage"] = (_, a) => Out(a, 0),
        ["GetBeforeAttackAttackBuff"] = (_, a) => Out(a, 0),
        ["GetBeforeAttackDefenseBuff"] = (_, a) => Out(a, 0),
        ["GetPassiveDefenseBuff"] = (_, a) => Out(a, 0),
        ["FilterCardsToScry"] = (_, a) => Out(a, true),
        // CardPlayedFromHand 0x0323 是可选自事件。1.61 无卡覆盖它。
        // 优先按资产分派，缺少覆盖时继续派送 OnOtherCovertCardPlayedFromHand。
        ["OnCovertCardPlayedFromHand"] = (_, _) => Val.Nothing,
        ["OnCardLocationMoved"] = (_, _) => Val.Nothing,
        ["OnReceiveDamage"] = (_, _) => Val.Nothing,
            ["OnBeforeGainDefense"] = (_, a) => Out(a, false),
            // void OnCardDealDamage_ModifyDamageDealt(UBaseCardObject* toCard, int32 damage,
            //        bool fromAttack, bool fromFight, int32& newDamage)
            // 实参（含接收者）：a[0]=接收者(这张卡) a[1]=toCard a[2]=damage
            //                  a[3]=fromAttack a[4]=fromFight a[5]=out newDamage
            ["OnCardDealDamage_ModifyDamageDealt"] = (h, a) =>
            {
                Val.TrySetOut(a[^1], a.Length > 2 ? a[2] : Val.Nothing);
                return Val.Nothing;
            },

            // void OnBeforeRetreat(bool& stopAction)
            // 实参（含接收者）：a[0]=接收者(要被送回手牌的那张卡) a[1]=out stopAction
            //
            // 和上面那条同类：原生事件、C++ 侧有默认体，卡牌**可选**覆盖。
            // 默认体是「不阻止」→ 写 false。一张卡都没覆盖它（FnIndex 里没有这个名字），
            // 所以宿主必须给出默认体；返回 Nothing 会让调用方把 stopAction 读成空值。
            // 这条路径以前跑不到（by-ref 缺陷让 ApplyMakeCardRetreat 提前返回），
            // 修好之后才第一次出现在 Unhandled 里。
            ["OnBeforeRetreat"] = (h, a) =>
            {
                Val.TrySetOut(a[^1], Val.False);
                return Val.Nothing;
            },
        };

    /// <summary>
    /// 规则库兜底：<c>cardsCheckFunctions</c> 是一组**全局静态**导出函数，
    /// 蓝图里既可能不带接收者调，也可能拿 <c>cardFunction</c> 当接收者调。
    /// 所以 2a/2b/2c 在自己查不到时，必须**先问它再放弃** ——
    /// 否则规则库的导出函数只在「接收者为空」这一种情况下可达，
    /// 表现为 CanAttack 能跑、但它内部以 cardFunction 为接收者调的
    /// CanOtherCardBeTargetted 静默失效（原因字符串为空、canAttack=false）。
    ///
    /// <c>FnIndex.Find</c> 只命中规则库真实导出的那几个名字，不会抢别的函数。
    /// </summary>
    private Val? RuleLibraryFallback(string f, Val[] rest)
    {
        var rule = FnIndex.Find("cardsCheckFunctions", f);
        // 必须写成显式 if —— 不能写成 `rule is null ? null : rule(...)`。
        // Val 是 struct，那个三元表达式的类型会被推断成 Val（不是 Val?），
        // 于是 null 变成 default(Val) 也就是 Val.Nothing，HasValue=true。
        // 后果是「未命中」被当成「已处理并返回 none」，Host.Call 不再往下走内建表，
        // 所有非原语的内建函数（Not_PreBool / Array_Length / SelectInt / Conv_* …）
        // 全部静默失效。曾因此让 MakeVeteran 的 !IsVeteran 变成空值而整条老兵链断掉。
        if (rule is null) return null;
        return rule(this, Val.Ref(CardFunctions), rest);
    }

    /// <summary>
    /// 调用卡牌的资产函数并在返回后刷新镜像。
    /// </summary>
    private Val RunCardFn(Func<IHost, Val, Val[], Val> fn, KObj card, Val recv, Val[] rest)
    {
        var r = fn(this, recv, rest);
        SyncBack(card);
        return r;
    }

    private Val? Dispatch(string f, Val[] a, Val recv, Val[] rest)
    {

        // 2a. cardFunction.* → 转译出来的 BP_CardFunctions（它自己还会继续 H.Call）
        if (recv.O is KObj cf && ReferenceEquals(cf, CardFunctions))
        {
            if (f == "ConvertCard" && rest.Length == 6) return ConvertInstances(recv, rest);
            var fn = FnIndex.Find("BP_CardFunctions", f);
            if (fn is not null) return fn(this, Val.Ref(CardFunctions), rest);

            var fn2 = FnIndex.Find("BP_GameState_Battle", f);
            if (fn2 is not null) return fn2(this, Val.Ref(CardFunctions), rest);
            return RuleLibraryFallback(f, rest);
        }

        // 2b. GameStateRef.* → 转译出来的 BP_GameState_Battle
        if (recv.O is KObj gs && ReferenceEquals(gs, GameStateRef))
        {
            var fn = FnIndex.Find("BP_GameState_Battle", f);
            if (fn is not null) return fn(this, Val.Ref(GameStateRef), rest);
            return RuleLibraryFallback(f, rest);
        }

        // 2c. 卡牌成员：先查卡自己的资产（事件与 ubergraph），再查 BP_CardFunctions
        if (ReferenceEquals(recv.O, Notifier) &&
            (f.StartsWith("Notify", StringComparison.Ordinal) || f == "HandleRemoveAlpine"))
            return Val.Nothing;
        if (recv.O is KObj co)
        {
            // 事件存根转进 ubergraph 用的是 EX_LocalFinalFunction，
            // 接收者就是这张卡自己，而函数名里带着资产名，可以直接定位。
            if (f.StartsWith("ExecuteUbergraph_", StringComparison.Ordinal))
            {
                var uber = FnIndex.Find(f["ExecuteUbergraph_".Length..], f);
                if (uber is not null) return RunCardFn(uber, co, recv, rest);
            }

            var assetId = _byObj.TryGetValue(co, out var card) ? card.Id : co.Get("defId").AsStr();
            if (!string.IsNullOrEmpty(assetId))
            {
                var fn = FnIndex.Find(assetId, f);
                if (fn is not null)
                {
                    if (card != null && CardDispatch.TryTrigger(f, out var trigger))
                    {
                        Engine.RecordBlueprintTrigger();
                        if (TraceFire) OnTriggerFired?.Invoke(trigger, assetId);
                    }
                    return RunCardFn(fn, co, recv, rest);
                }
            }
            var shared = FnIndex.Find("BP_CardFunctions", f);
            if (shared is not null) return shared(this, Val.Ref(CardFunctions), rest);
            return RuleLibraryFallback(f, rest);
        }


        // 2d. UtilityFunctions.* —— 蓝图里以「库引用」当接收者的静态工具函数
        //（GetLogic / GetGameState / FetchAllCardsWithEventTrigger …）。
        // 接收者由 EX_ObjectConst 生成，是 VKind.Obj 里装的一个字符串（不是 VKind.Str），
        // 所以用 AsStr() 取名字，并在 2e 的 null 分支之前接住。
        if (recv.O is string libName && libName.EndsWith("UtilityFunctions", StringComparison.Ordinal))
        {
            var uf = FnIndex.Find(libName, f) ?? FnIndex.Find("UtilityFunctions", f);
            if (uf is not null) return uf(this, Val.Ref(Logic), rest);
            return null;
        }

        // 2e. 没有接收者的静态调用：蓝图里经 GameStateRef / cardFunction 调的
        if (recv.O is null)
        {
            // 客户端的规则库是一组静态函数（<c>cardsCheckFunctions</c>），
            // 在蓝图里不带接收者直接调。不在这里接住的话，
            // CanAttack 内部调的 CanSelectAsTarget 会静默变成空操作 ——
            // 表现是「原因字符串为空、canAttack 为 false」，很难定位。
            var rule = FnIndex.Find("cardsCheckFunctions", f);
            if (rule is not null) return rule(this, Val.Ref(CardFunctions), rest);

            // UtilityFunctions 那一族是静态工具（GetLogic / GetGameState …），
            // 同样不带接收者调。
            var util = FnIndex.Find("UtilityFunctions", f);
            if (util is not null) return util(this, Val.Ref(Logic ?? GameStateRef), rest);

            var fn = FnIndex.Find("BP_GameState_Battle", f);
            if (fn is not null) return fn(this, Val.Ref(GameStateRef), rest);
            var fn3 = FnIndex.Find("BP_CardFunctions", f);
            if (fn3 is not null) return fn3(this, Val.Ref(CardFunctions), rest);
        }

        // 2f. 最后兜底：客户端规则库（cardsCheckFunctions）是**全局静态**函数集，
        //     蓝图里既可能不带接收者调（走 2e），也可能拿 cardFunction 当接收者调
        //     （走 2a）。2a/2b/2c 找不到时若直接 return null，规则库的导出函数就
        //     只在「接收者为空」这一种情况下可达 —— 表现是 CanAttack 能跑，但它
        //     内部以 cardFunction 为接收者调的 CanOtherCardBeTargetted 静默失效。
        //     FnIndex.Find 只命中规则库真实导出的那几个名字，不会抢别的函数。
        return RuleLibraryFallback(f, rest);
    }

    // ===================== 引擎原语 =====================

    /// <summary>引擎原语表里的所有函数名（给完备性审计用）。</summary>
    public static IReadOnlyCollection<string> PrimitiveNames => Primitives.Keys.ToList();
    internal static IEnumerable<string> OptionalEventNames => CardEventDefaults.Keys;

    /// <summary>
    /// 把引擎原语表暴露成只读名字集合。审计要判断「一个调用目标有没有地方接」，
    /// 原语是其中一类接收方，所以需要能问到它的键。
    /// </summary>

    /// <summary>
    /// 真正接触 GameState 的叶子函数。名字取自实测调用频次最高的那批
    /// （见 _transpile-report.txt），按「改状态」优先收录。
    /// 不在表里的调用会被记为未实现，不会静默变成空操作。
    /// </summary>
    /// <summary>
    /// 少数「同名不同重载」的原语：值是该原语接受的实参个数（含接收者）。
    ///
    /// 存在的理由是 <c>CanOtherCardBeTargetted</c> 这类名字：它在 UHT 里是
    /// <c>UBaseCardObject</c> 的原生成员函数，规则库 <c>cardsCheckFunctions</c> 里
    /// 又导出过一个同名静态函数，两者接收者与参数表都不同。只按名字查原语表
    /// 会把库版调用错路由成卡版，所以这里登记卡版的实参个数，
    /// 对不上的实参个数放行给接收者分派。
    /// </summary>
    private static readonly Dictionary<string, int> PrimitiveArity = new(StringComparer.Ordinal)
    {
        ["CanOtherCardBeTargetted"] = 8,
    };

    private static readonly Dictionary<string, Func<EngineHost, Val[], Val?>> Primitives =
        new(StringComparer.Ordinal)
        {
            // ---------- 查询 ----------
            // 注意：这一族在 UHT 里几乎都是 `void X(bool& out)` 纯 out 形参。
            // 写成 `return Val.Of(...)` 的话调用方读的是 out 槽，恒为 false。
            // 客户端规则库的第一步就是 `if (!IsValid(target)) return;`，
            // 所以这里错一个，整条规则就静默走空分支（can=false、reason 为空）。
            // IsValid 是 KismetSystemLibrary 的**按值返回**函数
            //（调用点是 `L[x] = H.Call("IsValid", {库, 对象})`，没有 out 实参）。
            // 所以这里必须 return 值，不能写 out 槽 —— 两者混了就会恒 false。
            ["IsValid"] = (h, a) => Val.Of(h.Card_(a[1]) is not null
                                           || a[1].O is KObj ko && (ko.ClassName.Length > 0 || ko.Fields.Count > 0)),

            ["IsLocatedOnBoard"] = (h, a) =>
            {
                var c = h.Card_(a[0]);
                return Out(a, c is { Loc: Loc.Board or Loc.Frontline } ||
                    a[0].O is KObj obj && h.IsHqObj(obj) && obj.Get("location").AsInt() is 5 or 6 or 7);
            },

            // 下面这几个在 UHT 里都是 `void X(bool& isIt)` —— 纯 out 形参，没有返回值。
            // 曾经写成 `Val.Of(...)` 直接返回，但调用方读的是 out 槽
            // （`CallFunc_IsUnit_isIt`），于是永远读到空值 false。
            // 影响面很大：客户端 CanAttack 的第一步就是
            // `if (!IsUnit(attackerCard)) -> not_a_unit`，
            // 所以整个规则库对所有单位都会回「不能打」。
            //
            // 判断依据是**调用点形态**，不是名字：
            //   out 型   -> `H.Call("X", { ..., Val.Out(...) })`  必须写 out 槽
            //   返回型   -> `L[x] = H.Call("X", { ... })`         必须 return
            // 两者搞反都会静默恒 false。IsValid 就属于返回型（KismetSystemLibrary）。
            ["IsUnit"] = (h, a) => Out(a, h.Definition(a[0])?.IsUnit ?? false),
            ["IsInfantry"] = (h, a) => Out(a, h.Definition(a[0])?.Type == CardType.Infantry),
            ["IsTank"] = (h, a) => Out(a, h.Definition(a[0])?.Type == CardType.Tank),
            ["IsFighter"] = (h, a) => Out(a, h.Definition(a[0])?.Type == CardType.Fighter),
            ["IsBomber"] = (h, a) => Out(a, h.Definition(a[0])?.Type == CardType.Bomber),
            ["IsArtillery"] = (h, a) => Out(a, h.Definition(a[0])?.Type == CardType.Artillery),
            ["IsOrder"] = (h, a) => Out(a, h.Definition(a[0])?.IsOrder ?? false),
            ["IsLocation"] = (h, a) => Out(a, h.Card_(a[0])?.IsLocation == true || a[0].O is KObj obj && h.IsHqObj(obj)),

            ["GetCardFromID"] = (h, a) =>
            {
                var id = (int)a[1].AsInt();
                var c = h.Engine.S.FindCard(id);
                // 静态卡（GetStaticCard 造的，负数 id）也要能按 id 找回来 ——
                // Develop / 选手牌的第二段回调就是拿着候选卡的 id 回来的。
            var v = id == LeftHqId ? h.CurrentHq(Side.Left)
                  : id == RightHqId ? h.CurrentHq(Side.Right)
                  : c is not null ? Val.Ref(h.Obj(c))
                      : id < 0 && h._staticById.TryGetValue(id, out var sk) ? Val.Ref(sk)
                      : Val.Nothing;
                Val.TrySetOut(a[^1], v);
                return Val.Nothing;
            },

            // UHT: void GetOppositeSide(ESideEnum& oppositeSide)
        // 是 BaseCardObject 的成员，用 this 的阵营取反 —— a[0] 是卡，a[1] 是 out 槽。
        ["GetOppositeSide"] = (h, a) =>
        {
                var s = h.Card_(a[0])?.Owner ?? (Side)Num(a[0], "side");
            return Out(a, (int)GameState.Foe(s));
        },
            ["GetSide"] = (h, a) => Out(a, (int)(h.Card_(a[0])?.Owner ?? (Side)Num(a[0], "side"))),

            // ---------- 类型 / 属性判定（全部 out 形参，无返回值） ----------
            // 签名取自 UHT：void IsAirUnit(bool& isIt) 这类。
            // 注意 out 槽在实参数组里的位置 —— 有形参的在末尾，无形参的就在 a[1]。
            // IsVeteran 读两处：引擎权威位 + 客户端写进 JSON 的那份
            //（MakeVeteran 用 JSON_SetBool 写 "veteran"，见那里的说明）。
            // 只读一处会在两条写入路径之间漏掉状态。
            ["IsVeteran"] = (h, a) =>
            {
                var c = h.Card_(a[0]);
                return Out(a, c is not null && c.Veteran);
            },
            // getHasVeteranUpgrade 问的是「能不能升级成老兵」，不是「已经是老兵」。
            // 以前错读成 Veteran，导致 MakeVeteran 的守卫
            //   !IsVeteran(card) && getHasVeteranUpgrade(card)
            // 变成 !Veteran && Veteran —— 恒为假，老兵机制整条失效。
            ["getHasVeteranUpgrade"] = (h, a) => Out(a, h.Card_(a[0])?.Def?.HasVeteranUpgrade ?? false),
            ["IsAirUnit"] = (h, a) =>
            {
                var t = h.Definition(a[0])?.Type;
                return Out(a, t is CardType.Fighter or CardType.Bomber);
            },
            // void IsAntiAir(bool& isIt) —— UHT 原生。客户端 ETypeEnum 里有 antiair，
            // 但当前卡池 1906 张里没有任何一张是这个类型，所以实际恒为 false；
            // 仍然按类型判，数据一变就自动生效。
            ["IsAntiAir"] = (h, a) => Out(a, h.Definition(a[0])?.Type == CardType.AntiAir),
            ["IsGroundUnit"] = (h, a) =>
            {
                var t = h.Definition(a[0])?.Type;
                return Out(a, t is CardType.Infantry or CardType.Tank or CardType.Artillery);
            },
            ["IsLocatedInHand"] = (h, a) => Out(a, h.Card_(a[0])?.Loc == Loc.Hand),
            ["IsSameSideUnit"] = (h, a) =>
            {
                var c = h.Card_(a[0]);
                return Out(a, c is not null && c.Owner == (Side)a[1].AsInt());
            },
            ["IsUnrevealedCovertCard"] = (h, a) =>
            {
                var c = h.Card_(a[0]);
                return Out(a, c?.Covert == true);
            },
            ["getHasAlpine"] = (h, a) => Out(a, h.Card_(a[0])?.Has(Kw.Alpine) == true),
            ["getHasGameplayTag"] = (h, a) =>
            {
                // getHasGameplayTag(inputTag, out hasTag)
                var c = h.Card_(a[0]);
                var tag = TagName(a[1]);
                var explicitTags = a[0].O is KObj obj ? AsArr(obj.Get("GameplayTags")) : null;
                if (explicitTags != null && explicitTags.Any(t => MatchesTag(t.AsStr(), tag, false))) return Out(a, true);
                return Out(a, c != null && TagMatch(c, tag));
            },
            ["CustomName2HasAttribute"] = (h, a) =>
            {
                // 自定义卡名后缀形如 "name_attr1_attr2"，判断是否含某个属性标记。
                var c = h.Card_(a[0]);
                var attr = a[1].AsStr();
                var name = h.Obj(c)?.Get("customName").AsStr() ?? "";
                return Out(a, name.Contains(attr, StringComparison.OrdinalIgnoreCase));
            },
            // getAndDecrypt* 系列：既要认场上的实体卡，也要认静态卡（老兵版本）。
        // 实体卡走 Card_ 拿实时值，静态卡退回镜像字段。
        ["getAndDecryptAttack"] = (h, a) => Out(a, h.Card_(a[0]) is { } ac ? ac.Attack : Num(a[0], "attack")),
            ["getTotalAttack"] = (h, a) => Out(a, h.Card_(a[0]) is { } tc ? GameEngine.CombatPower(tc) : 0),
            ["getTotalHeavyArmor"] = (h, a) => Out(a, h.Card_(a[0]) is { } hc ? hc.HeavyArmor : Num(a[0], "heavyArmor")),
            ["IsDamaged"] = (h, a) =>
            {
                var c = h.Card_(a[0]);
                return Out(a, c is not null && c.Defense < c.MaxDefense);
            },
            ["IsExile"] = (h, a) => Out(a, false),   // 放逐：引擎暂未建模，恒 false
            ["HasBond"] = (h, a) => Out(a, h.Card_(a[0])?.Has(Kw.Bond) == true),
            ["GetCombatKeywords"] = (h, a) =>
            {
                // GetCombatKeywords(out TArray<ECombatKeyword> Keywords, out int32 numberOfKeywords)
                var kws = new List<Val>();
                var c = h.Card_(a[0]);
                if (c is not null)
                {
                    if (c.Has(Kw.Fury)) kws.Add(Val.Of("Fury"));
                    if (c.Has(Kw.Guard)) kws.Add(Val.Of("Guard"));
                    if (c.Has(Kw.Ambush)) kws.Add(Val.Of("Ambush"));
                    if (c.Has(Kw.Blitz)) kws.Add(Val.Of("Blitz"));
                }
                // 两个 out 槽：数组在前、个数在后
                Val.TrySetOut(a[^2], Val.Ref(new KArr(kws)));
                Val.TrySetOut(a[^1], Val.Of(kws.Count));
                return Val.Nothing;
            },
            // UBaseCardObject::CanBeTargetted —— 卡牌自身的「可被指定为目标」判定。
            //
            // 布局（UHT: void CanBeTargetted(bool& canIt, FString& Reason,
            //        FString& reasonParam1, FString& reasonParam2,
            //        UBaseCardObject* targettingCard, bool byPlayFromHand)）：
            //   a[0]=接收者(被指定的卡) a[1]=out canIt a[2]=out Reason
            //   a[3]=out reasonParam1 a[4]=out reasonParam2
            //   a[5]=targettingCard a[6]=byPlayFromHand
            // 注意：四个 out 槽漏写任何一个，调用方都会读到空值 ——
            // 它的调用点拿 canIt 去和 isSuppressed 做 OR，读不到就等于
            // 「任何卡都不能被指定」，整条选目标链路静默失败。
            //
            // **诚实标注**：这是 BlueprintNativeEvent，真实实现编译在游戏二进制里，
            // 随附的 H:\kards\Source 是只有接口、函数体全空的桩（BaseCardObject.cpp:596
            // 的 CanBeTargetted_Implementation 就是空体）。所以下面这套判定是**按
            // 调用点语义 + 卡面属性词汇推断**的，不是原样移植。默认放行，只对能在
            // 数据里找到依据的限制拦截；发现新的限制条件时应在此处补充。
            ["CanBeTargetted"] = (h, a) =>
            {
                var target = h.Card_(a[0]);
                var by = h.Card_(a[5]);
                var canIt = true;
                var reason = "";
                var p1 = "";
                var p2 = "";

                if (target is not null)
                {
                    // 卡面属性 cantBeTargetedByEnemyOrder：敌方指令牌不能指定它。
                    // （cards.json 里 5 张，串名与规则库的
                    //   cant_be_targeted_by_enemy_orders 对应。）
                    if (by is not null && by.IsOrder && by.Owner != target.Owner
                        && HasAbilityToken(h, target, "cantBeTargetedByEnemyOrder"))
                    {
                        canIt = false;
                        reason = "cant_be_targeted_by_enemy_orders";
                        p1 = by.Def?.Id ?? "";
                    }
                    // 被抑制的卡没有防御性能力，由调用方 `isSuppressed || canIt` 放行，
                    // 这里不重复拦截。
                }

                Val.TrySetOut(a[1], Val.Of(canIt));
                Val.TrySetOut(a[2], Val.Of(reason));
                Val.TrySetOut(a[3], Val.Of(p1));
                Val.TrySetOut(a[4], Val.Of(p2));
                return Val.Nothing;
            },
            // UBaseCardObject::CanOtherCardBeTargetted —— **卡版**（8 个实参）：
            //   a[0]=接收者(这张卡) a[1..4]=out canIt/Reason/p1/p2
            //   a[5]=targettingCard a[6]=targetCard a[7]=byPlayFromHand
            // 规则库里同名函数（9 个实参）另走接收者分派，见 PrimitiveArity 的说明。
            //
            // 调用点在 CanOtherCardBeTargetted（库版）的循环里：遍历「注册了事件
            // 触发点 2」的卡，任何一张返回 false 就整体否决（L1005 直接跳失败）。
            // 所以这是个**否决位**，默认必须放行，否则所有目标都会被否掉。
            //
            // **诚实标注**：这是 BlueprintNativeEvent，真实实现编译在游戏二进制里
            //（随附 Source 是函数体全空的桩，BaseCardObject.cpp:590 就是空体），
            // 没有任何蓝图覆盖它（Generated 里查不到定义）。因此这里实现为
            // 「不否决」的默认行为，是按调用点语义推断的，不是原样移植。
            ["CanOtherCardBeTargetted"] = (h, a) =>
            {
                Val.TrySetOut(a[1], Val.True);
                Val.TrySetOut(a[2], Val.Of(""));
                Val.TrySetOut(a[3], Val.Of(""));
                Val.TrySetOut(a[4], Val.Of(""));
                return Val.Nothing;
            },
            // 按**客户端位置枚举**取该位置上的所有卡。
            //
            // 实参（含接收者）：a[0]=接收者 a[1]=location
            //   a[2]=out QtyInLocation a[3]=out isLocationFull a[4]=out AllCardsInLocation
            //   a[5]=out FirstCard a[6]=out fetchedCardsIDs
            //
            // **注意是 5 个 out，不是 3 个**。曾经按「数组在 a[^1]」写，结果写进了
            // fetchedCardsIDs，而调用方读的是 AllCardsInLocation —— 拿到空数组，
            // 遍历恒不执行。所以这里按 a[^5..^1] 全部填满，不再依赖个数假设。
            //
            // 为什么必须有：客户端的 UpdateGuarded（掩护重算）就是靠它遍历
            // 支援线上的卡，再按 locationNumber ±1 找相邻的 Guard 单位。
            // 缺了它掩护状态永远算不出来，而且不报错、不进 Unhandled。
            // （UHT 里没有它，是蓝图侧的原生实现，所以只能在这里按语义补。）
            ["FetchCardsByLocation"] = (h, a) =>
            {
                var list = h.CardsInClientLocation((int)a[1].AsInt());
                var vals = list.Select(c => Val.Ref(h.Obj(c))).ToList();
                // isLocationFull 必须按**真实容量**答，不能恒 false：
                // 「撤退」（MakeCardRetreat）就是靠它决定「退到支援线」还是「支援线满了改回手牌」，
                // 恒 false 会让所有撤退都往支援线塞，行容量被突破。
                var loc = (int)a[1].AsInt();
                var cap = loc is 3 or 4 ? Rules.MaxCardsOnHand : loc is 5 or 6 ? Rules.MaxSupportUnits : Rules.MaxCardsPerRow;
                var full = list.Count >= cap;
                // The HQ occupies a slot in the client's ordered support line.
                if (loc is 5 or 6)
                {
                    var side = loc == 5 ? Side.Left : Side.Right;
                    vals.Insert(Math.Clamp(h.Engine.S.Player(side).HqIndex, 0, vals.Count), h.CurrentHq(side));
                }
                if (a.Length >= 7)
                {
                    Val.TrySetOut(a[^5], Val.Of(vals.Count));
                    Val.TrySetOut(a[^4], Val.Of(full));
                    Val.TrySetOut(a[^3], Val.Ref(new KArr(vals)));
                    Val.TrySetOut(a[^2], vals.Count > 0 ? vals[0] : Val.Nothing);
                    Val.TrySetOut(a[^1], Val.Ref(new KArr(vals.Select(v => h.GetMember(v, "cardID")))));
                }
                else
                {
                    // 老的三 out 形态（少数调用点）
                    Val.TrySetOut(a[^3], Val.Of(vals.Count));
                    Val.TrySetOut(a[^2], Val.Of(full));
                    Val.TrySetOut(a[^1], Val.Ref(new KArr(vals)));
                }
                return Val.Nothing;
            },
            // UHT: void GetAdjacentCards(UBaseCardObject* card, bool includeCovertCards,
            //                            TArray<UBaseCardObject*>& adjacentCards)
            // 布局：a[0]=接收者 a[1]=card a[2]=includeCovertCards a[3]=out
            //
            // 相邻 = 同一客户端位置内、locationNumber 相差 1。
            // 这是掩护（Guard）判定的核心：UpdateGuarded 对每张**没有** Guard 的卡
            // 调它找邻居，邻居里有 Guard 就把这张卡标成 isBeingGuarded。
            // 缺了它这个查找恒为空，掩护永远算不出来，而且不报错、不进 Unhandled。
            ["GetAdjacentCards"] = (h, a) =>
            {
                var c = h.Card_(a[1]);
                var includeCovert = a[2].AsBool();
                var res = new List<Val>();
                if (c is not null)
                {
                    foreach (var o in h.CardsInClientLocation(ClientLocation(c)))
                    {
                        if (ReferenceEquals(o, c)) continue;
                        if (Math.Abs(o.LocationNumber - c.LocationNumber) != 1) continue;
                        if (!includeCovert && o.Covert) continue;
                        res.Add(Val.Ref(h.Obj(o)));
                    }
                }
                Val.TrySetOut(a[^1], Val.Ref(new KArr(res)));
                return Val.Nothing;
            },
            ["HasCustomAbility"] = (h, a) =>
            {
                var c = h.Card_(a[0]);
                var ability = a[1].AsStr();
                return Out(a, c != null && (ability == "canOperateWhilePinned" && c.CanOperateWhilePinned || h.HasPermission(c, ability)));
            },

            // ---------- 原生「不能攻击 / 不能被攻击」判定 ----------
            // 这四个是 C++ 原生（BaseCardObject.h 里有声明、没有蓝图实现），
            // 语义是读卡上的自定义能力标记。单卡可以用它们给自己加禁令，
            // 例如「本回合不能攻击」「不能被地面单位攻击」。
            //
            // 客户端规则库 CanAttack 直接调它们，缺了就会把该否决的攻击放过去。
            ["HasCantAttack"] = (h, a) =>
            {
                // HasCantAttack(out bool hasIt)
                var c = h.Card_(a[0]);
                return Out(a, c is not null && HasAbilityToken(h, c, "cantAttack"));
            },
            ["HasCantAttackType"] = (h, a) =>
            {
                // HasCantAttackType(const FString& cardType, out bool hasIt)
                var c = h.Card_(a[0]);
                var type = a[1].AsStr();
                return Out(a, c is not null && HasAbilityToken(h, c, "cantAttack" + type));
            },
            ["HasCantBeAttackedBy"] = (h, a) =>
            {
                // HasCantBeAttackedBy(const FString& unitType, out bool hasIt)
                var c = h.Card_(a[0]);
                var type = a[1].AsStr();
                return Out(a, c is not null && (HasAbilityToken(h, c, "cantBeAttackedBy:" + type)
                    || HasAbilityToken(h, c, "cantBeAttackedBy" + type)));
            },
            ["HasAttackLeft"] = (h, a) => Out(a, h.Card_(a[0])?.AttacksLeft > 0),
            ["HasCustomAbilityFromCard"] = (h, a) =>
            {
                // HasCustomAbilityFromCard(ability, giverID, out doesIt)
                var c = h.Card_(a[0]);
                var ability = a[1].AsStr();
                return Out(a, c != null && h.HasPermission(c, ability, (int)a[2].AsInt()));
            },
            ["CustomName2Add"] = (h, a) =>
            {
                // 往自定义名后缀上追加一个属性标记，逗号分隔。
                var c = h.Card_(a[0]);
                if (c is not null)
                {
                    var k = h.Obj(c);
                    var cur = k.Get("customName").AsStr();
                    k.Set("customName", Val.Of(cur.Length == 0 ? a[1].AsStr() : cur + "," + a[1].AsStr()));
                }
                return Val.Nothing;
            },
            ["HasCampaignUpgrade"] = (h, a) => Out(a, false),   // 战役升级：无头模拟里恒为未升级
            ["GetCampaignStrategy"] = (h, a) => Out(a, 0),
            ["GetEnumeratorUserFriendlyName"] = (h, a) => Val.Of(EnumLabel(a[1].AsStr(), a[2].AsInt())),

            // ---------- 纸牌属性（Has* 系列，客户端来自卡牌 CDO 的 tag/关键字）----------
            // 注意这些是「卡牌定义上的静态属性」，不是场上单位的临时状态。
            ["getHasFury"] = (h, a) => Out(a, HasKw(h.Card_(a[0]), Kw.Fury)),
            ["getHasGuard"] = (h, a) => Out(a, HasKw(h.Card_(a[0]), Kw.Guard)),
            ["getHasBlitz"] = (h, a) => Out(a, HasKw(h.Card_(a[0]), Kw.Blitz)),
            ["getHasSmokescreen"] = (h, a) => Out(a, HasKw(h.Card_(a[0]), Kw.Smokescreen)),
            ["getHasAmbush"] = (h, a) => Out(a, h.Card_(a[0]) is { } ambusher && ambusher.Has(Kw.Ambush)
                && (!h._depth.ContainsKey("CalculateDamageDealt") || !ambusher.DefendedThisTurn)),
            // Shock 在客户端是卡上的 hasShock 标志位（31 张卡带它，也会被效果动态赋予）。
            // 它在 CalculateDamageDealt 里决定「命中后压制目标」，缺了整条 Shock 机制失效。
            ["getHasShock"] = (h, a) => Out(a, HasKw(h.Card_(a[0]), Kw.Shock)),
            // Immune：CDO 里没有静态标志位，只能被效果赋予，所以读实体关键字即可。
            ["getHasImmune"] = (h, a) => Out(a, HasKw(h.Card_(a[0]), Kw.Immune)),
            // Pincer（钳形）：卡上带 hasPincer 就算「有钳形效果」，15 张卡带它。
            ["hasActivePincerEffect"] = (h, a) => Out(a, HasKw(h.Card_(a[0]), Kw.Pincer)),
            ["getHasMobilize"] = (h, a) => Out(a, HasKw(h.Card_(a[0]), Kw.Mobilize)),

            // ---------- 位置 / 状态查询 ----------
            ["IsLocatedInDeck"] = (h, a) => Out(a, h.Card_(a[0])?.Loc == Loc.Deck),
            ["IsPinned"] = (h, a) => Out(a, h.Card_(a[0])?.Pinned ?? false),
            ["IsGotcha"] = (h, a) =>
            {
                // 反制指令：盖在场上、已激活。客户端用 gotchaActivated（int，>0 = 已激活）
                // 当 activeGotchas 映射的排序键 —— 以前宿主读的是一个谁都不写的
                // "gotcha" 布尔字段，于是 50 张反制指令永远不触发。
                var c = h.Card_(a[0]);
                return Out(a, c is not null && c.GotchaActivated > 0);
            },
            ["ApplyGameplayEffect"] = (h, a) => h.ApplySideEffect(a),
            ["RemoveGameplayEffectByInstigator"] = (h, a) => h.RemoveSideEffect(a),
            ["DoesEffectTagExist"] = (h, a) => Val.Of(h.EffectExists(a[0].O as KObj, TagName(a[1]))),
            ["ShouldGotchaTrigger"] = (h, a) =>
            {
                // 参数：(triggerCard, out shouldIt)。只有已激活且还在场上的反制卡才响应。
                var self = h.Card_(a[0]);
                var trigger = h.Card_(a[1]);
                var should = self is not null && self.GotchaActivated > 0 && !self.Destroyed &&
                    !h.HasSideEffect(self.Owner, "sideeffect.blockgotcha") &&
                    (trigger == null || trigger.Owner != self.Owner);
                return Out(a, should);
            },
            ["NotifyGotchaTriggered"] = (h, a) =>
            {
                // 旧规则库会自行派发 OnCounterMeasureTriggered，这里只同步反制区。
                if (h.Card_(a[1]) is { Loc: Loc.Counter } counter) h.Engine.Consume(counter, notify: false);
                return Val.Nothing;
            },
            ["Get Is Server Config"] = (h, a) => Out(a, false),
            ["GetClientSide"] = (h, a) => Out(a, (int)h.Engine.Perspective),

            // ---------- 攻防的「解密」读法 ----------
            // 客户端把 attack/defense 加密存着防内存修改；无头模拟直接读明文。
            ["getAndDecryptDefense"] = (h, a) => Out(a, h.Card_(a[0]) is { } dc ? dc.Defense : Num(a[0], "defense")),
            // setAndEncryptDefense(card, value, key1, key2, frameCount) —— 客户端把防御加密存，
            // 无头模拟直接写明文。缺了它「把防御设为 N」这类效果会静默失效。
            ["setAndEncryptDefense"] = (h, a) =>
            {
                if (h.Card_(a[0]) is { } c)
                {
                    c.Defense = Math.Max(0, (int)a[1].AsInt());
                    c.MaxDefense = Math.Max(c.MaxDefense, c.Defense);
                }
            else if (a[0].O is KObj hq && h.IsHqObj(hq))
            {
                var side = h.HqSideOf(hq);
                h.Engine.S.Player(side).Hq = Math.Max(0, (int)a[1].AsInt());
                h.CurrentHq(side);
            }
                return Val.Nothing;
            },
            ["getAndDecryptKreditBuff"] = (h, a) => Out(a, h.Card_(a[0])?.BuffCost ?? 0),
            ["setAndEncryptKreditBuff"] = (h, a) =>
            {
                var c = h.Card_(a[0]);
                if (c is not null) c.BuffCost = (int)a[1].AsInt();
                return Val.Nothing;
            },
            ["getKreditTempBuffAmount"] = (h, a) => Out(a, h.Card_(a[0])?.BuffCost ?? 0),
            // setAndEncryptKredit(card, value, key1, key2, frameCount) —— 客户端加密存，
            // 无头模拟直接写明文。缺了它「把费用设为 N」这类效果会静默失效。
            ["setAndEncryptKredit"] = (h, a) =>
            {
                if (h.Card_(a[0]) is { } c) c.KreditCost = Math.Max(0, (int)a[1].AsInt());
                return Val.Nothing;
            },
            // OnAfterKreditCostChanged(cardToChangeRef, instigatorID) —— 费用变更后通知
            // 响应者（触发点 id=45）。引擎侧对应的包装没人调用，所以在这里直接发。
            ["OnAfterKreditCostChanged"] = (h, a) =>
            {
                h.Engine.Fire(Trigger.OnOtherCardKreditCostChanged, h.Card_(a[0]));
                return Val.Nothing;
            },
            // IsChooseOneCard(card, out isIt) —— 是不是「三选一」卡（卡池里 48 张）。
            ["IsChooseOneCard"] = (h, a) => Out(a, h.Card_(a[0])?.Def?.ChooseOneCards.Count > 0),
            ["getTotalKreditCost"] = (h, a) =>
                Out(a, h.Card_(a[0]) is { } priced ? h.Engine.PlayCost(priced) : Num(a[0], "kredits")),
            ["getCardsBuffedByThisCard"] = (h, a) =>
            {
                // getCardsBuffedByThisCard(out cards)：本卡给出的加成落在哪些卡上。
                // 按来源记账之后这是精确查询，不再靠镜像里的单值 buffedBy 近似。
                var me = h.Card_(a[0])?.InstanceId ?? -1;
                var ids = me <= 0
                    ? Enumerable.Empty<Val>()
                    : h.Engine.S.AllCards()
                        .Where(c => h.HasBuffFrom(c, me))
                        .Select(c => Val.Of(c.InstanceId));
                Val.TrySetOut(a[^1], Val.Ref(new KArr(ids)));
                return Val.Nothing;
            },
            // GetCardsToTheLeft / GetCardsToTheRight **故意不在这里实现**。
            //
            // 它们本身就是 BP_CardFunctions 里的蓝图函数（形参 Card / unitsOnly /
            // includeCovert / out cards），语义是「同一 location 上、locationNumber
            // 更小（更大）的牌」。原语表里再写一份就等于把同一套规则实现两遍，迟早漂移；
            // 更何况引擎侧副本很容易漏掉蓝图里的那道守卫「本卡 location ∈ 场上（5/6/7）」，
            // 漏掉之后离场中的牌（location 已经变成弃牌堆）也能查出「左邻」，
            // 行为就和客户端不一样了。所以放行给 BP_CardFunctions，
            // 引擎只负责把 location / locationNumber 喂对（见
            // <c>GameEngine.RefreshLocationNumbers</c>）。

            // ---------- 战役 / 加密 / 静态数据：无头模拟里是空实现 ----------
            ["InitializeEncryption"] = (h, a) => Val.Nothing,
            // void GetEncryptionKey(FString& OutKey)：调用点读 out 槽。
            ["GetEncryptionKey"] = (h, a) => { Val.TrySetOut(a[^1], Val.Of("")); return Val.Of(""); },
            ["InitStaticGameplayTags"] = (h, a) => Val.Nothing,
            // void GetStaticCampaignName(FString cardName, FString& campaignName)：out 槽。
            ["GetStaticCampaignName"] = (h, a) => { Val.TrySetOut(a[^1], Val.Of("")); return Val.Of(""); },
            // void SetStaticCampaignName(FString cardName, FString campaignName)
            //   写的是「静态卡数据」上的战役归属，纯元数据；无头模拟不维护静态表，登记为 no-op。
            //   缺了它 42 次调用会进 Unhandled —— 这些路径以前是死的（by-ref 缺陷让
            //   调用方提前返回），修好之后才第一次跑到，所以必须在这里接住。
            ["SetStaticCampaignName"] = (h, a) => Val.Nothing,

            // ---------- 枚举助手 / 平台判定 ----------
            // void GetEnumeratorValueFromIndex(UEnum* Enum, uint8 Index, uint8& ReturnValue)
            // 这里用到的两个枚举（ECombatKeyword / EGameplayRestrictions，见
            // H:\kards\Source\*\.h）都是 0 起、无空洞的连续枚举，所以显示下标就是枚举值。
            // 换到有空洞的枚举上要补表，不能继续当恒等。
            ["GetEnumeratorValueFromIndex"] = (h, a) => a.Length > 2 ? a[2] : Val.Nothing,
            // 无头模拟不是编辑器。
            ["IsEditor"] = (h, a) => Val.False,
            // void BranchOnProviderWithEditorTestSupport(bool& Branches, bool bTestSupport)
            // 平台/编辑器测试分支：无头模拟走「否」。
            ["BranchOnProviderWithEditorTestSupport"] = (h, a) => Out(a, false),
            ["SetObjectiveCounter"] = (h, a) => Val.Nothing,
            ["NotiferStarCounterChanged"] = (h, a) => Val.Nothing,
            ["OnCreateCard"] = (h, a) => Val.Nothing,
            // bool GetDataTableRowFromName(DataTable*, FName RowName, FTableRowBase& OutRow)
            //
            // 无头模拟不加载 UDataTable，所以行内容由 Core.DataTables 提供。
            // 这张表必须真的有内容：card_event_mass_deployment 的 GetRandomKreditCombo
            // 是「随机取一个组合，取不到就重试」，返回空行会让那个循环永不退出。
            // 只被 UI / 平台函数引用的表返回 false，那是正确行为。
            ["GetDataTableRowFromName"] = (h, a) =>
            {
                var table = a.Length > 1 ? a[1].AsStr() : null;
                var rowName = a.Length > 2 ? a[2].AsStr() : null;
                var found = Core.DataTables.TryGetRow(table, rowName, out var row);
                Val.TrySetOut(a[^1], found ? RowToObj(row) : Val.Nothing);
                return Val.Of(found);
            },

            // ---------- 随机 / 时间 ----------
            // 客户端的两条随机流分别服务「表现层随机」和「逻辑层随机」。
            // 逻辑层必须走引擎自己的 RNG，否则同一 seed 的复现性就没了。
            ["RandomIntegerInRangeFromStream"] = (h, a) =>
            {
                // KismetMathLibrary 的签名是 (stream, min, max) -> int，没有 out 槽。
                int lo = (int)a[^2].AsInt(), hi = (int)a[^1].AsInt();
                if (hi < lo) (lo, hi) = (hi, lo);
                return Val.Of((int)(lo + (long)(h.Engine.S.Rng.NextULong() % (ulong)((long)hi - lo + 1))));
            },
            ["GetFrameCount"] = (h, a) => Val.Of(h.Engine.Steps),

            // ---------- 生成 / 造牌 ----------
            ["SpawnCardOnBattlefield"] = (h, a) =>
            {
                // 签名（去掉接收者后从 0 起）：
                //   0 side, 1 Frontline, 2 card_name, 3 spawnerID, 4 campaignName(Ref,文本),
                //   5 NewGiveBlitz, 6 locationNumber, 7 salvageFaction,
                //   8 NewMakeVeteran, 9 forceGoldCard, 10 (out) spawnedCardID
                // 签名: SpawnCardOnBattlefield(side, Frontline, card_name, spawnerID,
                //          campaignName, NewGiveBlitz, locationNumber, salvageFaction,
                //          NewMakeVeteran, forceGoldCard, int32& spawnedCardID)
                // a[0] 是接收者，实参整体后移一位。
                var side = (Side)a[1].AsInt();
                var name = a[3].AsStr();
                var spawned = h.Engine.Muster(side, name, a[2].AsBool(), a[6].AsBool() ? Kw.Blitz : Kw.None,
                    a.Length > 12 && a[12].AsBool() ? 6 : 3, (int)a[7].AsInt());
                if (spawned != null && a[9].AsBool()) spawned.Veteran = true;
                Val.TrySetOut(a[11], Val.Of(spawned?.InstanceId ?? 0));
                return Val.Nothing;
            },
            ["SpawnObject"] = (h, a) => Val.Nothing,   // 表现层 Actor，无头模拟忽略
            // void CopyData(UBaseCardObject* toCard) —— 把本卡数据拷到另一个卡对象。
            // 唯一调用点是 ConstructAndCopyCard：先 SpawnObject 造一个**表现层 Actor**，
            // 再 CopyData 把数据灌进去。无头模拟没有 Actor（SpawnObject 就是 no-op），
            // 所以这里也显式登记为 no-op，免得它混进「未实现调用」里污染完备性指标。
            ["CopyData"] = (h, a) => Val.Nothing,

            ["NotifySelectCardToDrawPending"] = (h, a) => h.QueueDrawChoice(a),
            ["IsCardReserved"] = (h, a) => Out(a, CardDb.Resolve(a[1].AsStr())?.Pool == "reserve"),
            ["GetAllActiveStaticCards"] = (h, a) =>
            {
                // 旧效果（例如雷达预警）通过这里筛选候选，再从中随机召集。
                // 每次返回独立数组，避免某个效果原地删选后改变下一次查询。
                bool derived = a[1].AsBool(), reserve = a[2].AsBool();
                var pool = CardDb.All.Where(d => !d.Disabled && (d.StandardPool ||
                    reserve && d.Pool == "reserve" || derived && d.Pool == "derived"));
                Val.TrySetOut(a[^1], h.MakeArray(pool.OrderBy(d => d.Id, StringComparer.Ordinal)
                    .Select(d => Val.Ref(h.ObjStatic(d)))));
                return Val.Nothing;
            },
            // UBaseCardObject* GetStaticCard(FName cardName) —— 造一张「静态卡」对象：
            // 只作数值与身份来源，不代表场上的实体。Develop 类效果靠它列出候选卡
            //（例如 card_unit_hampshire_regiment 的 GetChooseSpawnCards 会连造 3 张）。
            // 以前返回 Nothing，于是候选列表恒为空、Develop 永远选不出东西。
            // FunctionLibrary.GetStaticKredits reads the definition, ignoring
            // any hand discounts or surcharges on a particular instance.
            ["GetStaticKredits"] = (h, a) => Out(a, CardDb.Get(a[1].AsStr())?.Kredits ?? 0),
            ["GetStaticCard"] = (h, a) =>
            {
                var def = Core.CardDb.Resolve(a.Length > 1 ? a[1].AsStr() : null);
                return def is null ? Val.Nothing : Val.Ref(h.ObjStatic(def));
            },

            // ---------- 自定义名后缀的增删 ----------
            ["CustomName1Add"] = (h, a) => { SuffixAdd(h, a, "customName1"); return Val.Nothing; },
            ["CustomName1Remove"] = (h, a) => { SuffixRemove(h, a, "customName1"); return Val.Nothing; },
            ["CustomName2Remove"] = (h, a) => { SuffixRemove(h, a, "customName"); return Val.Nothing; },

            // ---------- 阵营 / 情报 / 关键字 ----------
            ["GetFactionEnum"] = (h, a) =>
            {
                var s = a[1].AsStr();
                if (string.IsNullOrEmpty(s)) return Val.Of(0);
                var def = CardDb.Resolve(s);
                return Val.Of(ClientFaction(def?.Faction ?? Faction.Neutral));
            },
            ["HasIntel"] = (h, a) => Out(a, (h.Card_(a[0])?.Cipher ?? 0) > 0),
            ["getIntel"] = (h, a) => Out(a, h.Card_(a[0])?.Cipher ?? 0),
            // 「是否正在结算一个动作」。**不能恒 false**：规则库用它决定
            // 效果是立刻结算还是延后到事件循环。恒 false 会让 MakeVeteran 里
            // 「立刻发 OnBecomingVeteran」那一步被整段跳过 ——
            // 老兵变了，但本该打敌方 HQ 的 3 点没打。
            ["IsActionProcess"] = (h, a) => Out(a, h.Engine.ActionInProgress || h._eventDepth > 0),

            // ---------- 三选一：真实的决策点 ----------
            // 卡牌把选择存在自己的 ChooseOne 成员上（card_event_strategic_focus 就是这么
            // 读的：Switch(GetMember(self,"ChooseOne"), [(0,IsGroundUnit),(1,IsAirUnit)])），
            // 引擎在出牌前把它写进去，所以这里优先读成员。
            // 成员没写时退回可插拔决策器（默认 0），保证不接 AI 时也确定可复现。
            ["WhichChooseOne"] = (h, a) =>
            {
                var c = a.Length > 0 ? h.Card_(a[0]) : null;
                if (c is not null)
                {
                    var v = h.Obj(c).Get("ChooseOne");
                    if (v.K != VKind.Nothing) return Out(a, (int)v.AsInt());
                }
                return Out(a, h.ChooseOne(c));
            },

            // ---------- 费用 / 老兵版本的读取 ----------
            ["getAndDecryptKredit"] = (h, a) => Out(a, h.Card_(a[0])?.KreditCost ?? Num(a[0], "kredits")),
            ["getStaticVeteranUpgrade"] = (h, a) =>
            {
                // 老兵版本的静态卡对象。MakeVeteran 从它身上读攻/防/重甲/关键字，
                // 再写回当前卡 —— 所以这里必须真的给出那张卡，返回 none 会让
                // 升级后的数值全变成 0。
                var c = h.Card_(a[0]);
                var vid = c?.Def?.VeteranUpgradeId;
                var def = vid is null ? null : Core.CardDb.Get(vid);
                if (def is null) { Val.TrySetOut(a[^1], Val.Nothing); return Val.Nothing; }

                // 静态卡：不属于任何一方，只是数值来源，用独立 instanceId 避免与场上实体混淆
                var vk = h.ObjStatic(def);
                Val.TrySetOut(a[^1], Val.Ref(vk));
                return Val.Nothing;
            },
            // MakeCardVeteran(notifier, card) —— 名字直译就是「把这张卡变成老兵」。
            // 客户端这里做的是通知/表现；引擎侧的权威位是 Card.Veteran
            //（MakeVeteran 另有一处 JSON_SetBool(card,"veteran",true) 也会同步它）。
            // 显式实现而不是留空，免得它一直挂在「未实现调用」里。
            ["MakeCardVeteran"] = (h, a) =>
            {
                if (h.Card_(a.Length > 1 ? a[1] : a[0]) is { } c) c.Veteran = true;
                return Val.Nothing;
            },
            ["GetEmptyText"] = (h, a) => Val.Ref(new KObj("Text")),

            // ---------- 战役升级 ----------
            // 战役卡的「升级」直接改本卡的静态属性。无头模拟里照做，
            // 否则战役卡会完全变成白板。
            ["CampaignAddAttack"] = (h, a) => { StatAdd(h, a, "attack"); return Val.Nothing; },
            ["CampaignAddDefense"] = (h, a) => { StatAdd(h, a, "defense"); return Val.Nothing; },
            ["CampaignIncreaseHeavyArmor"] = (h, a) => { StatAdd(h, a, "heavyArmor"); return Val.Nothing; },
            ["CampaignAddKreditCost"] = (h, a) =>
            {
                // 签名: CampaignAddKreditCost(int32 Value, bool secondUpgrade, bool Clear)
                var c = h.Card_(a[0]);
                if (c is null) return Val.Nothing;
                if (a[3].AsBool()) c.KreditCost = (int)a[1].AsInt();          // Clear
                else c.KreditCost += (int)a[1].AsInt();
                return Val.Nothing;
            },
            ["CampaignSetOpCost"] = (h, a) =>
            {
                var c = h.Card_(a[0]);
                if (c is not null) h.Obj(c).Set("operationCost", Val.Of((int)a[1].AsInt()));
                return Val.Nothing;
            },
            ["CampaignAddOpCost"] = (h, a) =>
            {
                var c = h.Card_(a[0]);
                if (c is not null)
                    h.Obj(c).Set("operationCost", Val.Of(h.Obj(c).Get("operationCost").AsInt() + a[1].AsInt()));
                return Val.Nothing;
            },
            ["CampaignAddAmbush"] = (h, a) => { KwAdd(h, a, Kw.Ambush); return Val.Nothing; },
            ["CampaignAddBlitz"] = (h, a) => { KwAdd(h, a, Kw.Blitz); return Val.Nothing; },
            ["CampaignAddFury"] = (h, a) => { KwAdd(h, a, Kw.Fury); return Val.Nothing; },
            ["CampaignAddGuard"] = (h, a) => { KwAdd(h, a, Kw.Guard); return Val.Nothing; },
            ["CampaignAddMobilize"] = (h, a) => { KwAdd(h, a, Kw.Mobilize); return Val.Nothing; },
            ["CampaignAddSmokescreen"] = (h, a) => { KwAdd(h, a, Kw.Smokescreen); return Val.Nothing; },
            ["CampaignRemoveMobilize"] = (h, a) => { KwRemove(h, a, Kw.Mobilize); return Val.Nothing; },
            ["CampaignRemoveSmokescreen"] = (h, a) => { KwRemove(h, a, Kw.Smokescreen); return Val.Nothing; },

            // ---------- 直接生成到手牌 ----------
            ["SpawnCardInHandBySide"] = (h, a) =>
            {
                // 签名: SpawnCardInHandBySide(side, card_name, spawnerID, ...)
                var side = (Side)a[1].AsInt();
                var name = a[2].AsStr();
                var c = h.Engine.SpawnByName(side, name);
                Val.TrySetOut(a[10], Val.Of(c?.InstanceId ?? 0));
                return Val.Nothing;
            },

            // CustomName1 / CustomName2 是两段独立的后缀，各自判定
            ["CustomName1HasAttribute"] = (h, a) =>
            {
                var c = h.Card_(a[0]);
                var attr = a[1].AsStr();
                var name = h.Obj(c)?.Get("customName1").AsStr() ?? "";
                return Out(a, name.Contains(attr, StringComparison.OrdinalIgnoreCase));
            },
            ["GetCustomName2Attributes"] = (h, a) =>
            {
                var c = h.Card_(a[0]);
                var name = h.Obj(c)?.Get("customName").AsStr() ?? "";
                var parts = name.Length == 0
                    ? Array.Empty<string>()
                    : name.Split(',', StringSplitOptions.RemoveEmptyEntries);
                Val.TrySetOut(a[^1], Val.Ref(new KArr(parts.Select(x => Val.Of(x)))));
                return Val.Nothing;
            },
            ["GetSupportLineBySide"] = (h, a) =>
            {
                // 签名：static ECardLocationEnum GetSupportLineBySide(ESideEnum, const UObject* WorldContextObject)
                // 尾参是静态库惯例的 WorldContextObject，真正的实参是 a[1]。
                // 支援线每个阵营一张，编号见 ECardLocationEnum（Left=5, Right=6）。
                var s = (Side)a[1].AsInt();
                return Val.Of(s == Side.Left ? 5 : 6);
            },
            ["GetHandLocationBySide"] = (h, a) =>
            {
                // 签名：void GetHandLocationBySide(ESideEnum side, ECardLocationEnum& handLocation)
                // （Left=3, Right=4，见 ECardLocationEnum）
                //
                // 直译产物里的两处调用点取用方式**不一致**：一处读 out 槽，
                // 另一处（ApplyMakeCardRetreat 决定「撤退到支援线还是回手牌」那句）
                // 把调用结果赋给 `CallFunc_GetHandLocationBySide_ReturnValue` ——
                // 读的是**返回值**，而它的 out 实参在字节码里是 Val.Nothing，写不回去。
                // 这不是本次翻新的产物：入库的那份产物同样如此。
                // 两边都满足：能写 out 槽就写，同时把值也返回。
                var loc = a.Length > 1 && (int)a[1].AsInt() == (int)Side.Left ? 3 : 4;
                Val.TrySetOut(a[^1], Val.Of(loc));
                return Val.Of(loc);
            },

            // UHT: void getTotalDefense(int32& totalDefense)
            // 调用方读 out 槽，直接 return 会让它恒为 0。
            ["getTotalDefense"] = (h, a) =>
            {
                var c = h.Card_(a[0]);
                return Out(a, a[0].O is KObj hq && h.IsHqObj(hq)
                    ? h.Engine.S.Player(h.HqSideOf(hq)).Hq : c?.TotalDefense ?? 0);
            },
            // UtilityFunctions.GetGameState(__WorldContext, out GameState)
            // 规则库用它取对局状态来遍历「注册了某触发点的卡」。
            // 缺了它 CanSelectAsTarget 的整段判定拿不到状态、静默早退
            //（返回 can=false 且原因为空 —— 不报错，只是永远选不中目标）。
            // 布局：a[0]=接收者 a[1]=__WorldContext a[2]=out
            ["GetGameState"] = (h, a) =>
            {
                Val.TrySetOut(a[^1], Val.Ref(h.GameStateRef));
                return Val.Nothing;
            },

            // UtilityFunctions.GetLogic 的第一步：取游戏模式对象。
            // 无头模拟里没有 UWorld，但游戏模式就是我们的 BP_Logic 单例 ——
            // 直接把它交出去，规则库就能拿到 GameStateRef / myRealSide。
            // 返回 none 会让 GetLogic 判 DynamicCast 失败、回空值，
            // 于是 CanAttack 的「地面单位不能攻击」判定拿不到限制状态。
            ["GetGameMode"] = (h, a) => Val.Ref(h.Logic),
            ["ReportError"] = (h, a) => Val.Nothing,   // UI/日志，无头忽略

            // UHT: void getTotalOperationCost(int32& totalOperationCost)
            // 客户端 CanAttack 用它判 not_enough_kredits。缺了会让所有攻击被否
            // （can=false 且 reason 为空 —— 因为判据本身没算出来）。
            // 引擎侧的实际费用 = 卡面费用 + 本回合的费用调整。
            ["getTotalOperationCost"] = (h, a) =>
                Out(a, h.Card_(a[0]) is { } oc ? oc.TotalOperationCost : Num(a[0], "operationCost")),

            // OnAfterOperationCostChanged(cardToChangeRef, instigatorID) —— 客户端在
            // ChangeOperationCost 末尾调它，是「操作费用已变更」触发点(id=10)的分派入口。
            // 引擎侧的包装 FireKreditCostChangedTriggers 是个没人调用的死函数，
            // 所以这里直接把触发点发出去，否则 37 张注册了它的卡永远是白板。
            ["OnAfterOperationCostChanged"] = (h, a) =>
            {
                h.Engine.Fire(Trigger.OnAfterOtherCardOperactionCostChanged, h.Card_(a[0]));
                return Val.Nothing;
            },

            ["getAttackTempBuffAmount"] = (h, a) =>
                Out(a, h.Card_(a[0])?.AttackBuffBySource.GetValueOrDefault((int)a[1].AsInt()) ?? 0),

            ["isBuffedByCard"] = (h, a) =>
            {
                var yes = h.HasBuffFrom(h.Card_(a[0]), (int)a[1].AsInt());
                Val.TrySetOut(a[^1], Val.Of(yes));
                return Val.Nothing;
            },

            // BP_CardFunctions.ChangeAttack / ChangeDefense handle effects and bookkeeping.
            ["getAndDecryptAttackBuff"] = (h, a) => Out(a, h.Card_(a[0])?.BuffAttack ?? 0),
            ["setAndEncryptAttack"] = (h, a) =>
            {
                if (h.Card_(a[0]) is { } card) card.Attack = (int)a[1].AsInt();
                return Val.Nothing;
            },
            ["setAndEncryptAttackBuff"] = (h, a) =>
            {
                if (h.Card_(a[0]) is { } card)
                {
                    card.BuffAttack = (int)a[1].AsInt();
                    h.Obj(card).Set("attackBuff", Val.Of(card.BuffAttack));
                }
                return Val.Nothing;
            },
            // 伤害计算、消灭和离场由 BP_CardFunctions 执行，宿主仅同步原生状态。
            ["HealCard"] = (h, a) =>
            {
                // 同 ChangeDefense：HQ 的治疗也要路由回 PlayerState.Hq。
                if (a[1].O is KObj hq && h.IsHqObj(hq))
                {
                    var hs = h.HqSideOf(hq);
                    var hp = h.Engine.S.Player(hs);
                    h.Engine.ChangeHq(hs, Math.Clamp((int)a[3].AsInt(), 0, Math.Max(0, Rules.HqDefense - hp.Hq)));
                    hq.Set("defense", Val.Of(hp.Hq));
                    return Val.Nothing;
                }
                var c = h.Card_(a[1]);
                if (c is not null)
                {
                    h.Engine.FireRepairTriggers(c);
                    var before = c.Defense;
                    c.Defense = Math.Min(c.MaxDefense, c.Defense + (int)a[3].AsInt());
                    if (c.Defense != before) h.Engine.FireDefenseChangedTriggers(c);
                }
                return Val.Nothing;
            },

            // ---------- 红币 ----------
            // 布局：a[0]=接收者 a[1]=side a[2]=out。
            // 全部 23 个调用点都传 out 槽，所以必须写 out 而不是 return ——
            // 直接 return 会让调用方读到空值，「还差多少行动点」永远算不出来，
            // CanSelectAsTarget 会以 not_enough_kredits_to_target 拒掉一切目标。
            ["getKreditBySide"] = (h, a) =>
            {
                Val.TrySetOut(a[^1], Val.Of(h.Engine.S.Player((Side)a[1].AsInt()).Kredits));
                return Val.Nothing;
            },
            ["setKreditBySide"] = (h, a) =>
            {
                var p = h.Engine.S.Player((Side)a[1].AsInt());
                int next = (int)a[2].AsInt();
                p.KreditsSpentThisTurn += Math.Max(0, p.Kredits - next);
                p.Kredits = next;
                return Val.Nothing;
            },
            ["getKreditSlotBySide"] = (h, a) =>
            {
                Val.TrySetOut(a[^1], Val.Of(h.Engine.S.Player((Side)a[1].AsInt()).KreditSlots));
                return Val.Nothing;
            },
            ["setKreditSlotBySide"] = (h, a) =>
            {
                h.Engine.SetSlots((Side)a[1].AsInt(), (int)a[2].AsInt(), notify: false);
                return Val.Nothing;
            },
            ["getMaxPossibleKredits"] = (h, a) =>
            {
                // UHT 形态是 void getMaxPossibleKredits(int32& outputMax)：调用点读 out 槽。
                // 原来写成 return，调用方拿到 Nothing → Clamp(x, 0, 0) = 0，
                // 于是「获得一个克redit槽」这类效果会把槽位清成 0。
                //
                // 值必须是**绝对上限 24**，不是每回合自然增长的上限 12：
                // ChangeKreditSlotsBySide 用这个值 clamp「卡牌加槽」。
                Val.TrySetOut(a[^1], Val.Of(Rules.MaxKreditSlots));
                return Val.Of(Rules.MaxKreditSlots);
            },

            // ---------- HQ ----------
            ["GetHqDefense"] = (h, a) => Val.Of(h.Engine.S.Player((Side)a[1].AsInt()).Hq),
            ["DamageHQ"] = (h, a) =>
            {
                h.Engine.DamageHq((Side)a[1].AsInt(), (int)a[2].AsInt());
                return Val.Nothing;
            },

            // ---------- 场地 ----------
            //
            // SetCardLocationAndLocNumber is handled together with CreateCardObject in ZoneBinding.
            // 区域查询直接遍历目标行。转译脚本会在每一次循环内重新取全局实例表，
            // 反复构造所有手牌和牌库的镜像，批量对局代价很高。
            ["GetCardsOnBoardBySide"] = (h,a) =>
            {
                var side = (Side)a[1].AsInt();
                var unitsOnly = a[2].AsBool();
                return h.CardList(a, h.Engine.S.UnitsOnBoard(side).Where(c => c.TotalDefense > 0 && (!unitsOnly || c.IsUnit)),
                    a[3].AsBool(), unitsOnly ? Side.None : side);
            },
            ["GetCardsInSupportLineBySide"] = (h,a) =>
            {
                var side = (Side)a[1].AsInt();
                var unitsOnly = a[2].AsBool();
                return h.CardList(a, h.Engine.S.Player(side).Board.Where(c => !unitsOnly || c.IsUnit),
                    a[3].AsBool(), unitsOnly ? Side.None : side);
            },
            ["GetCardsInFrontlineBySide"] = (h,a) => h.CardList(a, h.Engine.S.Frontline.Where(c => c.Owner == (Side)a[1].AsInt()), a[2].AsBool()),
            ["GetCardsInHandBySide"] = (h,a) => h.CardList(a, h.Engine.S.Player((Side)a[1].AsInt()).Hand, true),
            ["GetAllCardsInFrontline"] = (h,a) => h.CardList(a, h.Engine.S.Frontline, a[1].AsBool()),
            ["GetAllCardsOnBoard"] = (h,a) => h.CardList(a, h.Engine.S.AllOnBoard(), a[1].AsBool(), bothHqs: true),
            ["GetAllUnitsOnBoard"] = (h,a) => h.CardList(a, h.Engine.S.AllOnBoard().Where(c => c.IsUnit && c.TotalDefense > 0), a[1].AsBool()),
            // BP_CardFunctions(out card, out id, side) 与 BP_GameState_Battle(side, out card, out id)。
            ["GetLocationCardBySide"] = (h, a) =>
            {
                bool gameState = ReferenceEquals(a[0].O, h.GameStateRef);
                var side = (Side)a[gameState ? 1 : 3].AsInt();
                Val.TrySetOut(a[gameState ? 2 : 1], h.CurrentHq(side));
                Val.TrySetOut(a[gameState ? 3 : 2], h.HqOf(side).Get("cardID"));
                return Val.Nothing;
            },

            ["GetAllCardInBattle"] = (h, a) =>
            {
                // 全局实例表。调用方会自行按 location 取手牌、牌库等区域。
            if (h._bondCandidates != null)
                {
                    Val.TrySetOut(a[^1], Val.Ref(h._bondCandidates));
                    return Val.Nothing;
                }
                var arr = new KArr(h.Engine.S.AllCards().Select(c => Val.Ref(h.Obj(c))));
            arr.Items.Add(h.CurrentHq(Side.Left));
            arr.Items.Add(h.CurrentHq(Side.Right));
                Val.TrySetOut(a[^1], Val.Ref(arr));
                return Val.Nothing;
            },

            // 1.61 的指定抽牌、普通抽牌、对方抽牌及满手处理均由 BP_CardFunctions 驱动。
            ["GetDeckSizeBySide"] = (h, a) => Val.Of(h.Engine.S.Player((Side)a[1].AsInt()).Deck.Count),
            ["GetHandSizeBySide"] = (h, a) => Val.Of(h.Engine.S.Player((Side)a[1].AsInt()).Hand.Count),
            ["GetTheOtherSide"] = (h, a) => Val.Of((int)GameState.Foe((Side)a[1].AsInt())),
            // ---------- 回合 ----------
            // UHT: void GetTurnNumber(int32& TurnNumber)（CardFunctionsStub）
        ["GetTurnNumber"] = (h, a) => Out(a, h.Engine.S.ClientTurn),
            ["GetFrontlineOwnerSide"] = (h, a) =>
                Out(a, (int)h.Engine.S.FrontlineOwner),
            // UHT: void IsSideActive(ESideEnum SideToCheck, bool& Active)
        // 实参是 { self, side, out }，所以比较值在 a[1]。
        ["IsSideActive"] = (h, a) => Out(a, h.Engine.S.Current == (Side)a[1].AsInt()),

            // JSON_* 走 BP_CardFunctions。仅在内存保存，不写入外部档案。
            ["PersistCustomFields"] = (h, a) => Val.Nothing,
            ["GetStaticText"] = (h, a) =>
            {
                var txt = Core.CardDb.Resolve(a.Length > 1 ? a[1].AsStr() : null)?.Text ?? "";
                Val.TrySetOut(a[^1], Val.Of(txt));
                return Val.Of(txt);
            },
            // CanMoveAndAttackInTheSameTurn(card, out canIt) —— 能力标记由卡自己
            // 用 CustomName1Add("CanMoveAndAttackInTheSameTurn") 写上/去掉
            //（见 BP_CardFunctions 与 card_event_lightning_conquest_new 的调用点，
            // token 字符串就是从这里取的，不是猜的）。CDO 里也可能直接初始化。
            ["CanMoveAndAttackInTheSameTurn"] = (h, a) =>
                Out(a, h.Engine.CanMoveAndAttackInTheSameTurn(h.Card_(a[0]))),
        };

    // ===================== 原语辅助 =====================

    // Optional tracing for changes requested by client effects.
    private static readonly bool TraceLocationChange =
        Environment.GetEnvironmentVariable("KARDS_TRACE_LOC") == "1";

    /// <summary>
    /// 处理「void F(..., T&amp; out x)」这形态：把结果写进最后一个实参槽并返回 none。
    ///
    /// UE 的蓝图 out 参数在字节码里就是一个普通实参槽，宿主必须显式回写；
    /// 只 return 值的话调用点拿不到（它读的是那个槽）。
    /// </summary>
    private static Val? Out(Val[] a, bool result)
    {
        Val.TrySetOut(a[^1], Val.Of(result));
        return Val.Nothing;
    }

    private static Val? Out(Val[] a, int value)
    {
        Val.TrySetOut(a[^1], Val.Of(value));
        return Val.Nothing;
    }

    /// <summary>卡牌定义上是否带某个关键字（与场上临时状态无关）。</summary>
    private static bool HasKw(Card c, Kw k) => c is not null && c.Has(k);

    /// <summary>
    /// DataTable 行 → 蓝图对象。值类型按形状映射：
    /// <c>List&lt;int[]&gt;</c> 变成 <c>KArr&lt;Vec3&gt;</c>（对应 FVector 数组，蓝图会对它 BreakVector）。
    /// </summary>
    private static Val RowToObj(Dictionary<string, object> row)
    {
        var o = new KObj("DataTableRow");
        foreach (var kv in row)
        {
            switch (kv.Value)
            {
                case List<int[]> vecs:
                    o.Set(kv.Key, Val.Ref(new KArr(vecs.Select(v =>
                        Val.Ref(new Vec3(v[0], v[1], v[2]))))));
                    break;
                case int i: o.Set(kv.Key, Val.Of(i)); break;
                case string s: o.Set(kv.Key, Val.Of(s)); break;
                case null: o.Set(kv.Key, Val.Nothing); break;
                default: o.Set(kv.Key, Val.Ref(kv.Value)); break;
            }
        }
        return Val.Ref(o);
    }

    // ---------- 自定义名后缀（逗号分隔的标记串）----------

    private const string MoveAttackTag = "CanMoveAndAttackInTheSameTurn";
    private static void SuffixAdd(EngineHost h, Val[] a, string field)
    {
        var c = h.Card_(a[0]);
        if (c is null) return;
        var k = h.Obj(c);
        var tag = a[1].AsStr();
        var cur = k.Get(field).AsStr();
        if (tag.Length > 0 && cur.Split(',').Contains(tag)) return;   // 幂等
        if (field == "customName1" && tag == MoveAttackTag) c.GrantedMoveAttack = true;
        k.Set(field, Val.Of(cur.Length == 0 ? tag : cur + "," + tag));
    }

    private static void SuffixRemove(EngineHost h, Val[] a, string field)
    {
        var c = h.Card_(a[0]);
        if (c is null) return;
        var k = h.Obj(c);
        var tag = a[1].AsStr();
        var kept = k.Get(field).AsStr()
                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Where(x => x != tag);
        if (field == "customName1" && tag == MoveAttackTag) c.GrantedMoveAttack = false;
        k.Set(field, Val.Of(string.Join(",", kept)));
    }

    // ---------- 战役升级：直接改静态属性 ----------

    /// <summary>CampaignAdd{Attack,Defense} / CampaignIncreaseHeavyArmor 共用的加法。</summary>
    private static void StatAdd(EngineHost h, Val[] a, string which)
    {
        var c = h.Card_(a[0]);
        if (c is null) return;
        var v = (int)a[1].AsInt();
        switch (which)
        {
            case "attack": c.Attack += v; break;
            case "defense": c.Defense += v; c.MaxDefense += v; break;
            case "heavyArmor": c.HeavyArmor += v; break;
        }
    }

    private static void KwAdd(EngineHost h, Val[] a, Kw k)
    {
        if (h.Card_(a[0]) is { } c) c.Keywords |= k;
    }

    private static void KwRemove(EngineHost h, Val[] a, Kw k)
    {
        if (h.Card_(a[0]) is { } c) c.Keywords &= ~k;
    }

    /// <summary>
    /// 卡牌的「自定义能力」字符串集合。
    /// 蓝图用 CustomName2Add 往自定义名后缀里追加标记，能力判定就读这个后缀。
    /// </summary>
    private static string AbilityOf(EngineHost h, Card c)
    {
        var k = h.Obj(c);
        return k.Get("customName").AsStr() + "," + (c.Id ?? "");
    }

    /// <summary>
    /// 卡片自定义能力标记的匹配。原生判定（HasCantAttack 等）内部就是这个逻辑：
    /// 自定义名里带某个 token 就算有该能力。这里统一成一处，避免各写各的。
    /// </summary>
    private static bool HasAbilityToken(EngineHost h, Card c, string token)
        => !string.IsNullOrEmpty(token)
           && (h.HasPermission(c, token) || AbilityOf(h, c).Contains(token, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// GameplayTag 匹配。完整的 tag 语义要 GameplayTags 子系统，
    /// 模拟器里退化成「名字前缀匹配」：<c>Unit.Infantry</c> 能匹配 <c>Unit.Infantry.Guard</c>。
    /// </summary>
    private static bool TagMatch(Card c, string tag)
    {
        if (string.IsNullOrEmpty(tag)) return false;
        if (c.Def.Tags.Any(t => !c.Def.GameplayTags.Contains(t) && MatchesTag(t, tag, false))) return true;
        var k = c.Keywords | c.AuraKeywords | c.GrantedKeywords;
        // 已知的常用 tag 直接映射到关键字位，避免只靠字符串猜。
        if (tag.Contains("Alpine", StringComparison.OrdinalIgnoreCase)) return k.HasFlag(Kw.Alpine);
        if (tag.Contains("Guard", StringComparison.OrdinalIgnoreCase)) return k.HasFlag(Kw.Guard);
        if (tag.Contains("Blitz", StringComparison.OrdinalIgnoreCase)) return k.HasFlag(Kw.Blitz);
        if (tag.Contains("Smokescreen", StringComparison.OrdinalIgnoreCase)) return k.HasFlag(Kw.Smokescreen);
        if (tag.Contains("Ambush", StringComparison.OrdinalIgnoreCase)) return k.HasFlag(Kw.Ambush);
        if (tag.Contains("Veteran", StringComparison.OrdinalIgnoreCase)) return k.HasFlag(Kw.Veteran);
        if (tag.Contains("Covert", StringComparison.OrdinalIgnoreCase)) return k.HasFlag(Kw.Covert);
        if (tag.Contains("Fury", StringComparison.OrdinalIgnoreCase)) return k.HasFlag(Kw.Fury);
        if (tag.Contains("Mobilize", StringComparison.OrdinalIgnoreCase)) return k.HasFlag(Kw.Mobilize);
        if (tag.Contains("HeavyArmor", StringComparison.OrdinalIgnoreCase)) return k.HasFlag(Kw.HeavyArmor);
        if (tag.Contains("Infantry", StringComparison.OrdinalIgnoreCase)) return c.Type == CardType.Infantry;
        if (tag.Contains("Tank", StringComparison.OrdinalIgnoreCase)) return c.Type == CardType.Tank;
        if (tag.Contains("Artillery", StringComparison.OrdinalIgnoreCase)) return c.Type == CardType.Artillery;
        if (tag.Contains("Fighter", StringComparison.OrdinalIgnoreCase)) return c.Type == CardType.Fighter;
        if (tag.Contains("Bomber", StringComparison.OrdinalIgnoreCase)) return c.Type == CardType.Bomber;
        return false;
    }
}

/// <summary>
/// 单次效果调用超出宿主调用预算时抛出，用来把死循环的控制流拉回入口点。
///
/// <para>
/// 卡牌逻辑里有「循环重试直到找到组合」这类循环（例如
/// <c>card_event_mass_deployment</c> 的 <c>GetRandomKreditCombo</c>），
/// 一旦它依赖的数据在无头模拟里不存在（DataTable 没有加载），循环就永不退出，
/// 整个自对弈会挂死。入口点接住它、记一笔、继续下一局。
/// </para>
/// </summary>
public sealed class EffectBudgetException : Exception
{
    public EffectBudgetException(string func)
        : base($"效果调用超出预算，已在 {func} 处中断") { }
}





