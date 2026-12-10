using System.Windows;
using System.Windows.Media;

namespace SpireAdvisor.Desktop;

public partial class MainWindow : Window
{
    private readonly Sts2McpClient _client = new();
    private readonly SpireNetAdvice _model;
    private readonly CancellationTokenSource _stop = new();
    private McpPollKind? _lastKind;
    private bool _lastMultiplayer;
    private string _lastStateType = "";

    public MainWindow()
    {
        InitializeComponent();
        _model = new SpireNetAdvice(_client);
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await PollLoopAsync(_stop.Token);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // Normal window shutdown while an HTTP read is in flight.
        }
        catch (Exception ex)
        {
            ConnectionText.Text = "建议面板发生错误";
            AdviceText.Text = $"建议已停止：{ex.Message}";
        }
        finally
        {
            _client.Dispose();
            _stop.Dispose();
        }
    }

    private async Task PollLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            McpPollResult result = await _client.ReadStateAsync(token);
            string? stateType = null;
            string? screenType = null;
            try
            {
                if (result.Document?.RootElement.TryGetProperty("state_type", out var state) == true &&
                    state.ValueKind == System.Text.Json.JsonValueKind.String)
                    stateType = state.GetString();
                if (result.Document?.RootElement.TryGetProperty("card_select", out var selection) == true &&
                    selection.ValueKind == System.Text.Json.JsonValueKind.Object &&
                    selection.TryGetProperty("screen_type", out var screen) && screen.ValueKind == System.Text.Json.JsonValueKind.String)
                    screenType = screen.GetString();
                Render(result);
            }
            finally
            {
                result.Document?.Dispose();
            }
            if (result.Kind == McpPollKind.LiveState && !result.Multiplayer)
            {
                var advice = await _model.ReadAsync(token, stateType, screenType);
                AdviceTitle.Text = advice.Model ? "SpireNet 模型建议" : "SpireNet 模型建议 · 暂停";
                AdviceText.Text = advice.Text;
            }
            else
            {
                _model.Clear();
                AdviceTitle.Text = result.Multiplayer ? "联机模型建议 · 尚未验证" : "SpireNet 模型建议 · 等待观测";
            }
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void Render(McpPollResult result)
    {
        string stateType = result.Document?.RootElement.TryGetProperty("state_type", out var state) == true &&
            state.ValueKind == System.Text.Json.JsonValueKind.String ? state.GetString() ?? "" : "";
        bool screenChanged = _lastKind != result.Kind || _lastMultiplayer != result.Multiplayer || _lastStateType != stateType;
        _lastKind = result.Kind;
        _lastMultiplayer = result.Multiplayer;
        _lastStateType = stateType;
        ConnectionText.Text = result.Kind switch
        {
            McpPollKind.LiveState => $"已连接 · { (result.Multiplayer ? "联机" : "单人") }",
            McpPollKind.NoRun => "游戏已连接 · 等待对局",
            McpPollKind.InvalidState => "状态不完整 · 已暂停建议",
            _ => "未连接 STS2MCP"
        };
        ConnectionDot.Fill = result.Kind switch
        {
            McpPollKind.LiveState => new SolidColorBrush(Color.FromRgb(105, 205, 125)),
            McpPollKind.NoRun => new SolidColorBrush(Color.FromRgb(226, 183, 78)),
            _ => new SolidColorBrush(Color.FromRgb(205, 93, 75))
        };

        if (result.Kind == McpPollKind.LiveState)
        {
            StateSummary summary = StateSummary.From(result);
            PlayerHeading.Text = $"{summary.Character} · {summary.Mode}";
            PlayerDetails.Text = string.Join("   ", new[] { summary.Health, summary.ActFloor }.Where(s => !string.IsNullOrWhiteSpace(s)));
            HandText.Text = summary.Hand;
            EnemyText.Text = summary.Enemies;
            HandHeading.Text = stateType switch
            {
                "card_reward" => "候选卡牌",
                "card_select" => "当前选牌",
                _ => "手牌 / 当前状态"
            };
            EnemyHeading.Text = stateType is "monster" or "elite" or "boss" ? "敌方意图" :
                stateType == "card_select" ? "选择说明" : "当前画面";
            if (screenChanged)
                AdviceText.Text = result.Multiplayer
                    ? "联机本机座位可读；模型观测尚未完成隐私与动作验证，因此不显示模型排名。"
                    : "正在读取 SpireNet 模型观测…";
        }
        else
        {
            PlayerHeading.Text = result.Kind == McpPollKind.NoRun ? "等待开始对局" : "状态暂不可用";
            PlayerDetails.Text = result.Message;
            HandText.Text = "—";
            EnemyText.Text = "—";
            HandHeading.Text = "手牌 / 当前状态";
            EnemyHeading.Text = "敌方意图";
            AdviceText.Text = "没有可信的当前状态，因此不会显示建议。";
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Header_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.LeftButton == System.Windows.Input.MouseButtonState.Pressed &&
            e.OriginalSource is System.Windows.Controls.TextBlock or System.Windows.Shapes.Ellipse)
            DragMove();
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _stop.Cancel();
    }
}
