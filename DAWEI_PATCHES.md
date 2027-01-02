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

### 人力端口：允许复制人从端口取料送入制造台（2026-12-30，SNOutputPortSupply v3.7.0）

- 现象：分子熔炉一直显示“无可执行的安排”、只囤了芦苇纤维 10kg，异构树液/深渊晶石怎么都不到进料栏；
  服装制造机、奶榨机等也一起卡住。存档显示人力端口里堆满了异构树液（8 个端口各 45~60kg，总量 431kg）、
  羽毛纤维、深渊晶石等，但复制人就是不往制造台送。
- 原因：原版制造台/精炼炉从储存处取原料用的也是 `StorageFetch` 任务，而
  `SNOutputPortSupply` 的 `FetchManager.IsFetchablePickup` 补丁把所有“从人力端口取走的 StorageFetch”一律禁掉了
  （原本只想防止端口物资被清扫/搬回服务器和箱子），结果也把送进制造台进料栏的路堵死了。
  此外 StorageNetwork 的材料请求器在配方有任一原料（异构树液）网络库存为 0 时不会拉料，
  而网络里的异构树液已被各人力端口按“无去重、各自拉满缺口”全部吸进端口，形成死锁。
- 修复：`IsFetchablePickupPostfix` 对 `StorageFetch` 放行“目的地是 `ComplexFabricator` 进料栏”的情形，
  其余（搬去服务器/入网端口/普通储物箱）仍照旧禁止。复制人重新可以从最近的人力端口取异构树液、
  羽毛纤维/芦苇纤维等送给分子熔炉，网络里的深渊晶石由材料请求器继续按需拉到进料栏。

### 人力端口缓存隔热（2026-12-30，SNOutputPortSupply v3.8.0）

- 现象：服务器/端口里缓存的冰等物品会和外部换热，冰在端口里升温融化、水流得到处都是。
- 原因：StorageNetwork 自带的服务器/端口都用 `Storage.StandardInsulatedStorage`（Disable 物品 SimTemperatureTransfer），
  但 `SNManualMaterialPort` 新建的 Storage 没有设置储藏修饰符（默认只有 Hide），缓存物体会随环境温度变化。
- 修复：人力端口默认修饰符改为 `{ Hide, Insulate }`（不加 Seal，保持复制人/机械臂可正常取货），
  并在 `OnSpawn` 对旧存档里端口内已有物品补调 `Storage.MakeItemTemperatureInsulated(item, true, false)`；
  物品被取走或退回网络时由 `Storage.Remove` 自动恢复换热。

### 固体入网端口受火箭控制台“内部建筑限制”/停用控制（2026-12-31）

- 现象：飞船里的固体入网端口被火箭控制台内部建筑限制（状态显示“许可：限制”）或逻辑停用时，
  端口不再把缓存送进网络，但小人仍不断往端口缓存送货，物品卡死在缓存里。
- 原因：`StorageNetworkSolidInputPortIngress.Sim1000ms` 在 `!operational.IsOperational` 时直接 return，
  停掉了传输逻辑，却没取消 `FilteredStorage` 创建的取货任务；而 `FilteredStorage.IsFunctional()` 只看
  Functional 标志，火箭限制设置的是 Requirement 标志（`rocketUsageAllowed`），所以取货任务仍然有效。
- 修复：进入不可用状态的那一刻 `CleanupFilteredStorage()` 撤销取货任务，并把端口缓存已有物品
  `TransferStoredItemsToNetwork` 退回储存网络；恢复可用时重建 `FilteredStorage` 并重新允许送货。

### 人力端口受建筑禁用/火箭使用限制控制（2026-12-31，SNOutputPortSupply v3.9.0）

- 现象：材料输出端口（人力）被禁用（禁用建筑）或被火箭控制台“内部建筑限制”后，仍继续从网络拉取材料，复制人也还能来取货。
- 原因：`SNManualMaterialPort.Sync` 只看了“向人工输出”开关与“允许人力操作”，没检查 `Operational.IsOperational`
  （建筑禁用=Functional 标志 building_enabled、火箭限制=Requirement 标志 rocketUsageAllowed，任意为 false 都让 IsOperational=false）。
