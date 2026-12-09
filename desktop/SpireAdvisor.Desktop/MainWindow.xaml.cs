using System.Net.Sockets;
using System.Windows;
using System.Windows.Media;

namespace SpireAdvisor.Desktop;

public partial class MainWindow : Window
{
    private readonly Sts2McpClient _client = new();
    private readonly CancellationTokenSource _stop = new();

    public MainWindow()
    {
        InitializeComponent();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        await PollLoopAsync(_stop.Token);
    }

    private async Task PollLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            McpPollResult result = await _client.ReadStateAsync(token);
            try
            {
                Render(result);
            }
            finally
            {
                result.Document?.Dispose();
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
            AdviceText.Text = summary.AdviceStatus;
        }
        else
        {
            PlayerHeading.Text = result.Kind == McpPollKind.NoRun ? "等待开始对局" : "状态暂不可用";
            PlayerDetails.Text = result.Message;
            HandText.Text = "—";
            EnemyText.Text = "—";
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
        _client.Dispose();
        _stop.Dispose();
    }
}
