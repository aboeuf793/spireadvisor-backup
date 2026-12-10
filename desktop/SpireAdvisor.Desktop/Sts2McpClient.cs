using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace SpireAdvisor.Desktop;

internal sealed class Sts2McpClient : IDisposable
{
    private readonly Uri _baseUri;
    private readonly HttpClient _http;

    internal Sts2McpClient(Uri? baseUri = null, HttpMessageHandler? handler = null)
    {
        _baseUri = baseUri ?? new Uri("http://127.0.0.1:15526/");
        _http = new HttpClient(handler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false
        })
        {
            Timeout = TimeSpan.FromSeconds(2)
        };
    }

    public async Task<McpPollResult> ReadStateAsync(CancellationToken cancellationToken)
    {
        try
        {
            var single = await GetAsync("api/v1/singleplayer", cancellationToken);
            if (single.StatusCode == HttpStatusCode.OK)
                return McpPollResult.FromJson(single.Body, multiplayer: false);
            if (single.StatusCode != HttpStatusCode.Conflict)
                return McpPollResult.Disconnected($"STS2MCP 返回 HTTP {(int)single.StatusCode}。只使用 GET 状态接口。");

            var multi = await GetAsync("api/v1/multiplayer", cancellationToken);
            if (multi.StatusCode == HttpStatusCode.OK)
                return McpPollResult.FromJson(multi.Body, multiplayer: true);
            if (multi.StatusCode == HttpStatusCode.Conflict)
                return McpPollResult.NoRun("当前不在单人或联机对局中。");
            return McpPollResult.Disconnected($"读取联机状态失败：HTTP {(int)multi.StatusCode}。");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return McpPollResult.Disconnected("STS2MCP 本机接口连接超时。");
        }
        catch (HttpRequestException)
        {
            return McpPollResult.Disconnected("无法连接 127.0.0.1:15526；请确认游戏已运行且启用了 STS2MCP。");
        }
    }

    public async Task<McpObservation> ReadObservationAsync(int resetFlags, CancellationToken cancellationToken,
        string? stateType = null, string? screenType = null)
    {
        if (resetFlags <= 0)
            return McpObservation.Unavailable("模型编码参数无效，已暂停建议。");
        try
        {
            var response = await GetAsync($"api/v1/spireadvisor/obs?reset_flags={resetFlags}", cancellationToken);
            if (response.StatusCode != HttpStatusCode.OK)
                return McpObservation.Unavailable($"OBS 桥接不可用：HTTP {(int)response.StatusCode}。");
            using JsonDocument document = JsonDocument.Parse(response.Body);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("status", out JsonElement status) || status.ValueKind != JsonValueKind.String)
                return McpObservation.Unavailable("OBS 桥接返回无效状态。");
            if (status.GetString() != "ok")
            {
                if (status.GetString() == "no_decision" &&
                    root.TryGetProperty("scanner_state", out JsonElement scannerState) &&
                    scannerState.ValueKind == JsonValueKind.String && scannerState.GetString() == "Auto")
                    return McpObservation.Unavailable("当前只有无需模型判断的操作；请手动完成后再看模型建议（独立版不会替你点击）。");
                string reason = root.TryGetProperty("reason", out JsonElement why) && why.ValueKind == JsonValueKind.String
                    ? why.GetString() ?? "" : "";
                string scannerStateName = ReadString(root, "scanner_state") ?? "";
                string scannerNote = ReadString(root, "scanner_note") ?? "";
                return McpObservation.Unavailable(DescribeUnavailable(reason, scannerStateName, scannerNote, stateType, screenType));
            }
            if (!root.TryGetProperty("mode", out JsonElement mode) || mode.ValueKind != JsonValueKind.String || mode.GetString() != "singleplayer" ||
                !root.TryGetProperty("reset_flags", out JsonElement flags) || flags.ValueKind != JsonValueKind.Number || !flags.TryGetInt32(out int actualFlags) || actualFlags != resetFlags ||
                !root.TryGetProperty("episode", out JsonElement episode) || episode.ValueKind != JsonValueKind.Number || !episode.TryGetInt32(out int episodeId) ||
                !root.TryGetProperty("step", out JsonElement step) || step.ValueKind != JsonValueKind.Number || !step.TryGetInt32(out int stepId) ||
                !root.TryGetProperty("frame_base64", out JsonElement encoded) || encoded.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("labels", out JsonElement labelsJson) || labelsJson.ValueKind != JsonValueKind.Array)
                return McpObservation.Unavailable("OBS 元数据不一致，已暂停模型建议。");
            byte[] frame = Convert.FromBase64String(encoded.GetString() ?? "");
            if (frame.Length is < 128 or > 2_000_000 || labelsJson.GetArrayLength() < 2)
                return McpObservation.Unavailable("OBS 帧长度或动作数异常。");
            var labels = new List<string>();
            foreach (JsonElement label in labelsJson.EnumerateArray())
            {
                if (label.ValueKind != JsonValueKind.String)
                    return McpObservation.Unavailable("OBS 动作标签异常。");
                labels.Add(label.GetString() ?? "");
            }
            string decisionKind = root.TryGetProperty("decision_kind", out JsonElement kind) && kind.ValueKind == JsonValueKind.String
                ? kind.GetString() ?? "" : "";
            if (decisionKind.Length > 0 && decisionKind is not ("Map" or "Combat" or "CardSelect" or "Reward" or
                "CardReward" or "Event" or "Shop" or "Rest" or "Treasure" or "Confirm" or "Bundle" or "Crystal"))
                return McpObservation.Unavailable($"SpireAdvisor 尚未接入“{decisionKind}”决策类型，已暂停建议。");
            return new McpObservation(frame, labels, episodeId, stepId, actualFlags, "", decisionKind);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or FormatException or OperationCanceledException)
        {
            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
            return McpObservation.Unavailable("读取 OBS 失败，已暂停模型建议。");
        }
    }

    private static string DescribeUnavailable(string reason, string scannerState, string scannerNote,
        string? stateType, string? screenType)
    {
        if (scannerState == "Auto")
            return "当前只有无需模型判断的操作；请手动完成后再看模型建议（独立版不会替你点击）。";
        if (scannerState == "Busy")
        {
            if (scannerNote is "selection screen opening" or "card select" or "event option running" or "event loading" or
                "rewards" or "relic obtain" or "relic picking" or "chest opening" or "room change" or "busy")
                return "游戏正在切换画面或处理动画，暂时没有可建议的选择；稍后会自动重试。";
            if (scannerNote == "overlay" && stateType == "card_select" && screenType == "simple_select")
                return "已读取候选牌，但 SpireAdvisor 尚未识别这个简单选牌画面；已暂停建议。";
            if (scannerNote == "overlay")
                return "当前弹窗尚未接入 SpireAdvisor 的模型决策；已暂停建议。";
            return "原版扫描器尚未生成可用决策" + (scannerNote.Length > 0 ? $"（{scannerNote}）" : "") + "；已暂停建议。";
        }
        if (reason.Contains("unsupported decision kind", StringComparison.OrdinalIgnoreCase))
            return "原版扫描器返回了尚未接入的决策类型；已暂停建议。";
        return $"模型观测暂不可用：{reason}";
    }

    private static string? ReadString(JsonElement root, string key) =>
        root.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private async Task<(HttpStatusCode StatusCode, string Body)> GetAsync(string path, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_baseUri, path));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, token);
        string body = await response.Content.ReadAsStringAsync(token);
        return (response.StatusCode, body);
    }

    public void Dispose() => _http.Dispose();
}

