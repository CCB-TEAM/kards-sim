using System.Text.RegularExpressions;
using KardsSim.Bridge;
using KardsSim.Core;
using KardsSim.Kismet;

namespace KardsSim;

/// <summary>
/// 宿主 API 完备性审计。
///
/// <para>
/// 自对弈和 smoke 都是「采样」：没被采到的调用等于没测。这个模式改成静态全扫 ——
/// 把 <c>Generated/</c> 里所有 <c>H.Call("X", ...)</c> 的目标名全抓出来，
/// 然后判断每个名字是否<b>有地方接</b>：
/// </para>
/// <list type="number">
///   <item><see cref="EngineHost"/> 的引擎原语表（真正改 GameState 的叶子）</item>
///   <item><see cref="Host.Builtin"/> 的引擎库内建（Array/Map/Set/String/Math…）</item>
///   <item>转译产物里的某个资产函数（蓝图自己实现的功能）</item>
/// </list>
///
/// <para>
/// 三类都不沾的名字，就是「一旦被调到就静默变成空操作」的缺口。这是比跑多少局
/// 都可靠的完备性指标：<b>它不依赖采样运气</b>。
/// </para>
/// </summary>
public static class ApiAudit
{
    public static int Run(string[] args)
    {
        var genDir = Path.Combine(TriggerAudit.SourceRoot ?? ".", "Generated");
        if (!Directory.Exists(genDir))
        {
            Console.Error.WriteLine($"找不到 Generated 目录: {genDir}");
            return 1;
        }

        // ---- 1. 扫所有调用点 ----
        var callers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var rxFn = new Regex(@"H\.Call\(""([^""]+)""", RegexOptions.Compiled);
        var rxDecl = new Regex(@"^\s*public static Val (\w+)\(", RegexOptions.Compiled);

        var files = Directory.EnumerateFiles(genDir, "*.g.cs", SearchOption.AllDirectories).ToList();
        foreach (var f in files)
        {
            var cur = "(top)";
            var asset = Path.GetFileName(f)[..^".g.cs".Length];
            foreach (var line in File.ReadLines(f))
            {
                var d = rxDecl.Match(line);
                if (d.Success) { cur = d.Groups[1].Value; continue; }
                foreach (Match m in rxFn.Matches(line))
                {
                    var name = m.Groups[1].Value;
                    if (!callers.TryGetValue(name, out var s))
                        callers[name] = s = new HashSet<string>(StringComparer.Ordinal);
                    s.Add($"{asset}.{cur}");
                }
            }
        }

        // ---- 2. 三类接收方 ----
        var prims = EngineHost.PrimitiveNames.Concat(EngineHost.OptionalEventNames).ToHashSet(StringComparer.Ordinal);
        // Client-specific switch handlers are separate from the primitive table.
        // This is a name inventory only. Smoke and replay exercise the actual calls.
        var bridge = Path.Combine(TriggerAudit.SourceRoot ?? ".", "Bridge");
        if (Directory.Exists(bridge))
            foreach (var file in Directory.EnumerateFiles(bridge, "EngineHost.*.cs"))
                foreach (var line in File.ReadLines(file))
                    if (Regex.Match(line, @"^\s*case ""(\w+)""(?:\s+when\s|:)") is { Success: true } match)
                        prims.Add(match.Groups[1].Value);          // 引擎原语
        var builtin = Host.BuiltinNames;                // 引擎库内建
        // 转译产物：任何资产里存在同名函数就算有实现
        var transpiled = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in Generated.FnIndex.Assets)
            foreach (var fn in kv.Value.Keys)
                transpiled.Add(fn);

        var missing = new List<(string Name, HashSet<string> Callers)>();
        var handled = 0;
        foreach (var kv in callers)
        {
            var n = kv.Key;
            if (prims.Contains(n) || builtin.Contains(n) || transpiled.Contains(n)) { handled++; continue; }
            // 前导下划线/编译器内部名不算缺口
            if (n.StartsWith('_')) { handled++; continue; }
            missing.Add((n, kv.Value));
        }

        Console.WriteLine("=== 宿主 API 完备性（静态全扫）===");
        Console.WriteLine($"扫描文件      : {files.Count}");
        Console.WriteLine($"不同调用目标  : {callers.Count}");
        Console.WriteLine($"有实现        : {handled}  ({(callers.Count > 0 ? Math.Round(100.0 * handled / callers.Count, 2) : 0)}%)");
        Console.WriteLine($"无实现        : {missing.Count}");
        Console.WriteLine();

        // 以资产名区分卡牌逻辑与其他引用，避免按同名函数误分类。
        static bool IsGameLogic(string caller) =>
            caller.StartsWith("card_", StringComparison.Ordinal) ||
            caller.StartsWith("BP_CardFunctions.", StringComparison.Ordinal) ||
            caller.StartsWith("BP_Logic.", StringComparison.Ordinal) ||
            caller.StartsWith("BP_GameState_Battle.", StringComparison.Ordinal);
        var critical = missing.Where(m => m.Callers.Any(IsGameLogic)).ToList();
        var cosmetic = missing.Count - critical.Count;

        Console.WriteLine($"--- 卡牌或公共规则蓝图直接调用（{critical.Count} 个，含特殊模式和可选事件） ---");
        foreach (var (name, cs) in critical.OrderBy(x => x.Name, StringComparer.Ordinal))
            Console.WriteLine($"  {name,-42} {string.Join(", ", cs.OrderByDescending(IsGameLogic).ThenBy(x => x, StringComparer.Ordinal).Take(3))}");
        Console.WriteLine();
        Console.WriteLine($"--- 其余资产引用（{cosmetic} 个，包含界面与平台相关调用）---");

        return 0;
    }
}
