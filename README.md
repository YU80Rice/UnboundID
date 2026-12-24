# UnboundID · 无界 ID

**同一个 ID，两件都能拿。** 为 Unturned 的创意工坊物品解决数字编号冲突。

[下载 RC8 单人预发布版](https://github.com/YU80Rice/UnboundID/releases/tag/26.12.24-RC8) · [English](#english) · [从源码构建](#build)

例如，中国南方的上衣和 Arid 的眼镜都用了 **59878**。在中国南方单人实测中，未安装时输入 `/give 59878/2` 得到两副眼镜。安装后，相同的指令先列出两个来源，不会擅自发放。按提示分别领取，上衣和眼镜就能同时放在背包里。

## 安装

1. 退出游戏，备份存档。准备已装好 BepInEx 5 的 Unturned（本次使用 5.4.23.5）。
2. 从 Releases 下载 **UnboundID.zip**，不是 GitHub 自动生成的 Source code。解压到游戏根目录，确认只有一份 `BepInEx/plugins/UnboundID.dll`。
3. 载入所需创意工坊内容。演示指令需要在单人地图启用作弊。插件不包含地图、游戏文件或加载器。

## 遇到重号怎么选？

| 输入 | 作用 |
| --- | --- |
| `/give 59878` | 有多个候选时列出来源和可照抄的指令 |
| `/give 59878@3` | 领取本机来源 3 的一件物品 |
| `/give 59878@4/2` | 领取本机来源 4 的两件物品 |
| `/id 59878` | 只看候选，不发放 |
| `/id` | 查看本机来源编号表 |

**不用记编号。** 示例中的 @3 和 @4 只代表本次环境，按你自己聊天栏里的提示输入。★ 表示当前地图来源。没有冲突的普通数字指令保留原有行为。

来源选择器也接受简称、完整工坊 ID 和原版标记 `@0`。同一来源还有多个候选时，按提示使用形如 `@3.2` 的选择码。
来源表 `BepInEx/UnboundID/source-numbers.dat` 由插件维护，请勿手改。自定义简称可在同目录的 `source-aliases.txt` 中每行填写一条 `别名=来源键`。

## 验证范围

RC8 是单人预发布版。在中国南方单人游戏中验证了真实聊天框提示、按来源领取、物品共存和来源悬浮提示。多人联机、专用服务器、跨客户端权限隔离和超长候选列表不在本次实机结论内。长来源名称可能被截断。反馈问题时请附地图、模组、指令、预期和实际结果，先移除日志中的私人信息。

## English

UnboundID distinguishes Unturned Workshop items that share a numeric ID. This **single-player preview** was tested on the 中国南方 map. Multiplayer and dedicated servers are not validated for this release.

Back up saves, install BepInEx 5, then extract **UnboundID.zip** into the game folder. Enable cheats in single-player to use commands. Try `/give 59878`: if the ID is ambiguous, follow the suggested commands instead of guessing a source. Use `/id` for the local source list or `/id 59878` to inspect candidates. Source numbers vary by installation. Chat messages are in Chinese.

## Build

需要 .NET SDK、.NET Framework 4.7.2 引用程序集和本机已安装 BepInEx 的游戏。将示例路径替换为自己的游戏目录。Game and loader assemblies are referenced locally and are not redistributed.

```powershell
dotnet build src/UnboundID -c Release -p:UnturnedDir="D:/Steam/steamapps/common/Unturned"
```

输出 / Output: `src/UnboundID/bin/Release/UnboundID.dll`.

For binary comparison with RC8, append `-p:SourceRevisionId=cea6f6c2169cb91f698af07c65ad50a2f0051953` to restore the original build metadata. This is the private development baseline recorded in the DLL, not a public commit. The verification build used SDK 10.0.400-preview.0.26322.102 and the same local dependencies.

## License

[GPL-3.0-only](LICENSE) · GNU General Public License version 3 only. This independent plugin is not affiliated with the game developer.
