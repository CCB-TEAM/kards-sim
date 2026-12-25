using KardsSim.Bridge;
using KardsSim.Core;
using KardsSim.Kismet;

namespace KardsSim.Engine;

/// <summary>总部占用一个支援线位置。位置变动时重算光环和相邻掩护。</summary>
public sealed partial class GameEngine
{
    /// <summary>
    /// 重排某一方支援线的 locationNumber（跳过总部的实际位置），
    /// 然后让客户端实现重算掩护状态。
    /// </summary>
    public void RefreshLocationNumbers(Side side)
    {
        var p = S.Player(side);
        p.HqIndex = Math.Clamp(p.HqIndex, 0, p.Board.Count);
        for (var i = 0; i < p.Board.Count; i++) p.Board[i].LocationNumber = p.SupportPosition(i);
        Host?.HqOf(side).Set("locationNumber", Val.Of(p.HqIndex));
        // 前线是共享格，客户端按进入序给号
        var n = 0;
        foreach (var c in S.Frontline) c.LocationNumber = n++;
    }

    /// <summary>重排双方，再让客户端实现重算掩护。</summary>
    public void RefreshAllLocations()
    {
        RefreshLocationNumbers(Side.Left);
        RefreshLocationNumbers(Side.Right);
        UpdateAuras();
        UpdateGuarded();
    }

    // 同一排相邻的非守护单位和总部受保护。隐藏、已被消灭的单位不提供掩护。
    internal static bool GrantsGuard(Card c) => c.IsUnit && !c.Destroyed && !c.Covert &&
        c.Has(Kw.Guard) && !c.Suppressed;

    public void UpdateGuarded()
    {
        void Update(List<Card> row)
        {
            foreach (var c in row)
            {
                c.IsBeingGuarded = false;
                if (!c.Has(Kw.Guard) && !c.Covert)
                    foreach (var u in row)
                        if (GrantsGuard(u) && Math.Abs(u.LocationNumber - c.LocationNumber) == 1)
                        {
                            c.IsBeingGuarded = true;
                            break;
                        }
                Host?.SyncGuarded(c);
            }
        }
        Update(S.Left.Board);
        Update(S.Right.Board);
        Update(S.Frontline);
        Host?.HqOf(Side.Left).Set("isBeingGuarded", Val.Of(HqIsGuarded(Side.Right)));
        Host?.HqOf(Side.Right).Set("isBeingGuarded", Val.Of(HqIsGuarded(Side.Left)));
    }

    /// <summary>
    /// 只重排双方的 <c>locationNumber</c>，<b>不</b>跑客户端的掩护重算。
    ///
    /// <para>
    /// 用在「卡自己的裸自事件之前」：事件体里会按 <c>locationNumber</c> 找左右邻
    /// （光环 / 位置型卡靠 <c>GetCardsToTheLeft</c> / <c>GetAdjacentCards</c>），
    /// 而刚换行的牌编号还停在上一条行里 —— 不先重排，事件读到的是错的行位置。
    /// 掩护重算（<c>UpdateGuarded</c>，要调客户端蓝图、比较贵）仍由
    /// <see cref="AfterBoardChange"/> 在动作收尾时统一做一次。
    /// </para>
    /// </summary>
    internal void RenumberRows()
    {
        RefreshLocationNumbers(Side.Left);
        RefreshLocationNumbers(Side.Right);
    }

    /// <summary>
    /// 位置类动作之后统一调一次。<b>每一个会改变场上占位的地方都必须调</b>，
    /// 漏一处就会出现「掩护状态和实际站位不一致」—— 这类错误不会崩，
    /// 只是规则偶尔判错，最难查。
    /// </summary>
    internal void AfterBoardChange() => RefreshAllLocations();
}
