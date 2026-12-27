# UnboundID · 无界 ID

**让使用相同物品 ID 的 Unturned 创意工坊模组一起工作。** 多张地图或多个资源包可能把同一个数字分给完全不同的物品。无界 ID 会结合物品来源区分它们，减少地图刷错物品、合成扣错材料、商人卖出的物品与界面显示不符等问题。

[下载最新版](https://github.com/YU80Rice/UnboundID/releases/latest) · [观看演示](https://github.com/YU80Rice/UnboundID/releases/download/26.12.27-RC9/UnboundID-RC9.mp4) · [更新日志与实测范围](CHANGELOG.md) · [English](#english) · [从源码构建](#build)

## 正常游玩时，插件会做什么？

**不限定地图，也不需要输入指令。** 插件根据游戏实际加载的资源判断冲突，无需为某张地图单独配置编号。

| 场景 | 如何区分同号物品 |
| --- | --- |
| 地面物品首次生成和补刷 | 根据生成表、当前地图及其依赖的资源包，判断刷新点引用的是哪件物品。 |
| 背包与装备 | 同号物品可以同时持有。悬停查看物品提示，确认来源和冲突信息。 |
| 合成与拆解 | 按配方识别材料和产物，避免把另一模组的同号物品当成材料扣掉。 |
| NPC 任务与商人交易 | 按任务或商店引用的来源识别交付物、奖励和买卖的商品。 |

**举个例子：** 医疗箱和白线轴的物品 ID 都是 `51006`。如果背包里各有一个，拆解医疗箱时应该只消耗箱子，白线轴还留在原位。

地图可以引用其他资源包的物品，所以插件不会一律优先选当前地图的物品，也不会把所有同号物品都塞进掉落表。自动判断依赖模组提供的来源信息；如果这些信息不足以区分候选，就不能保证选中作者原本想用的那件。

## 安装

1. 退出游戏并备份存档，安装 BepInEx 5。地图和资源包仍需自行订阅。
2. 下载 **UnboundID.zip**，解压到 Unturned 根目录。确认只有一份 `BepInEx/plugins/UnboundID.dll`。
3. 单人游戏直接进入地图即可。自然刷新不需要开启作弊；使用 `/give` 则需要。
4. 联机时，在 U3DS 专服和每个客户端安装同一版本，并在专服配置地图及依赖。请使用允许模组且未启用 BattlEye 的环境。联机指令受服务器权限限制。

## 手动领取：不用记来源编号

先照常输入 `/give 59878`。没有冲突时按原版方式发放；如果有多个候选，聊天栏会列出物品、来源和可以直接照抄的指令，**这一次不发放物品**。

例如，如果聊天栏列出中国南方的上衣和 Arid 的眼镜，照抄眼镜下面那条指令就能领取眼镜。`@` 后面的数字以当前游戏或服务器的提示为准，不是固定的地图编号。

### 指令速查

| 输入 | 作用 |
| --- | --- |
| `/give 59878` | 有多个候选时列出来源和可照抄的指令 |
| `/give 59878@3` | 领取当前环境来源 3 的一件物品 |
| `/give 59878@4/2` | 领取当前环境来源 4 的两件物品 |
| `/id 59878` | 只看候选，不发放 |
| `/id` | 查看当前环境来源编号表 |

★ 表示当前地图来源。

来源选择器也接受简称、完整工坊 ID 和原版标记 `@0`。同一来源还有多个候选时，按提示使用形如 `@3.2` 的选择码。
来源表 `BepInEx/UnboundID/source-numbers.dat` 由插件维护，请勿手改。自定义简称可在同目录的 `source-aliases.txt` 中每行填写一条 `别名=来源键`。

## 冲突列表是每次输指令才检测的吗？

**不是每次重扫。游戏加载资源后建索引，输入指令时查索引、生成提示。**

- **加载资源时**，插件把物品按编号归类，保留各自的来源和唯一标识（GUID）。同一个编号下可以有多条记录。
- **输入指令时**，插件先检查索引是否可用。索引有效就直接查这个编号，再根据当前地图和指令中的数量生成提示。例如，输入 `/give 59878/2`，推荐指令也会保留 `/2`。
- **资源刷新后**，旧索引会被标记为需要更新。如果指令到来时索引还没建好或已失效，资源加载完成后，这次查询也可以触发重建。

## English

UnboundID distinguishes Unturned Workshop items that share a numeric ID. It is not tied to specific maps. It uses asset sources and dependencies to resolve natural loot, crafting ingredients and outputs, quest items and vendor goods. If the source is ambiguous, the intended item cannot always be inferred.

Back up saves and extract **UnboundID.zip** into your BepInEx 5 game folder. For dedicated servers, install the same version on U3DS and all clients. See the [changelog](CHANGELOG.md) for tested configurations and limitations.

**Commands query an index, not the entire Workshop.** Once assets load, the plugin groups items by ID while retaining their sources and GUIDs. Each command checks the index and formats suggestions for the current request. An asset refresh marks the index stale. A query can trigger a rebuild if the index is missing or stale and loading has finished.

Enable cheats in single-player to use commands. Try `/give 59878`: if the ID is ambiguous, follow the suggested commands instead of guessing a source. Use `/id` for the local source list or `/id 59878` to inspect candidates. Source numbers vary by installation. Chat messages are in Chinese.

## Build

需要 .NET SDK、.NET Framework 4.7.2 引用程序集和本机已安装 BepInEx 的游戏。将示例路径替换为自己的游戏目录。Game and loader assemblies are referenced locally and are not redistributed.

```powershell
dotnet build src/UnboundID -c Release -p:UnturnedDir="D:/Steam/steamapps/common/Unturned"
```

输出 / Output: `src/UnboundID/bin/Release/UnboundID.dll`.

## License

[GPL-3.0-only](LICENSE) · GNU General Public License version 3 only. This independent plugin is not affiliated with the game developer.
