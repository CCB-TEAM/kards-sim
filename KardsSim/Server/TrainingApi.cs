using System.Text.Json;
using System.Text.Json.Serialization;
using KardsSim.Core;
using Enc = KardsSim.Ai.Encoder;

namespace KardsSim.Server;

/// <summary>供自对弈使用的决策方观测。与 /games 的调试会话相互隔离。</summary>
internal sealed class TrainingApi
{
    internal const string Edition = "CallToArms-1.61-244";

    private readonly Dictionary<string, TrainingGame> _sessions = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal (int Code, string Json) Route(string method, string path, string body)
    {
        // 旧服务用线程池并发接收请求。版本校验、动作执行和观测快照必须原子完成。
        lock (_sessions)
        {
            try
            {
                var (code, data) = Dispatch(method, path, body);
                return (code, JsonSerializer.Serialize(data, Json));
            }
            catch (JsonException)
            {
                return (400, JsonSerializer.Serialize(new { error = "请检查 JSON 字段及其类型。" }, Json));
            }
        }
    }

    private static T Read<T>(string body) where T : class =>
        JsonSerializer.Deserialize<T>(string.IsNullOrWhiteSpace(body) ? "{}" : body, Json)
        ?? throw new ArgumentException("需要 JSON 对象。");

    private (int, object) Dispatch(string method, string path, string body)
    {
        if (method == "GET" && path == "/ai")
            return (200, new { version = Edition, schema = 1, cards = CardDb.All.Count,
                sessions = _sessions.Count, stateSize = Enc.StateSize, actions = "candidates",
                create = "POST /ai/games", step = "POST /ai/games/{sessionId}/step {revision,slot}" });
        if (method == "POST" && path == "/ai/games")
        {
            var expired = DateTime.UtcNow.AddHours(-2);
            foreach (var key in _sessions.Where(x => x.Value.LastAccess < expired).Select(x => x.Key).ToArray())
                _sessions.Remove(key);
            var fresh = new TrainingGame(Read<TrainingRequest>(body));
            var observation = fresh.Observe();
            _sessions.Add(fresh.Id, fresh);
            return (200, observation);
        }
        var parts = path.Split('/');
        if (parts.Length is < 4 or > 5 || parts[1] != "ai" || parts[2] != "games" ||
            !_sessions.TryGetValue(parts[3], out var game))
            return (404, new { error = "未知接口或会话已关闭。" });
        switch (method, parts.Length == 4 ? "" : parts[4])
        {
            case ("GET", ""): return (200, game.Observe());
            case ("DELETE", ""):
                _sessions.Remove(game.Id);
                return (200, new { deleted = game.Id });
            case ("POST", "reset"):
                game.Reset(Read<Restart>(body).Seed);
                return (200, game.Observe());
            case ("POST", "step"):
                var decision = Read<Decision>(body);
                if (decision.Revision is null || decision.Slot is not int slot)
                    return (400, new { error = "需要 revision 和 slot。" });
                if (decision.Revision != game.Revision || game.Engine.IsDone)
                    return (409, new { error = "观测已过期或对局已结束。", game.Revision });
                if (slot < 0 || slot >= game.Actions.Count)
                    return (400, new { error = "slot 不在当前候选中。", game.Revision });
                var actor = game.Current;
                try
                {
                    game.Apply(slot);
                    return (200, game.Observe(actor));
                }
                catch
                {
                    _sessions.Remove(game.Id);
                    throw;
                }
            default: return (404, new { error = "未知接口。" });
        }
    }
}
