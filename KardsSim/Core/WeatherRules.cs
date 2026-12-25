namespace KardsSim.Core;

// 预报衍生牌以完整 ID 为准。相同显示名的三种效果共用费用和类别。
internal static class WeatherRules
{
    // Forecast 的三个入口是名称型选项。卡池中的重名衍生牌有不同效果，
    // 以完整 ID 区分，不能按显示名合并。每个费用档独立随机一个。
    internal static bool IsMarker(string id) => id is
        "card_event_sunny1_blue_sky" or "card_event_rain1_mist" or "card_event_storm1_gale";

    internal static void Apply()
    {
        foreach (var d in CardDb.All)
            d.IsWeather = d.Tags.Any(t => t is "subtype.lightWeather" or "subtype.mediumWeather" or "subtype.heavyWeather");
    }
}
