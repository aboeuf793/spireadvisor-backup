using System.Text.Json;

namespace SpireAdvisor.Desktop;

internal sealed record StateSummary(
    string Mode,
    string Character,
    string Health,
    string ActFloor,
    string Hand,
    string Enemies,
    string AdviceStatus)
{
    public static StateSummary From(McpPollResult result)
    {
        JsonElement root = result.Document!.RootElement;
        JsonElement player = root.GetProperty("player");
        string character = Text(player, "character", "本机玩家");
        string hp = Text(player, "hp", "?");
        string maxHp = Text(player, "max_hp", "?");
        string health = $"生命 {hp}/{maxHp}";
        string actFloor = "";
        if (root.TryGetProperty("run", out JsonElement run))
            actFloor = $"第 {Text(run, "act", "?")} 幕 · 第 {Text(run, "floor", "?")} 层";

        string hand = "非战斗状态";
        if (player.TryGetProperty("hand", out JsonElement cards) && cards.ValueKind == JsonValueKind.Array)
        {
            hand = cards.GetArrayLength() == 0
                ? "手牌为空"
                : string.Join("、", cards.EnumerateArray().Select(card => Text(card, "name", Text(card, "id", "未知牌"))));
        }
        if (player.TryGetProperty("energy", out JsonElement energy))
            hand = $"能量 {energy.GetRawText()} · {hand}";

        string enemies = "当前没有战斗敌人信息。";
        if (root.TryGetProperty("battle", out JsonElement battle) &&
            battle.TryGetProperty("enemies", out JsonElement foes) && foes.ValueKind == JsonValueKind.Array)
        {
            enemies = foes.GetArrayLength() == 0
                ? "没有存活敌人。"
                : string.Join(Environment.NewLine, foes.EnumerateArray().Select(foe =>
                    $"{Text(foe, "name", Text(foe, "id", "敌人"))}  {Text(foe, "hp", "?")}/{Text(foe, "max_hp", "?")}  {Intents(foe)}"));
        }

        string advice = McpAdviceEngine.Evaluate(root, result.Multiplayer);

        return new(result.Multiplayer ? "联机" : "单人", character, health, actFloor, hand, enemies, advice);
    }

    private static string Text(JsonElement element, string name, string fallback)
    {
        if (!element.TryGetProperty(name, out JsonElement value)) return fallback;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? fallback,
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "是",
            JsonValueKind.False => "否",
            _ => fallback
        };
    }

    private static string Intents(JsonElement enemy)
    {
        if (!enemy.TryGetProperty("intents", out JsonElement intents) || intents.ValueKind != JsonValueKind.Array)
            return "意图未知";
        string[] labels = intents.EnumerateArray()
            .Select(intent => Text(intent, "label", Text(intent, "title", Text(intent, "type", "?"))))
            .ToArray();
        return labels.Length == 0 ? "意图未知" : string.Join("、", labels);
    }
}
