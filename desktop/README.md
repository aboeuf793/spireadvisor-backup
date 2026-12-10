# SpireAdvisor 独立桌面端（STS2MCP 桥接预览）

Windows 置顶面板从本机 `127.0.0.1:15526` 读取 `GET /api/v1/singleplayer`；检测到联机时改读 `GET /api/v1/multiplayer`。按住面板顶部标题栏的任意空白处或标题文字即可拖动。客户端不会发出 POST，也不会点击、投票或控制游戏。游戏中只勾选 **STS2 MCP**，不要勾选旧版 **SpireAdvisor** mod；修改勾选后需要重启游戏。

桌面端显示本机角色、生命/能量/手牌、公共敌人及意图；卡牌奖励和卡牌选择画面显示候选牌。`dist/SpireAdvisor.Desktop.ModelPreview` 是 SpireNet 模型预览版：它从只读 `GET /api/v1/spireadvisor/obs` 获取原编码器的二进制 OBS，送至本机推理服务，并核对动作数、角色、编码参数和状态是否过期。药水的领取、购买、使用或丢弃由这些决策中的合法动作表示。遇到忙碌动画、未识别画面、无效 OBS 或未知决策类型时，面板显示具体暂停原因并清除旧排名。旧版 `dist/SpireAdvisor.Desktop` 仍是非模型基础建议版。联机模型观测尚未验证，面板不会将联机 JSON 填零后送入单人模型，也不会展示看似有效的联机模型排名。

### 原版模型决策接入状态

| 决策类别 | 当前接入情况 | 游戏内验证 |
| --- | --- | --- |
| 战斗：出牌、目标、结束回合、药水 | 已接入 | 已看到排名 |
| 路线 | 已接入 | 已看到排名 |
| 卡牌奖励 | 已接入 | 已看到排名 |
| 事件 | 已接入 | 已看到排名 |
| 选牌 | 启动时安装只读选择捕获；事件后的 simple_select 已补入捕获路径 | 五选一画面已看到排名，5 个候选牌与动作标签逐项对应；其他选牌细分场景待验证 |
| 普通奖励 | 已接入 | 待验证 |
| 商店 | 已接入 | 待验证 |
| 火堆 | 已接入 | 待验证 |
| 宝箱／遗物 | 已接入 | 待验证 |
| 确认 | 已接入 | 待验证 |
| 卡包 | 已接入 | 待验证 |
| 水晶球 | 已接入 | 待验证 |

同名怪的单体目标标签会按屏幕上实际点击区域的位置标注“同名怪中左起第几只”，并附当前生命/格挡供核对。若这些怪的可视位置暂时不可读取或左右重叠，桥接暂停该帧模型建议，不给出无法辨认的目标。

## 使用

1. 关闭游戏后，将 `third_party/compat-branch/STS2MCP-fix-v0.111-compat` 针对 STS2 v0.114.0 编译出的 `STS2_MCP.dll` 安装到游戏的 `mods` 目录。该兼容版的 HTTP 入口只接受 GET，状态读取不会自动点击宝箱或打开商店。
2. 启动游戏，只勾选 **STS2 MCP**，保持 **SpireAdvisor** 游戏内 mod 未勾选，重启游戏使设置生效。
3. 运行 `dist/SpireAdvisor.Desktop.ModelPreview/SpireAdvisor.Desktop.exe`。此构建需要 Windows 上的 .NET 9 Desktop Runtime、本机 Python + PyTorch 和已下载的模型权重；本机推理服务监听 `127.0.0.1:47800`。
4. 进入单人战斗、卡牌奖励、路线、事件、商店等画面检查真实模型建议；再由未装相关 mod 的队友加入测试局，分别测试你做房主和加入者。联机功能仍按实验性处理，未完成实测前不保证与所有版本/队友环境兼容。

若要回退，关闭游戏和建议面板后，将 `artifacts/pre-all-choice-capture-20261210/STS2_MCP.dll` 放回游戏 `mods` 目录，并把同一备份目录下对应的桌面程序文件放回 `dist/SpireAdvisor.Desktop.ModelPreview4` 或 `dist/SpireAdvisor.Desktop.ModelPreview`。也可以直接取消勾选 **STS2 MCP** 并重启游戏。更早版本的备份仍在 `artifacts` 目录；备份文件不上传到 GitHub。

如果只想回退可拖动标题栏，关闭建议面板后，可从 `artifacts/pre-draggable-20261210` 恢复对应目录中的桌面程序文件；游戏模组不需要更换。

## 构建与测试

```powershell
dotnet run --project .\desktop\SpireAdvisor.Desktop.Tests\SpireAdvisor.Desktop.Tests.csproj -c Release
dotnet publish .\desktop\SpireAdvisor.Desktop\SpireAdvisor.Desktop.csproj -c Release -o .\dist\SpireAdvisor.Desktop
```

测试使用离线模拟接口验证仅发送 GET、联机本机座位判定、私有队友信息不显示、错误/断线时停用建议。实际主机/加入者联机、未装 mod 队友的可加入性与模型策略质量，需要真实对局单独验收。
