using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text.Json;

namespace SpireAdvisor.Desktop;

internal sealed class SpireNetAdvice
{
    private readonly Sts2McpClient _bridge;
    private McpObservation? _lastObservation;
    private string _lastText = "";

    public SpireNetAdvice(Sts2McpClient bridge) => _bridge = bridge;

    public void Clear()
    {
        _lastObservation = null;
        _lastText = "";
    }

    public async Task<(bool Model, string Text)> ReadAsync(CancellationToken token, string? stateType = null, string? screenType = null)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            await EnsureServerAsync(timeout.Token);
            using JsonDocument hello = await CallAsync(new { op = "hello" }, null, timeout.Token);
            if (!Ok(hello.RootElement) || ReadString(hello.RootElement, "server") != "advisor/1" ||
                !ReadInt(hello.RootElement, "reset_flags", out int flags) || flags <= 0)
                return Pause("本地推理服务握手失败，模型建议已暂停。");

            for (int attempt = 0; attempt < 2; attempt++)
            {
                McpObservation obs = await _bridge.ReadObservationAsync(flags, timeout.Token, stateType, screenType);
                if (!obs.Available)
                    return Pause(obs.Message);
                if (_lastObservation is not null && _lastObservation.SameDecisionAs(obs))
                    return (true, _lastText);

                using JsonDocument answer = await CallAsync(new
                {
                    op = "infer", id = obs.Step, game = "sts2mcp-desktop",
                    prev_action = -1, reset_flags = flags, peek = true
                }, obs.Frame, timeout.Token);
                JsonElement root = answer.RootElement;
                if (!Ok(root))
                {
                    if (ReadString(root, "error") == "reset_flags_mismatch" &&
                        ReadInt(root, "reset_flags", out int nextFlags) && nextFlags > 0 && nextFlags != flags)
                    {
                        flags = nextFlags;
                        continue;
                    }
                    return Pause($"模型拒绝当前观测：{ReadString(root, "error") ?? "未知错误"}。");
                }
                if (!ReadInt(root, "n_actions", out int count) || count != obs.Labels.Count ||
                    root.TryGetProperty("character_mismatch", out JsonElement mismatch) && mismatch.ValueKind == JsonValueKind.True ||
                    !root.TryGetProperty("actions", out JsonElement actions) || actions.ValueKind != JsonValueKind.Array)
                    return Pause("模型动作数或角色与当前游戏不匹配，建议已暂停。");

                var lines = new List<string>();
                foreach (JsonElement action in actions.EnumerateArray())
                {
                    if (action.ValueKind != JsonValueKind.Object ||
                        !ReadInt(action, "row", out int row) || row < 0 || row >= count ||
                        !action.TryGetProperty("prob", out JsonElement probability) ||
                        probability.ValueKind != JsonValueKind.Number ||
                        !probability.TryGetDouble(out double p) || !double.IsFinite(p))
                        return Pause("模型返回的动作排名无效，建议已暂停。");
                    if (action.TryGetProperty("banned", out JsonElement banned) && banned.ValueKind == JsonValueKind.True)
                        continue;
                    lines.Add($"{lines.Count + 1}. {obs.Labels[row]}  {p:P1}");
                    if (lines.Count == 5) break;
                }
                if (lines.Count == 0)
                    return Pause("模型未返回可用动作，建议已暂停。");

                McpObservation current = await _bridge.ReadObservationAsync(flags, timeout.Token);
                if (!current.SameDecisionAs(obs))
                    return Pause("游戏状态已变化，正在等待新的模型建议。");

                string model = ReadString(root, "model_file") ?? "SpireNet";
                string context = obs.DecisionKind switch
                {
                    "Map" => " · 路线",
                    "CardReward" => " · 卡牌奖励",
                    "CardSelect" => " · 选牌",
                    "Reward" => " · 领取奖励",
                    "Event" => " · 事件",
                    "Shop" => " · 商店",
                    "Rest" => " · 火堆",
                    "Treasure" => " · 宝箱",
                    "Confirm" => " · 确认",
                    "Bundle" => " · 卡包",
                    "Crystal" => " · 水晶球",
                    _ => ""
                };
                _lastText = model + context + Environment.NewLine + string.Join(Environment.NewLine, lines);
                _lastObservation = current;
                return (true, _lastText);
            }
            return Pause("模型编码参数反复变化，建议已暂停。");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return Pause("本地模型连接或推理超时，建议已暂停。");
        }
        catch (Exception ex) when (ex is SocketException or IOException or JsonException or InvalidOperationException)
        {
            return Pause($"本地模型暂不可用：{ex.Message}");
        }
    }

    private (bool Model, string Text) Pause(string text)
    {
        _lastObservation = null;
        _lastText = "";
        return (false, text);
    }

    private static async Task EnsureServerAsync(CancellationToken token)
    {
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", 47800, token);
            return;
        }
        catch (SocketException) { }

        string python = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".spireadvisor", "py311", "python.exe");
        string script = Path.Combine(AppContext.BaseDirectory, "server", "advisor_server.py");
        string vocab = Path.Combine(AppContext.BaseDirectory, "vocab");
        string models = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SpireAdvisor", "models");
        if (!File.Exists(python) || !File.Exists(script) || !File.Exists(Path.Combine(vocab, "vocab.json")) ||
            !Directory.Exists(models))
            throw new InvalidOperationException("缺少 Python、模型文件或随程序附带的编码资源。");
        var start = new ProcessStartInfo(python)
        {
            WorkingDirectory = Path.GetDirectoryName(script)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        foreach (string arg in new[] { script, "--host", "127.0.0.1", "--port", "47800", "--models-dir", models,
            "--vocab-dir", vocab, "--device", "cpu", "--parent-pid", Environment.ProcessId.ToString() })
            start.ArgumentList.Add(arg);
        using Process? process = Process.Start(start);
        if (process is null) throw new InvalidOperationException("无法启动本地模型服务。");
        for (int i = 0; i < 80; i++)
        {
            token.ThrowIfCancellationRequested();
            if (process.HasExited) throw new InvalidOperationException("本地模型服务启动后立即退出。");
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync("127.0.0.1", 47800, token);
                return;
            }
            catch (SocketException) { await Task.Delay(200, token); }
        }
        throw new InvalidOperationException("本地模型服务未能启动。");
    }

    private static async Task<JsonDocument> CallAsync(object header, byte[]? frame, CancellationToken token)
    {
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", 47800, token);
        await using NetworkStream stream = client.GetStream();
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(header);
        int frameLength = frame?.Length ?? 0;
        int payloadLength = checked(4 + json.Length + frameLength);
        if (payloadLength > 4_194_304) throw new InvalidOperationException("模型请求超过安全长度。");
        byte[] request = new byte[4 + payloadLength];
        BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(0, 4), payloadLength);
        BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(4, 4), json.Length);
        json.CopyTo(request.AsSpan(8));
        if (frame is not null) frame.CopyTo(request.AsSpan(8 + json.Length));
        await stream.WriteAsync(request, token);
        byte[] prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, token);
        int length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (length is <= 0 or > 4_194_304) throw new InvalidOperationException("模型响应长度异常。");
        byte[] body = new byte[length];
        await stream.ReadExactlyAsync(body, token);
        return JsonDocument.Parse(body);
    }

    private static bool Ok(JsonElement root) => root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty("ok", out JsonElement ok) && ok.ValueKind == JsonValueKind.True;
    private static string? ReadString(JsonElement root, string key) =>
        root.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static bool ReadInt(JsonElement root, string key, out int number)
    {
        number = 0;
        return root.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out number);
    }
}
