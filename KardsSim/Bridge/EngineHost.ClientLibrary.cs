using KardsSim.Kismet;

namespace KardsSim.Bridge;

public sealed partial class EngineHost
{
    private static bool MatchesTag(string tag, string parent, bool exact) =>
        !string.IsNullOrEmpty(parent) && (tag.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
            !exact && tag.StartsWith(parent + ".", StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> ReadTags(Val value)
    {
        if (AsArr(value) is { } array) return array.Select(TagName);
        // Unreal emits tag container switch literals as exported struct text.
        return System.Text.RegularExpressions.Regex.Matches(value.AsStr(), "TagName=\"([^\"]+)\"")
            .Select(m => m.Groups[1].Value);
    }

    private static int JsonType(Val value) => value.K switch
    {
        VKind.Str or VKind.Name => 2,
        VKind.Int or VKind.Float => 3,
        VKind.Bool => 4,
        _ when value.O is KArr => 5,
        _ when value.O is KObj => 6,
        _ => 0
    };

    // BlueprintJsonLibrary returns a new object. A previous value can still be
    // referenced by a local variable during a nested effect (e.g. suppression).
    private static Val JsonWithField(Val[] a, bool remove)
    {
        var next = new KObj("JsonObject");
        if (a[1].O is KObj old)
            foreach (var (name, v) in old.Fields) next.Set(name, v);
        if (remove) next.Fields.Remove(a[2].AsStr());
        else next.Set(a[2].AsStr(), a[3]);
        return Val.Ref(next);
    }

    private static Val? ClientLibrary(string name, Val[] a)
    {
        switch (name)
        {
            case "JsonMake": return Val.Ref(new KObj("JsonObject"));
            case "JsonMakeInt":
            case "JsonMakeString":
            case "JsonMakeBool":
            case "JsonMakeFloat": return a[1];
            case "JsonMakeArray":
            case "Conv_JsonValueToArray": return Val.Ref(new KArr(AsArr(a[1])?.Items ?? []));
            case "JsonMakeField": return JsonWithField(a, false);
            case "JsonRemoveField": return JsonWithField(a, true);
            case "JsonHasField": return Val.Of(a[1].O is KObj o && o.Has(a[2].AsStr()));
            case "JsonHasTypedField":
                return Val.Of(a[1].O is KObj json && json.Has(a[2].AsStr()) &&
                    JsonType(json.Get(a[2].AsStr())) == a[3].AsInt());
            case "Conv_JsonObjectToJsonValue":
                return a[1].O is KObj value ? value.Get(a[2].AsStr()) : Val.Nothing;
            case "Conv_JsonValueToInteger": return Val.Of((int)a[1].AsInt());
            case "Conv_JsonValueToString": return Val.Of(a[1].AsStr());
            case "Conv_JsonValueToBool": return Val.Of(a[1].AsBool());
            case "AddGameplayTag":
            case "RemoveGameplayTag":
            {
                var current = new KArr(AsArr(ValueOf(a[1]))?.Items ?? []);
                string tag = TagName(a[2]);
                bool found = current.Any(v => MatchesTag(TagName(v), tag, true));
                if (name == "AddGameplayTag" && !found && tag.Length > 0) current.Items.Add(Val.Name(tag));
                if (name == "RemoveGameplayTag" && found)
                    current.Items.RemoveAll(v => MatchesTag(TagName(v), tag, true));
                Val.TrySetOut(a[1], Val.Ref(current));
                return name == "RemoveGameplayTag" ? Val.Of(found) : Val.Nothing;
            }
            case "MatchesTag": return Val.Of(MatchesTag(TagName(a[1]), TagName(a[2]), a[3].AsBool()));
            case "MakeGameplayTagContainerFromArray":
                return Val.Ref(new KArr(ReadTags(a[1]).Distinct(StringComparer.OrdinalIgnoreCase).Select(Val.Name)));
            case "HasAnyTags":
                return Val.Of(ReadTags(a[1]).Any(t => ReadTags(a[2]).Any(p => MatchesTag(t, p, a[3].AsBool()))));
            case "NotEqual_TagContainerTagContainer":
                return Val.Of(!ReadTags(a[1]).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(ReadTags(a[2])));
        }
        return null;
    }
}
