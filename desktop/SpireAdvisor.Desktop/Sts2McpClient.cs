using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace SpireAdvisor.Desktop;

internal sealed class Sts2McpClient : IDisposable
{
    private static readonly Uri BaseUri = new("http://127.0.0.1:15526/");
    private readonly HttpClient _http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false
    })
    {
        Timeout = TimeSpan.FromSeconds(2)
    };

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

    private async Task<(HttpStatusCode StatusCode, string Body)> GetAsync(string path, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseUri, path));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, token);
        string body = await response.Content.ReadAsStringAsync(token);
        return (response.StatusCode, body);
    }

    public void Dispose() => _http.Dispose();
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
        return localCount == 1;
    }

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
