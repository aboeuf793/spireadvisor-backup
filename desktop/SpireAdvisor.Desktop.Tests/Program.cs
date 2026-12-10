using System.Net;
using System.Net.Http;
using System.Text.Json;
using SpireAdvisor.Desktop;

const string combat = """
{
  "state_type":"monster",
  "run":{"act":1,"floor":2},
  "battle":{"turn":"player","is_play_phase":true,"enemies":[{"name":"敌人","hp":20,"max_hp":20,"intents":[{"type":"Attack","label":"攻击 8"}]}]},
  "player":{"character":"故障机器人","hp":59,"max_hp":75,"energy":2,"hand":[
    {"index":0,"name":"打击","type":"Attack","cost":"1","description":"造成6点伤害。","can_play":true},
    {"index":1,"name":"防御","type":"Skill","cost":"1","description":"获得5点格挡。","can_play":true},
    {"index":2,"name":"复杂牌","type":"Attack","cost":"1","description":"如果有充能球，造成99点伤害。","can_play":true}
  ]}
}
""";

int checks = 0;
using (JsonDocument document = JsonDocument.Parse(combat))
{
    string advice = McpAdviceEngine.Evaluate(document.RootElement, false);
    Check(advice.Contains("1. 打击") && advice.Contains("2. 防御") && !advice.Contains("复杂牌"), "basic ranking");
    Check(advice.Contains("非 SpireNet 模型"), "model distinction");
    var summary = StateSummary.From(new(McpPollKind.LiveState, false, "", document));
    Check(summary.Enemies.Contains("攻击 8"), "enemy intents array");
}

string multiplayer = combat.TrimEnd()[..^1] + ",\"local_player_slot\":1,\"players\":[{\"is_local\":false,\"character\":\"铁甲战士\",\"hp\":70,\"max_hp\":80,\"hand\":[{\"name\":\"队友牌\"}]},{\"is_local\":true,\"character\":\"故障机器人\",\"hp\":59,\"max_hp\":75}]}";
McpPollResult local = McpPollResult.FromJson(multiplayer, true);
Check(local.Kind == McpPollKind.LiveState, "local seat validation");
string localAdvice = McpAdviceEngine.Evaluate(local.Document!.RootElement, true);
Check(localAdvice.Contains("1. 打击") && !localAdvice.Contains("队友牌"), "local-only advice");
Check(!StateSummary.From(local).Hand.Contains("队友牌"), "no teammate private display");
local.Document.Dispose();

string wrongSeat = multiplayer.Replace("\"local_player_slot\":1", "\"local_player_slot\":0");
Check(McpPollResult.FromJson(wrongSeat, true).Kind == McpPollKind.InvalidState, "reject mismatched local seat");
string duplicateLocal = multiplayer.Replace("\"is_local\":false", "\"is_local\":true");
Check(McpPollResult.FromJson(duplicateLocal, true).Kind == McpPollKind.InvalidState, "reject duplicate local seats");
string mismatchedPlayer = multiplayer.Replace("\"hp\":59,\"max_hp\":75,\"energy\":2", "\"hp\":58,\"max_hp\":75,\"energy\":2");
Check(McpPollResult.FromJson(mismatchedPlayer, true).Kind == McpPollKind.InvalidState, "reject mismatched local player details");
Check(McpPollResult.FromJson("{bad json", true).Kind == McpPollKind.InvalidState, "reject malformed JSON");

using (JsonDocument map = JsonDocument.Parse("{\"state_type\":\"map\"}"))
    Check(McpAdviceEngine.Evaluate(map.RootElement, false).Contains("不是可出牌"), "non-combat suppression");
using (JsonDocument busy = JsonDocument.Parse(combat.Replace("\"is_play_phase\":true", "\"is_play_phase\":false")))
    Check(McpAdviceEngine.Evaluate(busy.RootElement, false).Contains("暂停建议"), "busy combat suppression");

