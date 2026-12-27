# UnboundID · 无界 ID

**同一个 ID，两件都能拿。** 为 Unturned 的创意工坊物品解决数字编号冲突。

[下载 RC9 正式版](https://github.com/YU80Rice/UnboundID/releases/tag/26.12.27-RC9) · [观看演示](https://github.com/YU80Rice/UnboundID/releases/download/26.12.27-RC9/UnboundID-RC9.mp4) · [English](#english) · [从源码构建](#build)

## 地图自然刷新：不用输入指令

同时加载中国南方和 Arid 时，两个模组可能把同一个数字分给了不同物品。**地图刷东西时，不能只看数字，还要看是谁在引用这个编号。**

UnboundID 会在地图首次生成地面物品和后续补刷时，结合当前地图、生成表的来源和模组依赖关系，判断这个刷新点要生成哪件物品。例如，若两张地图各自的生成表引用了同一个编号，而来源信息足以区分它们，就能在中国南方刷出它引用的物品，在 Arid 刷出另一件。地图也可能引用其他资源包，所以并非一律选地图自己的物品。

插件不会因为两个物品重号，就把它们都加到掉落表里。下面的 59878 是手动领取示例，不代表它会在地面自然刷新。

## 冲突列表是每次输指令才检测的吗？

**不是每次重扫。游戏加载资源后建索引，输入指令时查索引、生成提示。**

- **加载资源时**，插件把物品按编号归类，保留各自的来源和唯一标识（GUID）。同一个编号下可以有多条记录。
- **输入指令时**，插件先检查索引是否可用。索引有效就直接查这个编号，再根据当前地图和指令中的数量生成提示。例如，输入 `/give 59878/2`，推荐指令也会保留 `/2`。
- **资源刷新后**，旧索引会被标记为需要更新。如果指令到来时索引还没建好或已失效，资源加载完成后，这次查询也可以触发重建。

## 手动领取：同一个编号，自己选来源

例如，中国南方的上衣和 Arid 的眼镜都用了 **59878**。在中国南方单人实测中，未安装时输入 `/give 59878/2` 得到两副眼镜。安装后，相同的指令先列出两个来源，不会擅自发放。按提示分别领取，上衣和眼镜就能同时放在背包里。

## 安装

1. 退出游戏，备份存档。准备已装好 BepInEx 5 的 Unturned（本次使用 5.4.23.5）。
2. 从 Releases 下载 **UnboundID.zip**，不是 GitHub 自动生成的 Source code。解压到游戏根目录，确认只有一份 `BepInEx/plugins/UnboundID.dll`。
3. 载入所需创意工坊内容。演示指令需要在单人地图启用作弊。插件不包含地图、游戏文件或加载器。

4. 联机时，专服和所有客户端均安装同一版插件。按服务器提示选择来源，使用指令需要相应权限。配置好服务器所需的地图和资源包。用没有启用 BattlEye 的模组环境测试。

## 指令速查

| 输入 | 作用 |
| --- | --- |
| `/give 59878` | 有多个候选时列出来源和可照抄的指令 |
| `/give 59878@3` | 领取当前环境来源 3 的一件物品 |
| `/give 59878@4/2` | 领取当前环境来源 4 的两件物品 |
| `/id 59878` | 只看候选，不发放 |
| `/id` | 查看当前环境来源编号表 |

**不用记编号。** 示例中的 @3 和 @4 只代表本次环境，按你自己聊天栏里的提示输入。★ 表示当前地图来源。没有冲突的普通数字指令保留原有行为。

来源选择器也接受简称、完整工坊 ID 和原版标记 `@0`。同一来源还有多个候选时，按提示使用形如 `@3.2` 的选择码。
来源表 `BepInEx/UnboundID/source-numbers.dat` 由插件维护，请勿手改。自定义简称可在同目录的 `source-aliases.txt` 中每行填写一条 `别名=来源键`。

## RC9 改动
- 合成配方、NPC 任务交付与奖励、商人买卖和对话目标按来源区分同号对象。
- 连接专服时，客户端按游戏为本次连接选定的工坊内容核对冲突表，额外订阅不再一并参与比对。保留双方一致性校验。

## 本版实测范围
Unturned 3.26.3.17，Steam 客户端连接同机原生 U3DS 局域网服，中国南方、中国资源包、Arid、Escalation。客户端保留了额外订阅。用真实聊天框输入 /give 51006，收到两条候选，未直接发放；分别领取后拆箱得到 4 瓶酒精、5 份卫生贴、5 盒肥皂和 5 卷卫生纸，白线轴仍在。再领取 51102 战术上衣，退出重连后穿戴和物资均保留。

只验证了一个客户端连接专服。多人同时在线、P2P、公网、任务交付和商人交易未在本轮专服复测。部分制作规划界面未覆盖；日志提示有地面物品同步补丁未匹配，本轮未核验多人间丢弃与拾取。视频开头为标注版本的单人对比，后半段为本版专服实录。

## English

UnboundID distinguishes Unturned Workshop items that share a numeric ID. RC9 adds source-aware crafting, NPC interactions and trading. Install the same build on the server and clients. We verified one Steam client on local U3DS (中国南方): source selection, crafting, equipment and reconnect. Concurrent clients, P2P, public servers, quests and trading were not tested in this session.

**Natural spawns work without commands.** For initial ground loot and respawns, UnboundID uses the map, spawn table and mod dependencies to resolve shared IDs when the source is identifiable. Sharing an ID does not add either item to a loot table. The 59878 example demonstrates manual spawning.

**Commands query an index, not the entire Workshop.** Once assets load, the plugin groups items by ID while retaining their sources and GUIDs. Each command checks the index and formats suggestions for the current request. An asset refresh marks the index stale. A query can trigger a rebuild if the index is missing or stale and loading has finished.

Back up saves, install BepInEx 5, then extract **UnboundID.zip** into the game folder. Enable cheats in single-player to use commands. Try `/give 59878`: if the ID is ambiguous, follow the suggested commands instead of guessing a source. Use `/id` for the local source list or `/id 59878` to inspect candidates. Source numbers vary by installation. Chat messages are in Chinese.

## Build

需要 .NET SDK、.NET Framework 4.7.2 引用程序集和本机已安装 BepInEx 的游戏。将示例路径替换为自己的游戏目录。Game and loader assemblies are referenced locally and are not redistributed.

```powershell
dotnet build src/UnboundID -c Release -p:UnturnedDir="D:/Steam/steamapps/common/Unturned"
```

输出 / Output: `src/UnboundID/bin/Release/UnboundID.dll`.

For binary comparison with RC9, append `-p:SourceRevisionId=cea6f6c2169cb91f698af07c65ad50a2f0051953` to restore the original build metadata. This is the private development baseline recorded in the DLL, not a public commit. The verification build used SDK 10.0.400-preview.0.26322.102 and the same local dependencies.

## License

[GPL-3.0-only](LICENSE) · GNU General Public License version 3 only. This independent plugin is not affiliated with the game developer.
