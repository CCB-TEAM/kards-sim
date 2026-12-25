using KardsSim.Core;
using KardsSim.Kismet;

namespace KardsSim.Bridge;

public sealed partial class EngineHost
{
    private readonly KObj _leftEffects = new("SideEffectHolder");
    private readonly KObj _rightEffects = new("SideEffectHolder");
    // The 1.61 side-effect blueprint applies a tag for as long as its source is active.
    // Store each source independently, including when both players supply the same tag.
    private readonly Dictionary<KObj, Dictionary<string, HashSet<Card>>> _sideEffects = new();

    private Val ApplySideEffect(Val[] args)
    {
        if (args[0].O is not KObj holder || args[1].O is not KObj effect ||
            Card_(effect.Get("InstigatorCard")) is not { } source) return Val.Nothing;
        var tag = TagName(effect.Get("EffectTag"));
        if (string.IsNullOrEmpty(tag)) return Val.Nothing;
        if (!_sideEffects.TryGetValue(holder, out var tags))
            _sideEffects[holder] = tags = new(StringComparer.OrdinalIgnoreCase);
        if (!tags.TryGetValue(tag, out var sources)) tags[tag] = sources = new();
        sources.Add(source);
        return Val.Nothing;
    }

    private Val RemoveSideEffect(Val[] args)
    {
        if (args[0].O is KObj holder && _sideEffects.TryGetValue(holder, out var tags)
            && tags.TryGetValue(TagName(args[1]), out var sources)
            && Card_(args[2]) is { } source)
            sources.Remove(source);
        return Val.Nothing;
    }

    private bool EffectExists(KObj holder, string tag) =>
        holder != null && _sideEffects.TryGetValue(holder, out var tags)
        && tags.TryGetValue(tag, out var sources)
        && sources.Any(c => !c.Destroyed && !c.Suppressed && c.Loc is Loc.Board or Loc.Frontline);

    internal bool HasSideEffect(Side side, string tag) =>
        EffectExists(side == Side.Left ? _leftEffects : side == Side.Right ? _rightEffects : null, tag);
}
