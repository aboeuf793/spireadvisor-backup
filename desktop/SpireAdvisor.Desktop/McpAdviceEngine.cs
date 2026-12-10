using System.Text.Json;
using System.Text.RegularExpressions;

namespace SpireAdvisor.Desktop;

// This is intentionally not the SpireNet model. The model needs the game's binary OBS frame,
// which cannot be faithfully reconstructed from STS2MCP's public JSON snapshot.
internal static partial class McpAdviceEngine
{
    private static readonly HashSet<string> CombatStates = new(StringComparer.OrdinalIgnoreCase)
        { "monster", "elite", "boss" };

    public static string Evaluate(JsonElement root, bool multiplayer)
    {
        string state = String(root, "state_type") ?? "";
        if (!CombatStates.Contains(state))
            return "当前不是可出牌的战斗画面；不显示出牌建议。";

        if (!Object(root, "battle", out JsonElement battle) ||
            !Boolean(battle, "is_play_phase") ||
            (!string.Equals(String(battle, "turn"), "player", StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(String(battle, "turn"), "players", StringComparison.OrdinalIgnoreCase)))
            return "战斗尚未进入可出牌阶段；已暂停建议。";

        if (!Object(root, "player", out JsonElement player) ||
            !Integer(player, "energy", out int energy) || energy < 0 ||
            !player.TryGetProperty("hand", out JsonElement hand) || hand.ValueKind != JsonValueKind.Array ||
            !battle.TryGetProperty("enemies", out JsonElement enemies) || enemies.ValueKind != JsonValueKind.Array)
            return "缺少本机能量、手牌或公共敌人信息；已暂停建议。";

        if (multiplayer && (!root.TryGetProperty("players", out JsonElement players) ||
                            players.ValueKind != JsonValueKind.Array ||
                            !root.TryGetProperty("local_player_slot", out JsonElement slot) ||
                            slot.ValueKind != JsonValueKind.Number ||
                            !slot.TryGetInt32(out int localSlot) ||
                            localSlot < 0 || localSlot >= players.GetArrayLength() ||
                            !Boolean(players[localSlot], "is_local")))
            return "无法核实本机玩家身份；已暂停联机建议。";

        if (enemies.GetArrayLength() == 0)
            return "没有可见的存活敌人；已暂停战斗建议。";

        var choices = new List<(int Index, string Name, double Score, string Why)>();
        foreach (JsonElement card in hand.EnumerateArray())
        {
            if (card.ValueKind != JsonValueKind.Object || !Boolean(card, "can_play") ||
                !Integer(card, "index", out int index) || index < 0 ||
                !Integer(card, "cost", out int cost) || cost < 0 || cost > energy)
                continue;

            string description = String(card, "description")?.Trim() ?? "";
            string type = String(card, "type") ?? "";
            int amount;
            string why;
            double score;
            if (type.Equals("Attack", StringComparison.OrdinalIgnoreCase) &&
                TryDirectAmount(description, DamagePattern(), out amount))
            {
                score = amount / (double)Math.Max(1, cost);
                why = $"牌面直接伤害 {amount}，消耗 {cost} 能量";
            }
            else if (type.Equals("Skill", StringComparison.OrdinalIgnoreCase) &&
                     TryDirectAmount(description, BlockPattern(), out amount))
            {
                score = amount / (double)Math.Max(1, cost);
                why = $"牌面直接格挡 {amount}，消耗 {cost} 能量";
            }
            else
            {
                continue;
            }
            choices.Add((index, String(card, "name") ?? String(card, "id") ?? "未知牌", score, why));
        }

        if (choices.Count == 0)
            return "基础建议未覆盖当前可出的牌；不猜测行动。需要原始 OBS 帧才能使用 SpireNet 模型。";

        string ranking = string.Join(Environment.NewLine,
            choices.OrderByDescending(c => c.Score).ThenBy(c => c.Index).Take(3)
                .Select((c, rank) => $"{rank + 1}. {c.Name}（手牌第 {c.Index + 1} 张）— {c.Why}"));
        string mode = multiplayer ? "联机实验性" : "单人";
        return $"{mode} · 本地基础排序（非 SpireNet 模型）{Environment.NewLine}{ranking}{Environment.NewLine}仅比较简单牌面伤害/格挡；未计敌方意图、增益、连锁或队友行动，请自行判断。";
    }

    private static bool TryDirectAmount(string description, Regex pattern, out int amount)
    {
        amount = 0;
        // Restrict to a single, unconditional direct effect. The printed description is
        // localized and does not encode all combat modifiers or card-specific behavior.
        if (description.Contains("如果") || description.Contains("随机") || description.Contains('每') ||
            description.Contains("重复") || description.Contains("所有") || description.Contains("全体"))
            return false;
        Match match = pattern.Match(description);
        return match.Success && int.TryParse(match.Groups[1].Value, out amount) && amount > 0;
    }

    private static bool Object(JsonElement parent, string name, out JsonElement value)
    {
        value = default;
        return parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out value) &&
               value.ValueKind == JsonValueKind.Object;
    }

    private static bool Boolean(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out JsonElement value) &&
        value.ValueKind == JsonValueKind.True;

    private static bool Integer(JsonElement parent, string name, out int number)
    {
        number = 0;
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out JsonElement value))
            return false;
        if (value.ValueKind == JsonValueKind.Number) return value.TryGetInt32(out number);
        return value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out number);
    }

    private static string? String(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out JsonElement value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [GeneratedRegex(@"^造成\s*(\d+)\s*点伤害")]
    private static partial Regex DamagePattern();

    [GeneratedRegex(@"^获得\s*(\d+)\s*点格挡")]
    private static partial Regex BlockPattern();
}
