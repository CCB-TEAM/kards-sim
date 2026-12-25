using System.Text.Json;
using System.Text.Json.Serialization;

namespace KardsSim.Core;

/// <summary>仅补充卡组码与轮换。1.61 费用、关键词、事件、分支均来自客户端 CDO。</summary>
internal sealed class Expansion
{
    internal record Entry(string Code, string Id, string Set);
    public Dictionary<string, string> Aliases { get; init; }
    public Dictionary<string, string> Headquarters { get; init; }

    [JsonPropertyName("Expansion")] public string Name { get; init; }
    public string Date { get; init; }
    public Entry[] New { get; init; }
    public string[] Permanent { get; init; }
    public string[] Active { get; init; }
    public string[] Reserve { get; init; }
    public string[] Derived { get; init; }
    public string[] Returning { get; init; }
    public string[] Disabled { get; init; }

    public static readonly Expansion Current = Load();

    private static Expansion Load()
    {
        using var data = typeof(Expansion).Assembly.GetManifestResourceStream("KardsSim.Core.call-to-arms.json");
        return JsonSerializer.Deserialize<Expansion>(data, new JsonSerializerOptions
        {
            Converters = { new JsonStringEnumConverter() }
        });
    }

    public void MergeCodes(Dictionary<string, string[]> codes)
    {
        foreach (var (code, id) in Headquarters) codes[code] = [id];
        foreach (var card in New)
            codes[card.Code] = [card.Id, .. (codes.GetValueOrDefault(card.Code) ?? [])
                .Where(id => id != card.Id)];
    }

    public void Apply()
    {
        foreach (var (code, id) in Headquarters)
            if (CardDb.Get(id) is { } hq) hq.ImportId = code;

        // 自定义的小卡库可以缺少某些旧卡。不能用大小写近邻或同名牌替代。
        CardDef Find(string code) => DeckCode.Table.GetValueOrDefault(code)?
            .Select(CardDb.Get).FirstOrDefault(d => d != null);
        IEnumerable<CardDef> Rows(string[] groups) => groups.SelectMany(line => line.Split(' '))
            .Select(Find).Where(d => d != null);

        foreach (var d in Rows(Permanent)) d.Permanent = true;
        foreach (var d in Rows(Returning)) d.ReturnSet = Name;
        foreach (var d in Rows(Disabled)) d.Disabled = true;
        foreach (var (pool, groups) in new[] { ("active", Permanent), ("active", Active),
                                              ("reserve", Reserve), ("derived", Derived) })
            foreach (var code in groups.SelectMany(line => line.Split(' ')))
                if (Find(code) is { } d)
                {
                    d.ImportId = code;
                    d.Pool = pool;
                }

        WeatherRules.Apply();
    }
}