var singleHandler = new RecordingHandler((HttpStatusCode.OK, combat));
using (var client = new Sts2McpClient(handler: singleHandler))
{
    McpPollResult result = await client.ReadStateAsync(CancellationToken.None);
    Check(result.Kind == McpPollKind.LiveState && !result.Multiplayer, "singleplayer HTTP state");
    result.Document?.Dispose();
}
Check(singleHandler.Requests.Count == 1 && singleHandler.Requests[0] == "GET /api/v1/singleplayer", "singleplayer GET only");

var multiHandler = new RecordingHandler((HttpStatusCode.Conflict, "{}"), (HttpStatusCode.OK, multiplayer));
using (var client = new Sts2McpClient(handler: multiHandler))
{
    McpPollResult result = await client.ReadStateAsync(CancellationToken.None);
    Check(result.Kind == McpPollKind.LiveState && result.Multiplayer, "multiplayer HTTP state");
    result.Document?.Dispose();
}
Check(multiHandler.Requests.SequenceEqual(["GET /api/v1/singleplayer", "GET /api/v1/multiplayer"]), "multiplayer GET only");

string frame = Convert.ToBase64String(new byte[128]);
string validObs = $$"""{"status":"ok","mode":"singleplayer","reset_flags":7,"episode":2,"step":3,"frame_base64":"{{frame}}","labels":["A","B"]}""";
var obsHandler = new RecordingHandler((HttpStatusCode.OK, validObs));
using (var client = new Sts2McpClient(handler: obsHandler))
{
    McpObservation obs = await client.ReadObservationAsync(7, CancellationToken.None);
    Check(obs.Available && obs.Frame!.Length == 128 && obs.Labels.Count == 2, "valid OBS frame");
}
Check(obsHandler.Requests.SequenceEqual(["GET /api/v1/spireadvisor/obs"]), "OBS GET only");
string rewardObs = validObs.Replace("\"labels\"", "\"decision_kind\":\"CardReward\",\"labels\"");
using (var client = new Sts2McpClient(handler: new RecordingHandler((HttpStatusCode.OK, rewardObs))))
    Check((await client.ReadObservationAsync(7, CancellationToken.None)).DecisionKind == "CardReward", "card reward OBS kind");
foreach (string kind in new[] { "Combat", "Map", "Event", "Shop", "Rest", "Treasure", "Reward", "CardSelect", "Bundle", "Crystal", "Confirm" })
{
    using var client = new Sts2McpClient(handler: new RecordingHandler((HttpStatusCode.OK, rewardObs.Replace("CardReward", kind))));
    Check((await client.ReadObservationAsync(7, CancellationToken.None)).DecisionKind == kind, $"supported {kind} OBS kind");
}
using (var client = new Sts2McpClient(handler: new RecordingHandler((HttpStatusCode.OK, rewardObs.Replace("CardReward", "UnknownKind")))))
    Check(!(await client.ReadObservationAsync(7, CancellationToken.None)).Available, "reject unknown decision kind");
using (var client = new Sts2McpClient(handler: new RecordingHandler((HttpStatusCode.OK, rewardObs.Replace("CardReward", "Terminal")))))
    Check(!(await client.ReadObservationAsync(7, CancellationToken.None)).Available, "reject non-decision terminal state");
