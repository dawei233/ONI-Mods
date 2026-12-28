# dawei233 fork — 本地维护说明

本 fork 基于 [ChiYuKe/ONI-Mods](https://github.com/ChiYuKe/ONI-Mods) 的 `StorageNetwork`（1.2.7）源码，
保存我们自己维护的优化与自定义模组。上游更新时可以单独 cherry-pick 我们的提交。

## StorageNetwork 源码补丁

### 材料入网端口 / 出网端口 找不到空服务器、容量不足时卡住（2026-12-28）

- 现象：材料入网端口（以及液体/气体入网端口、出网端口、生产订单输出等所有走
  `NetworkStorageTransferService.TransferStoredItemsToNetwork / TransferStoredFluidsToNetwork`
  的搬运）只给一个物品选**一个**目标服务器；当首选服务器（规则是优先堆到已有同类物品的服务器）
  只剩下一点空间时，剩余整堆不会再去别的服务器，界面显示“无法存入 xx：没有匹配箱子或容量不足”，
  新造的空服务器一直闲置。
- 修复：
  - `TransferStoredItem` / `TransferStoredFluid` 改为可跨多个目标分批存入：当前目标装不下或
    `Storage.Store` 拒绝时，把该目标临时从候选里排除，重新选下一优服务器；物品全部放完或没有
    候选才返回 Blocked。
  - 选中目标后先校验其**原生** `RemainingCapacity()`；若内容索引的剩余容量是过期数据（例如旧服务器
    实际已满、索引仍显示有空间），会对该 Storage 调 `StorageNetworkContentIndexService.Invalidate`
    刷新索引并继续尝试下一个候选。
  - `StorageTargetSelector` 在索引剩余容量 ≤ 最小可搬运量时，回退到原生 `Storage.RemainingCapacity()`
    判定可用性与排序，避免新建成/清空的服务器因为索引快照未建立（容量记成 0）被当成“已满”过滤掉。
- 涉及文件：
  - `StorageNetwork/Services/Transfer/NetworkStorageTransferService.cs`
  - `StorageNetwork/Services/Filters/StorageTargetSelector.cs`
  - `StorageNetwork/Services/Filters/StorageTargetSelector.Filters.cs`

## 随仓库保存的自定义本地模组

- `SNRocketBridge/` — 火箭船舱/无核心星球接入主星储存网络的桥接补丁 + 跨星球库存同步 +
  资源统计识别服务器内液体/气体 + 建筑默认配置预设（默认蓝图）。
- `SNOutputPortSupply/` — 独立建筑「材料输出端口（人力）」：按需求自动拉料/退料、
  资源筛选清单、停靠星球供料等。

### 生产制造台材料请求：缺料时回退到可做的排队配方并退回闲置材料（2026-12-28）

- 现象：金属精炼器同时排了持续炼钢、持续炼铁时，一旦炼钢原料（如精炼碳）在储存网络中耗尽，
  `StorageNetworkMaterialRequester` 始终只尝试第一优先的炼钢，还会先拉一部分铁囤在进料栏里再去请求缺的精炼碳，
  然后一直报“缺少 精炼碳”，既不做排队的炼铁，也不把囤着的铁退回网络。
- 修复（仅普通制造台，订单生产中心逻辑不变）：
  - `StorageNetworkMaterialRequester.GetRecipeToRequest`：按“当前工作配方 → 下一配方 → 排队配方”的优先级，
    用 `IsRecipeSuppliable`（进料栏已有量 + 储存网络可用量 ≥ 单批原料需求）选第一条真的能开工的配方；
    炼钢缺碳时自动改选炼铁。
  - `Sim1000ms`：选中配方不满足可开工条件时直接报缺料并冷却，不再先拉其它原料导致半截囤料；
    配方切换或重新可供应时立即清掉请求冷却/唤醒门控。
  - `ReleaseBlockedRecipeMaterials`：每次选中可开工配方后，把进料栏里属于“排队中但当前凑不齐原料的其它配方”、
    且当前配方用不到的固体材料退回储存网络（跳过冷却液等液体/气体、保留 `keepAdditionalTag`、跳过被预留物品），
    退回量从 `RequestedKg` 扣除并 `SetQueueDirty`，让排气/排队的原版制造台立刻刷新可开工订单。