- 修复：`operationalAllowed = operational == null || operational.IsOperational` 并入 `manualAllowed`；
  不可用时 `allowItemRemoval/allowUIItemRemoval=false`、`fetchCategory=Building`（复制人取不了），
  且 `active=false` 走 `UpdateDemandSupply(false)` 把端口缓存退回储存网络；每 tick 校正一次防止外部逻辑改动不同步。

### 冷库服务器永久保鲜（2026-12-31）

- 需求：冰箱服务器（小/中/大型冷库服务器）里的食物永久保鲜不腐烂。
- 修改：`StorageNetworkColdStorageCooling.StoredItemModifiers` 在 Hide 基础上加入 `Storage.StoredItemModifier.Preserve`
  （存储时给物品打 GameTags.Preserved，原版 Rottable 进入 Preserved 状态停止腐烂；取出时 Storage.Remove 会自动移除标签恢复腐烂计时）；
  `OnSpawn` 额外对已有内容物调用 `Storage.MakeItemPreserved(item, true, false)`，旧存档已有食物也立刻生效。
- 本地 mod_info 版本 1.2.8，DLL md5 21557220…，commit 待推 fork。

### 冷库服务器保鲜条件修正：仅目标温度 ≤ -20°C 时永久保鲜（2026-12-31，v1.2.9）

- 按用户要求，永久保鲜不再是无条件：`StorageNetworkColdStorageCooling.IsPermanentPreservationActive()` 判断 `TargetTemperature <= -20°C`（253.15K）。
- 仅当条件成立时对库存调用 `Storage.MakeItemPreserved(item, true, false)`；调高目标温度、或读档时温度高于阈值会移除 Preserved，恢复原版冷藏/冷冻腐烂规则；`TargetTemperature` setter 与 `OnStorageChanged` 都会即时刷新。
- DLL md5 以部署输出为准。

### 冷库服务器容量 ×10（2027-01-02，v1.2.10）

- 应需求把小型/中型/大型冷库服务器容量放大 10 倍：300→3000kg、600→6000kg、2000→20000kg（`StorageNetworkInfrastructureConfig.cs` 的 Small/Medium/LargeColdStorage spec）。
- 容量不随存档序列化，旧存档已有冷库服务器重进游戏后自动按新容量生效。

### 资源面板液体/气体数量双倍计数修复（2027-01-02，SNRocketBridge v1.2.1）

- 现象：资源面板显示氢气 384.1 吨，气体服务器里实际只有 192 吨（约 2 倍）。
- 原因：`WorldInventory.GetAmount(tag, includeRelatedWorlds=false)` 内部先调用 `GetTotalAmount`，
  我们对 `GetTotalAmount` 和 `GetAmount` 同时打了“补加服务器液体/气体质量”的后置补丁，
  `GetAmount` 路径把服务器流体加了两次；另外跨世界前缀在 `pickupables` 空时回退 `GetTotalAmount` 也会叠加。
- 修复：移除 `WorldInventory.GetAmount` 后置补丁（只保留 `GetTotalAmount` 补丁）；`GetAmountFromRelatedWorlds` 前缀
  改为每世界统计非 StoredPrivate 可拾取物后再调用 `GetNetworkFluidAmount(worldInventory, tag, false)` 补一次服务器流体。

### 资源面板隐藏库存补全覆盖所有物品种类（2027-01-02，SNRocketBridge v1.2.2）

- 进一步核对液体/气体/固体/食物：液体气体服务器内容物走隐藏补全；固体/冷库服务器默认 allowItemRemoval=true 由原版 WorldInventory 原生统计；
  但端口缓存（固体/液体/气体/粒子入出网端口 allowItemRemoval=false）、被禁用或仅自动化的材料输出端口（人力）、
  以及关闭“允许人力操作”的固体服务器，其中的物品会带 StoredPrivate 被原版跳过而漏统计。
- 改为通用逻辑：扫描 StorageNetwork 场景注册的全部 Storage + 人力端口 PortStorages，
  只对带 `GameTags.StoredPrivate` 的物品按 `Pickupable.TotalAmount` 汇总到 `PrefabTag`、`KPrefabID.Tags` 全部标签、
  `Element.tag`、`Element.materialCategory` 键下；GetTotalAmount 补丁按 tag 直接查该表。非隐藏物品不重复加。

