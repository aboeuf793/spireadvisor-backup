# SpireAdvisor 独立桌面端（预览）

Windows 置顶面板通过 `GET http://127.0.0.1:15526/api/v1/singleplayer` 及联机时的 `GET /api/v1/multiplayer` 读取游戏状态。客户端不发送 POST、不控制游戏。

当前版本是安全的状态读取预览：展示本机玩家信息、手牌及可见敌人。SpireNet 仍需要由 SpireAdvisor 的游戏内观测编码器生成二进制 OBS 帧；目前没有经过验证的 STS2MCP JSON → OBS 转换，因此本版本明确不生成模型建议。要启用真正的模型建议，需要另行实现并与原版编码器逐帧对拍的外部状态编码器。

构建（需要 .NET 9 SDK）：

```powershell
dotnet publish .\desktop\SpireAdvisor.Desktop\SpireAdvisor.Desktop.csproj -c Release -r win-x64 --self-contained false
```

运行前，在游戏 Mods 设置中启用 STS2MCP。当前联机接口仍应视作实验功能；建议先用测试局验证。
