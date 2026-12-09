using System.Text.Json;
using SpireAdvisor.Desktop;

const string combat = """
{
  "state_type":"monster",
  "battle":{"turn":"player","is_play_phase":true,"enemies":[{"name":"敌人","hp":20}]},
  "player":{"character":"故障机器人","energy":2,"hand":[
    {"index":0,"name":"打击","type":"Attack","cost":"1","description":"造成6点伤害。","can_play":true},
    {"index":1,"name":"防御","type":"Skill","cost":"1","description":"获得5点格挡。","can_play":true},
    {"index":2,"name":"复杂牌","type":"Attack","cost":"1","description":"如果有充能球，造成99点伤害。","can_play":true}
  ]}
}
""";

using (JsonDocument document = JsonDocument.Parse(combat))
{
    string advice = McpAdviceEngine.Evaluate(document.RootElement, false);
    Check(advice.Contains("1. 打击") && advice.Contains("2. 防御") && !advice.Contains("复杂牌"), "basic ranking");
}

string multiplayer = combat[..^1].TrimEnd() + ",\"local_player_slot\":1,\"players\":[{\"is_local\":false,\"hand\":[{\"name\":\"队友牌\"}]},{\"is_local\":true}]}";
McpPollResult local = McpPollResult.FromJson(multiplayer, true);
Check(local.Kind == McpPollKind.LiveState, "local seat validation");
Check(McpAdviceEngine.Evaluate(local.Document!.RootElement, true).Contains("1. 打击"), "local-only advice");
Check(!McpAdviceEngine.Evaluate(local.Document.RootElement, true).Contains("队友牌"), "no teammate hand");
local.Document.Dispose();

string wrongSeat = multiplayer.Replace("\"local_player_slot\":1", "\"local_player_slot\":0");
Check(McpPollResult.FromJson(wrongSeat, true).Kind == McpPollKind.InvalidState, "reject mismatched local seat");

using (JsonDocument map = JsonDocument.Parse("{\"state_type\":\"map\"}"))
    Check(McpAdviceEngine.Evaluate(map.RootElement, false).Contains("不是可出牌"), "non-combat suppression");

Console.WriteLine("PASS: 4 state/advice checks");

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception($"FAILED: {name}");
}
