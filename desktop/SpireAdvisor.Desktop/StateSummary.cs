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

        string stateType = Text(root, "state_type", "");
        string hand = "非战斗状态";
        if (stateType == "card_reward" && root.TryGetProperty("card_reward", out JsonElement reward) &&
            reward.ValueKind == JsonValueKind.Object && reward.TryGetProperty("cards", out JsonElement offers) &&
            offers.ValueKind == JsonValueKind.Array)
        {
            hand = offers.GetArrayLength() == 0 ? "没有可见候选牌。" :
                string.Join(Environment.NewLine, offers.EnumerateArray().Select((card, i) =>
                    $"{i + 1}. {Text(card, "name", Text(card, "id", "未知牌"))} — {Text(card, "description", "效果未知")}"));
        }
        if (stateType == "card_select" && root.TryGetProperty("card_select", out JsonElement selection) &&
            selection.ValueKind == JsonValueKind.Object && selection.TryGetProperty("cards", out JsonElement candidates) &&
            candidates.ValueKind == JsonValueKind.Array)
        {
            string prompt = Text(selection, "prompt", "选择卡牌");
            hand = candidates.GetArrayLength() == 0
                ? prompt + Environment.NewLine + "没有可见候选牌。"
                : prompt + Environment.NewLine + string.Join(Environment.NewLine, candidates.EnumerateArray().Select((card, i) =>
                    $"{i + 1}. {Text(card, "name", Text(card, "id", "未知牌"))}"));
        }
        if (stateType is not ("card_reward" or "card_select") && player.TryGetProperty("hand", out JsonElement cards) && cards.ValueKind == JsonValueKind.Array)
        {
            hand = cards.GetArrayLength() == 0
                ? "手牌为空"
                : string.Join("、", cards.EnumerateArray().Select(card => Text(card, "name", Text(card, "id", "未知牌"))));
        }
        if (stateType is not ("card_reward" or "card_select") && player.TryGetProperty("energy", out JsonElement energy))
            hand = $"能量 {energy.GetRawText()} · {hand}";

        string enemies = stateType switch
        {
            "map" => "正在选择路线；下方显示模型对可走路线的排序。",
            "event" => "正在选择事件选项；下方显示模型排序。",
            "shop" or "fake_merchant" => "正在商店选择物品或药水；下方显示模型排序。",
            "rewards" => RewardItems(root),
            "rest_site" => "正在火堆选择行动；下方显示模型排序。",
            "treasure" or "relic_select" => "正在选择宝箱或遗物；下方显示模型排序。",
            "card_select" or "hand_select" => "正在选择卡牌；候选牌列在上方。",
            "bundle_select" => "正在选择卡包；下方显示模型排序。",
            "crystal_sphere" => "正在使用水晶球；下方显示模型排序。",
            _ => "当前没有战斗敌人信息。"
        };
        if (stateType == "card_reward" && root.TryGetProperty("card_reward", out JsonElement cardReward) &&
            cardReward.ValueKind == JsonValueKind.Object)
            enemies = cardReward.TryGetProperty("can_skip", out JsonElement canSkip) && canSkip.ValueKind == JsonValueKind.True
                ? "可以跳过这次卡牌奖励。" : "当前需要选择卡牌。";
        if (root.TryGetProperty("battle", out JsonElement battle) && battle.ValueKind == JsonValueKind.Object &&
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
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out JsonElement value)) return fallback;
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
        if (enemy.ValueKind != JsonValueKind.Object ||
            !enemy.TryGetProperty("intents", out JsonElement intents) || intents.ValueKind != JsonValueKind.Array)
            return "意图未知";
        string[] labels = intents.EnumerateArray()
            .Select(intent => Text(intent, "label", Text(intent, "title", Text(intent, "type", "?"))))
            .ToArray();
        return labels.Length == 0 ? "意图未知" : string.Join("、", labels);
    }

    private static string RewardItems(JsonElement root)
    {
        if (!root.TryGetProperty("rewards", out JsonElement rewards) || rewards.ValueKind != JsonValueKind.Object ||
            !rewards.TryGetProperty("items", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
            return "正在领取奖励；下方显示模型排序。";
        string[] descriptions = items.EnumerateArray()
            .Select(item => Text(item, "description", Text(item, "type", "奖励")))
            .ToArray();
        return descriptions.Length == 0 ? "奖励已领完。" : "待领取：" + string.Join("、", descriptions);
    }
}