internal sealed record McpObservation(byte[]? Frame, IReadOnlyList<string> Labels, int Episode, int Step, int ResetFlags, string Message, string DecisionKind = "")
{
    public bool Available => Frame != null;
    public static McpObservation Unavailable(string message) => new(null, Array.Empty<string>(), 0, 0, 0, message);

    public bool SameDecisionAs(McpObservation other)
    {
        if (Frame is null || other.Frame is null || Frame.Length != other.Frame.Length ||
            Episode != other.Episode || Step != other.Step || ResetFlags != other.ResetFlags ||
            DecisionKind != other.DecisionKind ||
            !Labels.SequenceEqual(other.Labels, StringComparer.Ordinal))
            return false;

        // SpireHost header words 5, 6, 13 and 14 are episode, step, auto-steps
        // and host encoding time. They do not describe the decision itself.
        for (int i = 0; i < Frame.Length; i++)
        {
            int word = i >> 2;
            if (word is 5 or 6 or 13 or 14) continue;
            if (Frame[i] != other.Frame[i]) return false;
        }
        return true;
    }
}

internal sealed record McpPollResult(
    McpPollKind Kind,
    bool Multiplayer,
    string Message,
    JsonDocument? Document)
{
    public static McpPollResult FromJson(string body, bool multiplayer)
    {
        try
        {
            var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                document.Dispose();
                return Invalid("STS2MCP 返回的数据不是 JSON 对象，已暂停建议。");
            }
            string stateType = ReadString(document.RootElement, "state_type") ?? "unknown";
            if (stateType is "menu" or "unknown" or "error")
            {
                document.Dispose();
                return NoRun(stateType == "menu" ? "游戏已连接，当前在菜单或尚未开始对局。" : "游戏状态暂不可识别。");
            }

            if (multiplayer && !HasLocalSeat(document.RootElement))
            {
                document.Dispose();
                return Invalid("联机状态没有标明本机玩家，已暂停建议。");
            }

            if (!document.RootElement.TryGetProperty("player", out JsonElement player) || player.ValueKind != JsonValueKind.Object)
            {
                document.Dispose();
                return Invalid("状态中缺少本机玩家信息，已暂停建议。");
            }

            return new(McpPollKind.LiveState, multiplayer, "状态已读取。", document);
        }
        catch (JsonException)
        {
            return Invalid("STS2MCP 返回了无法解析的 JSON，已暂停建议。");
        }
    }

    private static bool HasLocalSeat(JsonElement root)
    {
        if (!root.TryGetProperty("players", out JsonElement players) || players.ValueKind != JsonValueKind.Array)
            return false;
        if (!root.TryGetProperty("local_player_slot", out JsonElement slot) ||
            slot.ValueKind != JsonValueKind.Number || !slot.TryGetInt32(out int localSlot) ||
            localSlot < 0 || localSlot >= players.GetArrayLength())
            return false;
        int localCount = 0;
        int index = 0;
        foreach (JsonElement player in players.EnumerateArray())
        {
            if (player.ValueKind == JsonValueKind.Object &&
                player.TryGetProperty("is_local", out JsonElement isLocal) &&
                isLocal.ValueKind == JsonValueKind.True)
            {
                if (index != localSlot) return false;
                localCount++;
            }
            index++;
        }
        if (localCount != 1 ||
            !root.TryGetProperty("player", out JsonElement localPlayer) ||
            localPlayer.ValueKind != JsonValueKind.Object)
            return false;

        JsonElement seatPlayer = players[localSlot];
        return string.Equals(ReadString(localPlayer, "character"), ReadString(seatPlayer, "character"), StringComparison.Ordinal) &&
               SameInt(localPlayer, seatPlayer, "hp") &&
               SameInt(localPlayer, seatPlayer, "max_hp");
    }

    private static bool SameInt(JsonElement left, JsonElement right, string name) =>
        left.TryGetProperty(name, out JsonElement a) && a.ValueKind == JsonValueKind.Number && a.TryGetInt32(out int av) &&
        right.TryGetProperty(name, out JsonElement b) && b.ValueKind == JsonValueKind.Number && b.TryGetInt32(out int bv) &&
        av == bv;

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static McpPollResult NoRun(string message) => new(McpPollKind.NoRun, false, message, null);
    public static McpPollResult Disconnected(string message) => new(McpPollKind.Disconnected, false, message, null);
    public static McpPollResult Invalid(string message) => new(McpPollKind.InvalidState, false, message, null);
}

internal enum McpPollKind
{
    Disconnected,
    NoRun,
    LiveState,
    InvalidState
}
