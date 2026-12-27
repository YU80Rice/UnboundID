# 更新日志

## [26.12.27-RC9](https://github.com/YU80Rice/UnboundID/releases/tag/26.12.27-RC9) · 正式版

### 改动

- 合成配方、NPC 任务交付与奖励、商人买卖和对话目标按来源区分同号对象。
- 连接专服时，客户端按游戏为本次连接选定的工坊内容核对冲突表，额外订阅不再一并参与比对。保留双方一致性校验。

### 专服实测

Unturned 3.26.3.17，Steam 客户端连接同机原生 U3DS 局域网服，中国南方、中国资源包、Arid、Escalation。客户端保留了额外订阅。用真实聊天框输入 `/give 51006`，收到两条候选，未直接发放；分别领取后拆箱得到 4 瓶酒精、5 份卫生贴、5 盒肥皂和 5 卷卫生纸，白线轴仍在。再领取 51102 战术上衣，退出重连后穿戴和物资均保留。

只验证了一个客户端连接专服。多人同时在线、P2P、公网、任务交付和商人交易未在本轮专服复测。部分制作规划界面未覆盖；日志提示有地面物品同步补丁未匹配，本轮未核验多人间丢弃与拾取。视频开头为标注版本的单人对比，后半段为本版专服实录。

### 构建记录

For binary comparison with RC9, append `-p:SourceRevisionId=cea6f6c2169cb91f698af07c65ad50a2f0051953` to restore the original build metadata. This is the private development baseline recorded in the DLL, not a public commit. The verification build used SDK 10.0.400-preview.0.26322.102 and the same local dependencies.

## [26.12.24-RC8](https://github.com/YU80Rice/UnboundID/releases/tag/26.12.24-RC8) · 单人预发布

- 按地图、生成表和依赖来源区分同号物品，支持自然刷新与补刷。
- `/give` 遇到重号时列出候选，支持按来源领取。`/id` 可查询来源与候选。
- 单人实测：在中国南方分别领取共用 59878 的上衣与 Arid 眼镜，两件物品可以共存，悬浮提示显示来源。该版未验证联机。
