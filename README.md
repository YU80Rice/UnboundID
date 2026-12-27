# UnboundID · 无界 ID

**在保留原版数字 ID 体系的前提下，解决 Unturned 创意工坊模组的物品重号问题。**

[下载最新版](https://github.com/YU80Rice/UnboundID/releases/latest) · [观看演示](https://github.com/YU80Rice/UnboundID/releases/download/26.12.27-RC9/UnboundID-RC9.mp4) · [更新日志与实测范围](CHANGELOG.md) · [English](#english) · [从源码构建](#build)

## 解决什么问题

同时订阅多张创意工坊地图或资源包时，不同模组很容易把同一个数字 ID 分配给完全不同的物品。例如，中国南方的上衣与 Arid 的眼镜都使用了 `59878`，医疗箱与白线轴则都使用了 `51006`。

Unturned 原版主要依赖数字编号识别物品，一旦发生重号，往往会出现一系列问题：

- 地图刷新出其他模组的同号物品；
- 合成或拆解时误扣另一模组的同号材料；
- 商人出售或任务交付的物品与界面显示不一致；
- 使用 `/give` 时无法指定真正想要的那一件。

## 如何解决

无界 ID 的思路并不复杂：**认物品时不再只看数字，而是结合物品来源与唯一标识（GUID）一并区分。** 插件不限定特定地图，也不需要玩家手动逐项配置编号，会根据游戏实际加载的资源自动识别冲突。

### 正常游玩时的处理

| 场景 | 处理方式 |
| --- | --- |
| 地面刷物资（含补刷） | 结合生成表、当前地图及其依赖的资源包，判断刷新点实际引用的物品。 |
| 背包、穿戴与提示 | 同号物品可以同时持有；鼠标悬停时，提示信息会标出物品来源与冲突状态。 |
| 合成与拆解 | 按配方来源识别材料与产物。例如同时携带医疗箱与白线轴（均为 `51006`）时，拆解医疗箱只会消耗箱子，不会误扣白线轴。 |
| NPC 任务与商人 | 按任务、对话与商店各自的来源识别交付物、奖励以及交易商品。 |

有两点边界提前说明：

- 地图本身可能引用其他资源包的资产，因此插件不会一律优先选择当前地图的物品，也不会因为发生重号就把所有候选都加入掉落表。
- 自动判断依赖模组自身提供的来源信息；如果现有信息不足以区分候选，插件无法保证选中作者原本预期的一件。

### 索引机制：不会每次输入指令都重新扫描

冲突列表并不是在每次输入指令时重新扫描整个创意工坊：

- **资源加载完成后**，插件按数字 ID 建立索引，并在同一个编号下保留各自的来源与 GUID。
- **输入指令时**，插件直接查询这份索引，再结合当前地图和指令中的数量参数生成提示（例如输入 `/give 59878/2`，建议指令也会保留 `/2`）。
- **资源刷新后**，旧索引会被标记为待更新；若下一次查询时索引尚未建立或已失效，且资源加载已完成，这次查询会触发重建。

## 如何使用

### 安装

1. 退出游戏并备份存档，先安装 BepInEx 5（地图与资源包仍需自行在创意工坊订阅）。
2. 前往 Releases 下载 **UnboundID.zip**（请勿下载 GitHub 自动生成的 Source code 压缩包），解压至 Unturned 根目录，确认仅保留一份 `BepInEx/plugins/UnboundID.dll`。
3. **单人游戏**：直接进入地图即可。正常刷物资无需开启作弊，使用 `/give` 时需要开启作弊。
4. **联机专服**：请在 U3DS 专服和所有客户端安装同一版本，并在专服配置地图及其依赖。联机环境需允许模组且未启用 BattlEye，指令仍受服务器权限限制。

### 手动领取与查询

不需要提前记忆来源编号。平时照常输入 `/give 59878` 即可：没有冲突时按原版方式发放；存在多个候选时，**本次不会直接发放物品**，而是在聊天栏列出物品、来源以及可直接复制的指令。

例如，同时看到中国南方的上衣和 Arid 的眼镜时，照抄对应条目下的指令即可领取指定物品。`@` 后的数字由当前游戏或服务器环境生成，并非固定的地图编号，以实时提示为准。

| 指令 | 说明 |
| --- | --- |
| `/give 59878` | 存在重号时列出来源与可复制指令，本次不发放 |
| `/give 59878@3` | 领取当前环境来源 3 的一件物品 |
| `/give 59878@4/2` | 领取当前环境来源 4 的两件物品 |
| `/id 59878` | 仅查看该编号的候选，不发放物品 |
| `/id` | 查看当前环境的来源编号表 |

- 提示中的 `★` 标记当前地图来源。
- 选择器也接受简称、完整工坊 ID 以及原版标记 `@0`；同一来源下仍有多个候选时，按提示使用形如 `@3.2` 的选择码。
- `BepInEx/UnboundID/source-numbers.dat` 由插件自动维护，请勿手动编辑。如需自定义简称，可在同目录新建 `source-aliases.txt`，每行填写一条 `别名=来源键`。

## English

UnboundID resolves numeric item ID collisions between Unturned Workshop mods while keeping the vanilla ID system intact.

**The problem.** When multiple Workshop maps or asset packs are loaded together, different mods often assign the same numeric ID to completely different items (for example, `59878` and `51006` colliding across maps and packs). Because Unturned relies primarily on the bare number, this leads to wrong loot spawns, crafting recipes consuming the wrong item, NPC vendors handing out something different from what the UI shows, and ambiguous `/give` commands.

**How it works.** Instead of looking at the numeric ID alone, UnboundID tracks each asset's source and GUID. It is not tied to specific maps and requires no manual ID configuration. Using asset sources and mod dependencies, it resolves natural loot spawns and respawns, crafting ingredients and outputs, quest items, dialogue targets, and vendor goods. Colliding items can coexist in inventory with their source shown in tooltips. Maps can reference assets from other packs, so the plugin does not blindly favor the current map or add colliding items to loot tables; when source metadata is genuinely ambiguous, the intended item cannot always be inferred.

Commands query an in-memory index built once assets finish loading, rather than rescanning the Workshop every time. Reloading assets marks the index stale, and a subsequent query after loading finishes can trigger a rebuild if needed.

**Usage.** Back up your saves, install BepInEx 5, and extract **UnboundID.zip** from Releases into your Unturned directory (ensuring only one `BepInEx/plugins/UnboundID.dll` exists). For dedicated servers, install the same version on U3DS and every client. See the [changelog](CHANGELOG.md) for tested setups and known limitations. In single-player, enable cheats to run commands: type `/give 59878` as usual, and follow the suggested command if the ID collides. Use `/id` for the local source table or `/id 59878` to inspect candidates. Source numbers depend on the local installation, and in-game chat messages are in Chinese.

## Build

构建需要 .NET SDK、.NET Framework 4.7.2 引用程序集，以及本机已安装 BepInEx 的 Unturned 目录。请将示例路径替换为自己的游戏目录。Game and loader assemblies are referenced locally and are not redistributed.

```powershell
dotnet build src/UnboundID -c Release -p:UnturnedDir="D:/Steam/steamapps/common/Unturned"
```

输出 / Output: `src/UnboundID/bin/Release/UnboundID.dll`.

## License

[GPL-3.0-only](LICENSE) · GNU General Public License version 3 only. This independent plugin is not affiliated with the game developer.
