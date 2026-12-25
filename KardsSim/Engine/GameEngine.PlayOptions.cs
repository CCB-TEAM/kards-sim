using KardsSim.Core;

namespace KardsSim.Engine;

public sealed partial class GameEngine
{
    private readonly record struct PlayOption(int First, int Second = -1, int Choice = -1);

    public int PlayCost(Card card) => Math.Max(0, card.KreditCost + card.BuffCost);

    private bool Playable(Card c) => !c.Def.Disabled && HasRoomFor(c)
        && (!c.Def.IsWeather || S.Player(c.Owner).PlayedWeather == null)
        && !(c.IsOrder && (S.Player(c.Owner).OrdersBlocked || Host?.Restricted(c.Owner, 2) == true))
        && !(c.IsUnit && Host?.Restricted(c.Owner, 3) == true)
        && PlayCost(c) <= S.Player(c.Owner).Kredits;

    // Read selection flags from the card or the chosen branch, then run the actual
    // CanPlayFromHand with both references installed. Keep the order of targets.
    private IEnumerable<PlayOption> PlayOptions(Card c)
    {
        if (!Playable(c)) yield break;
        if (Host == null)
        {
            var legacy = NeedsDeployTarget(c) ? DeployTargets(c).ToList() : [];
            if (legacy.Count == 0) yield return new(-1);
            else foreach (var id in legacy) yield return new(id);
            yield break;
        }
        var count = PlayChoiceCount(c);
        for (int i = 0; i < count; i++)
        {
            int choice = count > 1 ? i : -1;
            var (one, two) = i < c.Def.ChoiceTargets.Count ? c.Def.ChoiceTargets[i]
                : (c.Def.Flag("selectTargetOnPlayedFromHand"), c.Def.Flag("selectSecondTargetOnPlayedFromHand"));
            if (!one && !two)
            {
                if (Host.CheckPlay(c, -1, -1, choice, out _)) yield return new(-1, Choice: choice);
                continue;
            }
            var candidates = S.AllOnBoard().Where(u => u.IsUnit && !u.Destroyed &&
                (u.Owner == c.Owner || !u.Has(Kw.Smokescreen) && !u.Covert)).Select(u => u.InstanceId).ToArray();
            bool any = false;
            if (Host.NeedsSecond(c, two))
            {
                foreach (var a in candidates)
                foreach (var b in candidates)
                    if (a != b && Host.CheckPlay(c, a, b, choice, out _))
                    {
                        any = true;
                        yield return new(a, b, choice);
                    }
            }
            else
            {
                foreach (var a in candidates.Concat(Host.HasCanPlayFromHand(c) ? new[] { 0, -2 } : Array.Empty<int>()))
                    if (Host.CheckPlay(c, a, -1, choice, out _))
                    {
                        any = true;
                        yield return new(a, Choice: choice);
                    }
            }
            if (!any && c.IsUnit) yield return new(-1, Choice: choice);
        }
    }
}