var original = new McpObservation(new byte[128], ["A", "B"], 1, 2, 7, "");
var timed = (byte[])original.Frame!.Clone();
timed[56] = 27; // Header word 14: host encoding time.
Check(original.SameDecisionAs(original with { Frame = timed }), "ignore OBS host timing");
timed[64] = 1;
Check(!original.SameDecisionAs(original with { Frame = timed }), "detect changed OBS content");
Check(!original.SameDecisionAs(original with { Step = 3 }), "detect changed OBS step");
Check(!original.SameDecisionAs(original with { Labels = ["A", "C"] }), "detect changed OBS labels");
Check(!original.SameDecisionAs(original with { DecisionKind = "CardReward" }), "detect changed decision kind");
string cardReward = """{"state_type":"card_reward","player":{"character":"故障机器人","hp":59,"max_hp":75},"card_reward":{"cards":[{"name":"冷静头脑","description":"生成冰霜。","index":0}],"can_skip":true}}""";
McpPollResult rewardState = McpPollResult.FromJson(cardReward, false);
Check(rewardState.Kind == McpPollKind.LiveState, "card reward is live state");
StateSummary rewardSummary = StateSummary.From(rewardState);
Check(rewardSummary.Hand.Contains("冷静头脑") && rewardSummary.Enemies.Contains("可以跳过"), "card reward summary");
rewardState.Document?.Dispose();
string cardSelect = """{"state_type":"card_select","player":{"character":"故障机器人","hp":59,"max_hp":75,"hand":[{"name":"手牌甲"}]},"card_select":{"screen_type":"simple_select","prompt":"选择一张牌","cards":[{"id":"A","name":"候选甲"},{"id":"B","name":"候选乙"}]}}""";
McpPollResult selectState = McpPollResult.FromJson(cardSelect, false);
StateSummary selectSummary = StateSummary.From(selectState);
Check(selectSummary.Hand.Contains("候选甲") && selectSummary.Hand.Contains("候选乙") && selectSummary.Hand.Contains("选择一张牌"), "simple card-select candidates shown");
Check(!selectSummary.Hand.Contains("手牌甲"), "selection candidates are not overwritten by combat hand");
Check(selectSummary.Enemies.Contains("候选牌列在上方"), "simple card-select prompt shown");
selectState.Document?.Dispose();
string rewards = """{"state_type":"rewards","player":{"character":"故障机器人","hp":59,"max_hp":75},"rewards":{"items":[{"type":"gold","description":"10金币"},{"type":"card","description":"卡牌奖励"}]}}""";
McpPollResult rewardList = McpPollResult.FromJson(rewards, false);
Check(StateSummary.From(rewardList).Enemies.Contains("10金币"), "reward items summary");
rewardList.Document?.Dispose();
using (var client = new Sts2McpClient(handler: new RecordingHandler((HttpStatusCode.OK,
    """{"status":"no_decision","scanner_state":"Auto","reason":"Original advisor scanner is not at a model decision point."}"""))))
    Check((await client.ReadObservationAsync(7, CancellationToken.None)).Message.Contains("请手动完成"), "auto step prompt");
using (var client = new Sts2McpClient(handler: new RecordingHandler((HttpStatusCode.OK,
    """{"status":"no_decision","scanner_state":"Busy","scanner_note":"overlay","reason":"Original advisor scanner is not at a model decision point."}"""))))
    Check((await client.ReadObservationAsync(7, CancellationToken.None, "card_select", "simple_select")).Message.Contains("尚未识别这个简单选牌画面"), "simple card-select diagnosis");
using (var client = new Sts2McpClient(handler: new RecordingHandler((HttpStatusCode.OK, validObs.Replace("\"singleplayer\"", "7")))))
    Check(!(await client.ReadObservationAsync(7, CancellationToken.None)).Available, "reject invalid OBS mode type");
using (var client = new Sts2McpClient(handler: new RecordingHandler((HttpStatusCode.OK, validObs.Replace("\"reset_flags\":7", "\"reset_flags\":8")))))
    Check(!(await client.ReadObservationAsync(7, CancellationToken.None)).Available, "reject mismatched OBS reset flags");

var menuHandler = new RecordingHandler((HttpStatusCode.Conflict, "{}"), (HttpStatusCode.Conflict, "{}"));
using (var client = new Sts2McpClient(handler: menuHandler))
{
    McpPollResult result = await client.ReadStateAsync(CancellationToken.None);
    Check(result.Kind == McpPollKind.NoRun, "no run state");
}

Console.WriteLine($"PASS: {checks} state/advice/HTTP checks");

void Check(bool condition, string name)
{
    if (!condition) throw new Exception($"FAILED: {name}");
    checks++;
}

internal sealed class RecordingHandler(params (HttpStatusCode Status, string Body)[] responses) : HttpMessageHandler
{
    private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new(responses);
    public List<string> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add($"{request.Method} {request.RequestUri?.AbsolutePath}");
        var next = _responses.Dequeue();
        return Task.FromResult(new HttpResponseMessage(next.Status) { Content = new StringContent(next.Body) });
    }
}