### 资源面板液体/气体翻倍根因修正：标签去重（2027-01-02，SNRocketBridge v1.2.3）

- 现象：v1.2.2 后氢气 387 吨 ≈ 2×193.67 吨（存档实际值 193.67 吨，其中气体服务器 192.57 吨）。
- 根因：隐藏物品补全时对同一物品分别按 `PrefabTag`、`KPrefabID.Tags`、`Element.tag`、`materialCategory` 调用 AddTaggedAmount，
  而 Hydrogen 的 PrefabTag 与 Element.tag 同名、KPrefabID.Tags 也含同名标签，导致同一个 Tag 键被累加 2 次。
- 修复：每件隐藏物品先用 HashSet<Tag> 合并全部标签去重，再每个标签只加一次数量。

### 飞寻机等活体实体被存进服务器/端口缓存后拿不出来（2027-01-02，v1.2.11）

- 现象：飞寻机（FetchDrone / FixWing 的 PersonalFixWing 等 8 个机型）没电后带 `NoElectroBank` 标签，
  复制人可以把它抱起来，结果被搬进了固体服务器或材料入网端口缓存；而服务器/端口的筛选界面里
  **根本没有飞寻机条目**（它不属于任何 `storageFilters` 分类），进去之后既选不中也取不出来，
  只能靠管理界面的「手动丢弃」救回来。
- 原因：StorageNetwork 对服务器存储会绕过用户的 `TreeFilterable` 筛选（`StorageNetworkFilterBypass`），
  只按 `storage.storageFilters` + `StorageNetworkCategoryMatcher` 判定；飞寻机的元素是 `SimHashes.Creature`，
  又是 Pickupable + Movable，于是存在被搬运/转运进网络容器的路径。同时
  `StorageNetworkSolidServerManualOperation` 的 `FilteredStorage` forbiddenTags 为 null、
  材料入网端口的 forbiddenTags 也不含机器人标签，复制人送货任务不会排除它们。
- 修复：新增 `StorageNetworkEntityGuard`，统一识别活体实体
  （`GameTags.Robot` / `DupeBrain` / `CreatureBrain` / `Creature` / `BaseMinion` / `BagableCreature` /
  `SwimmingCreature` 标签，或带 `MinionIdentity` 组件），并在所有入库入口拦截：
  - `StorageTargetSelector` 的 4 个 `IsUsableOutputTarget*` 与 `CanManuallyStoreItem`（面板拖放）直接拒绝；
  - `StorageNetworkFilterChangeTransferService.IsAcceptingServer` 拒绝把实体转移到别的服务器；
  - 固体服务器与材料入网端口的 `FilteredStorage` forbiddenTags 加上实体标签，复制人/机械臂不再送货；
  - `Storage.Store` 后置补丁兜底：实体一旦被存进任何储存网络容器（服务器、端口缓存、已接入的普通储存），
    立刻 `Drop` 回世界。**不在 Store 上直接拒绝**，因为 `Storage.Transfer` 会先从源移除再 `Store`，拒绝会丢物品；
  - 新增 `StorageNetworkEntitySweeper`（ISim4000ms，随 Game 启动）定期清理读档残留的实体。
- 蛋不受影响：`EggConfig` 只加 `GameTags.Egg` / `IncubatableEgg` / `PedestalDisplayable`，不带上述任何标签。
- 涉及文件：
  - `StorageNetwork/Services/Filters/StorageNetworkEntityGuard.cs`（新增）
  - `StorageNetwork/Services/Filters/StorageTargetSelector.Filters.cs`
  - `StorageNetwork/Services/Transfer/StorageNetworkFilterChangeTransferService.cs`
  - `StorageNetwork/Buildings/Infrastructure/Components/StorageNetworkSolidServerManualOperation.cs`
  - `StorageNetwork/Buildings/Ports/SolidInput/Components/StorageNetworkSolidInputPortIngress.cs`
  - `StorageNetwork/Patches/Game/StorageNetworkEntityGuardPatch.cs`（新增）
  - `StorageNetwork/Components/StorageNetworkEntitySweeper.cs`（新增）
  - `StorageNetwork/Patches/Game/LifecyclePatch.cs`、`StorageNetwork/Core/StorageNetworkLifecycle.cs`
