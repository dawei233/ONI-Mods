using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using KMod;
using KSerialization;
using TUNING;
using UnityEngine;

namespace SNOutputPortSupply
{
    /// <summary>
    /// StorageNetwork 补丁 v3：
    ///   1) 新增独立建筑「材料输出端口（人力）」SNManualMaterialPort：无轨道模块；
    ///      - 自带「向人工输出」开关（默认关）和原版「允许人力操作」复选框；
    ///      - 两者都开启后：按当前世界的待满足材料需求（WorldContainer.materialNeeds）从储存网络
    ///        只拉缺少的材料进端口缓冲，复制人自己来取（无需手动筛选资源）；
    ///      - 开关关闭或未勾选人力操作时不会缓存/不让取，不会无故填满。
    ///   2) 原版「材料出网端口（固体输出端口）」完全恢复 StorageNetwork 原本行为（不再自动缓存/不放权）；
    ///      为兼容旧存档：旧存档里残留的补丁组件在运行时自动清理掉。
    /// </summary>
    public class ModEntry : UserMod2
    {
        private static MethodInfo transferAnySolidMethod;
        private static MethodInfo returnItemToNetworkMethod;
        private static PropertyInfo movedKgProp;
        private static FieldInfo movedKgField;
        private static bool installed;

        public const string NewPortId = "SNManualMaterialPort";

        // 人力端口内缓存物品的储藏修饰符：隐藏 + 隔热（不参与外部换热，冰/食物等不会在端口里升温融化）。
        // 只加 Hide/Insulate，不加 Seal，保持复制人/自动机械臂能照常取货。
        internal static readonly List<Storage.StoredItemModifier> PortStorageModifiers = new List<Storage.StoredItemModifier>
        {
            Storage.StoredItemModifier.Hide,
            Storage.StoredItemModifier.Insulate
        };

        public override void OnLoad(Harmony harmony)
        {
            base.OnLoad(harmony);
            try { Install(harmony); }
            catch (Exception e) { Debug.LogWarning("[SNOutputPortSupply] install failed: " + e); }
        }

        private static void Install(Harmony harmony)
        {
            if (installed) return;

            Type egressType = FindTypeBySimpleName("StorageNetworkSolidOutputPortEgress");
            Type portConfigBaseType = FindTypeBySimpleName("StorageNetworkPortBuildingBase");

            if (egressType != null && portConfigBaseType != null)
            {
                Type portSpecType = FindTypeBySimpleName("StorageNetworkPortSpec");
                MethodInfo configureRuntime = portSpecType != null
                    ? AccessTools.Method(portConfigBaseType, "ConfigureRuntime", new[] { typeof(GameObject), typeof(Storage), portSpecType })
                    : null;
                if (configureRuntime != null)
                {
                    harmony.Patch(configureRuntime, postfix: new HarmonyMethod(typeof(ModEntry).GetMethod(nameof(ConfigureRuntimePostfix), BindingFlags.Static | BindingFlags.NonPublic)));
                }
            }
            else
            {
                Debug.LogWarning("[SNOutputPortSupply] StorageNetwork types not found; legacy prefab compat hook skipped.");
            }

            // 禁止复制人把人力端口里的材料当成“清扫/储存”来源（StorageFetch）搬去固体服务器、入网端口或普通储物箱
            try
            {
                MethodInfo isFetchable = AccessTools.Method(typeof(FetchManager), "IsFetchablePickup",
                    new[] { typeof(Pickupable), typeof(FetchChore), typeof(Storage) });
                if (isFetchable == null)
                {
                    foreach (MethodInfo m in typeof(FetchManager).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
                    {
                        if (m.Name == "IsFetchablePickup" && m.GetParameters().Length == 3) { isFetchable = m; break; }
                    }
                }
                if (isFetchable != null)
                {
                    harmony.Patch(isFetchable, postfix: new HarmonyMethod(typeof(ModEntry).GetMethod(nameof(IsFetchablePickupPostfix), BindingFlags.Static | BindingFlags.NonPublic)));
                }
                else
                {
                    Debug.LogWarning("[SNOutputPortSupply] FetchManager.IsFetchablePickup not found; storage-fetch filter skipped.");
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SNOutputPortSupply] IsFetchablePickup patch failed: " + e);
            }

            // 把新建筑加入建造菜单（固定在 StorageNetwork 子分类下）
            MethodInfo loadGenerated = AccessTools.Method(typeof(GeneratedBuildings), "LoadGeneratedBuildings");
            if (loadGenerated != null)
            {
                harmony.Patch(loadGenerated, prefix: new HarmonyMethod(typeof(ModEntry).GetMethod(nameof(GeneratedBuildingsPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
            }

            installed = true;
            Debug.Log("[SNOutputPortSupply] installed (v3.9.0): dedicated duplicant output port serves both its own world and the planet its rocket is landed on; each port pulls the full demand so duplicants can pick from the nearest one; StorageFetch from the port into ComplexFabricator ingredient storage is allowed.");
        }

        /// <summary>端口可输出的固体资源分类（覆盖 Storage Locker 标准分类 + 食物/烹饪原料，供筛选清单使用）。</summary>
        internal static List<Tag> BuildSolidFilters()
        {
            HashSet<Tag> set = new HashSet<Tag>();
            foreach (Tag t in STORAGEFILTERS.NOT_EDIBLE_SOLIDS) set.Add(t);
            set.Add(GameTags.Medicine);
            set.Add(GameTags.Edible);
            set.Add(GameTags.CookingIngredient);
            return new List<Tag>(set);
        }

        // 人力端口里的材料只用于“供料类”取货任务（建造/施肥/烹饪等）；禁止被 StorageFetch（清扫/储存进服务器、入网端口、箱子）拿走。
        // 但制造台/精炼炉等建筑从端口取原料用的也是 StorageFetch，必须放行，否则小人会无视端口里的原料（分子熔炉缺异构树液、服装制造机缺旧气压服等）。
        private static void IsFetchablePickupPostfix(Pickupable pickup, FetchChore chore, Storage destination, ref bool __result)
        {
            if (!__result || pickup == null || chore == null) return;
            Storage source = pickup.storage;
            if (source == null || !SNManualMaterialPort.IsPortStorage(source)) return;
            Db db = Db.Get();
            if (db != null && db.ChoreTypes != null && chore.choreType == db.ChoreTypes.StorageFetch)
            {
                // 目的地是制造台（ComplexFabricator，含分子熔炉/金属精炼器/烹饪台/服装制造机等）的进料栏时放行
                if (destination != null && destination.gameObject != null &&
                    destination.gameObject.GetComponent<ComplexFabricator>() != null)
                {
                    return;
                }
                __result = false;
            }
        }

        private static void GeneratedBuildingsPrefix()
        {
            try
            {
                Strings.Add("STRINGS.BUILDINGS.PREFABS." + NewPortId.ToUpper() + ".NAME", "材料输出端口（人力）");
                Strings.Add("STRINGS.BUILDINGS.PREFABS." + NewPortId.ToUpper() + ".DESC", "从储存网络按复制人的材料需求自动调取物资的专用端口，不带轨道输出。");
                Strings.Add("STRINGS.BUILDINGS.PREFABS." + NewPortId.ToUpper() + ".EFFECT", "开启「向人工输出」并勾选「允许人力操作」后，端口会按当前世界缺少的建造/供料材料一次性从储存网络拉取（不设容量上限、不限速），复制人可像用普通储物箱一样直接取走；需求取消或减少时，多余材料会自动退回储存网络。");
                ModUtil.AddBuildingToPlanScreen("Base", NewPortId, "StorageNetwork");
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SNOutputPortSupply] plan screen registration failed: " + e);
            }
        }

        private static Type FindTypeBySimpleName(string simpleName)
        {
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types; }
                catch { continue; }
                if (types == null) continue;
                foreach (Type t in types)
                {
                    if (t != null && t.Name == simpleName) return t;
                }
            }
            return null;
        }

        // 兼容旧存档：原版固体输出端口预制体曾被打过补丁（Automitable + 旧组件）。保留组件占位，
        // 运行时由旧组件自己识别并清理，避免旧档缺少组件类型。
        private static void ConfigureRuntimePostfix(object[] __args)
        {
            try
            {
                if (__args == null || __args.Length < 3) return;
                GameObject go = __args[0] as GameObject;
                object spec = __args[2];
                if (go == null || spec == null) return;

                PropertyInfo kindProp = spec.GetType().GetProperty("Kind");
                object kind = kindProp != null ? kindProp.GetValue(spec, null) : null;
                if (kind == null || kind.ToString() != "SolidOutput") return;

                // 保留旧组件/组件占位（旧存档序列化数据里有它们），运行时由旧组件自毁并清掉 Automatable，
                // 原版端口行为完全恢复。
                if (go.GetComponent<Automatable>() == null) go.AddOrGet<Automatable>();
                if (go.GetComponent<SNOutputPortManualOperation>() == null) go.AddOrGet<SNOutputPortManualOperation>();
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SNOutputPortSupply] ConfigureRuntimePostfix failed: " + e);
            }
        }

        private static void ResolveApi()
        {
            if (transferAnySolidMethod != null && returnItemToNetworkMethod != null) return;
            try
            {
                Type svc = FindTypeBySimpleName("NetworkStorageTransferService");
                if (svc == null) return;
                foreach (MethodInfo m in svc.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                {
                    if (m.Name == "TransferAnySolidFromNetworkToStorage" && m.GetParameters().Length == 6)
                    {
                        transferAnySolidMethod = m;
                        break;
                    }
                }
                foreach (MethodInfo m in svc.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                {
                    if (m.Name == "TransferStoredItemToNetwork" && m.GetParameters().Length == 6)
                    {
                        returnItemToNetworkMethod = m;
                        break;
                    }
                }
                MethodInfo anyMoved = transferAnySolidMethod ?? returnItemToNetworkMethod;
                if (anyMoved != null)
                {
                    Type rt = anyMoved.ReturnType;
                    movedKgProp = rt.GetProperty("MovedKg", BindingFlags.Public | BindingFlags.Instance);
                    if (movedKgProp == null)
                    {
                        movedKgField = rt.GetField("MovedKg", BindingFlags.Public | BindingFlags.Instance);
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SNOutputPortSupply] ResolveApi failed: " + e);
            }
        }

        internal static float PullFromNetwork(Storage destination, float amount, Tag tag)
        {
            if (destination == null || amount <= 0f) return 0f;
            ResolveApi();
            if (transferAnySolidMethod == null) return 0f;
            try
            {
                object result = transferAnySolidMethod.Invoke(null, new object[]
                {
                    destination, amount, null, null, new[] { tag }, null
                });
                if (result == null) return 0f;
                if (movedKgProp != null) return Convert.ToSingle(movedKgProp.GetValue(result));
                if (movedKgField != null) return Convert.ToSingle(movedKgField.GetValue(result));
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SNOutputPortSupply] PullFromNetwork failed: " + e);
            }
            return 0f;
        }

        internal static float ReturnItemToNetwork(Storage source, GameObject item)
        {
            if (source == null || item == null) return 0f;
            ResolveApi();
            if (returnItemToNetworkMethod == null) return 0f;
            try
            {
                object result = returnItemToNetworkMethod.Invoke(null, new object[]
                {
                    source, item, null, null, false, null
                });
                if (result == null) return 0f;
                if (movedKgProp != null) return Convert.ToSingle(movedKgProp.GetValue(result));
                if (movedKgField != null) return Convert.ToSingle(movedKgField.GetValue(result));
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SNOutputPortSupply] ReturnItemToNetwork failed: " + e);
            }
            return 0f;
        }
    }

    /// <summary>
    /// 旧版补丁组件（v1/v2 注入到原版固体输出端口上的）。现在只负责自毁并把原版端口恢复干净：
    /// 解绑 storage.automatable、销毁误加的 Automatable、销毁自己。
    /// </summary>
    public sealed class SNOutputPortManualOperation : KMonoBehaviour
    {
        protected override void OnSpawn()
        {
            base.OnSpawn();
            try
            {
                // 只有原版固体输出端口（同一物体上有 StorageNetworkSolidOutputPortEgress）才清理
                bool isLegacyOutputPort = false;
                foreach (Component c in GetComponents<Component>())
                {
                    if (c != null && c.GetType().Name == "StorageNetworkSolidOutputPortEgress") { isLegacyOutputPort = true; break; }
                }

                Storage storage = GetComponent<Storage>();
                Automatable automatable = GetComponent<Automatable>();

                if (isLegacyOutputPort)
                {
                    if (storage != null)
                    {
                        storage.automatable = null;
                        storage.allowItemRemoval = false;
                        storage.allowUIItemRemoval = false;
                        storage.fetchCategory = Storage.FetchCategory.Building;
                        if (storage.items != null)
                        {
                            foreach (GameObject item in storage.items)
                            {
                                if (item == null) continue;
                                Pickupable p = item.GetComponent<Pickupable>();
                                if (p != null) p.OnStore(storage);
                            }
                        }
                    }
                    if (automatable != null)
                    {
                        Destroy(automatable);
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SNOutputPortSupply] legacy cleanup failed: " + e);
            }
            Destroy(this);
        }
    }

    /// <summary>
    /// 新建筑「材料输出端口（人力）」的核心组件。
    /// </summary>
    [SerializationConfig(MemberSerialization.OptIn)]
    public sealed class SNManualMaterialPort : KMonoBehaviour, ISim1000ms, ISidescreenButtonControl
    {
        [Serialize]
        public bool OutputRequestEnabled = false;

        [Serialize]
        public float RequestRateKgPerSecond = 50f;   // 保留字段兼容旧存档；现在一次拉满全部缺口

        // 资源配置清单（TreeFilterable.AcceptedTags）是否已做过“默认全勾选”初始化；旧存档没有该字段时为 false。
        [Serialize]
        public bool ResourceFilterInitialized = false;

        // 玩家在筛选清单里手动取消勾选的资源标签名（用于判断“新发现的资源默认仍勾选”，保持默认全选语义）。
        [Serialize]
        public List<string> DisabledResourceTags = new List<string>();

        private const float EffectiveCapacityKg = 1000000000f;

        private Storage storage;
        private Automatable automatable;
        private Operational operational;
        private TreeFilterable treeFilterable;
        private bool eventsHooked;
        private bool synced;
        private bool lastManualAllowed;
        private float lastSupplyLogTime;
        internal static readonly HashSet<Storage> PortStorages = new HashSet<Storage>();
        private static readonly List<int> demandWorldIds = new List<int>(4);

        internal static bool IsPortStorage(Storage s) => s != null && PortStorages.Contains(s);

        private static readonly List<KeyValuePair<Tag, float>> needSnapshot = new List<KeyValuePair<Tag, float>>(32);
        private readonly List<GameObject> itemSnapshot = new List<GameObject>(32);
        private static readonly Dictionary<Tag, float> demandMap = new Dictionary<Tag, float>();
        private static readonly Dictionary<Tag, float> choreDemandMap = new Dictionary<Tag, float>();

        private static readonly EventSystem.IntraObjectHandler<SNManualMaterialPort> OnCopySettingsDelegate =
            new EventSystem.IntraObjectHandler<SNManualMaterialPort>((component, data) => component.OnCopySettings(data));

        protected override void OnSpawn()
        {
            base.OnSpawn();
            storage = GetComponent<Storage>();
            automatable = GetComponent<Automatable>();
            operational = GetComponent<Operational>();
            if (storage != null)
            {
                storage.capacityKg = EffectiveCapacityKg;   // 旧存档里已建的端口也一起放大容量
                storage.showCapacityStatusItem = false;
                storage.showCapacityAsMainStatus = false;
                // 旧存档里已建的端口：把储存过滤分类补全为“全部固体资源”（含食物/烹饪原料），筛选清单才能列出它们
                storage.storageFilters = ModEntry.BuildSolidFilters();
                // 端口内缓存物品与外部隔热（同 StorageNetwork 服务器/端口）：不随环境温度升温融化
                storage.SetDefaultStoredItemModifiers(ModEntry.PortStorageModifiers);
                ApplyInsulationToStoredItems();
            }
            SetupTreeFilter();
            HookResourceEvents();
            if (storage != null && automatable != null)
            {
                storage.automatable = automatable;
            }
            if (storage != null) PortStorages.Add(storage);
            Subscribe((int)GameHashes.CopySettings, OnCopySettingsDelegate);
            Sync(force: true, allowPull: false);
        }

        /// <summary>把端口里已有的物品（旧存档里已缓存的）补上隔热：禁用其 SimTemperatureTransfer，取出时 Storage.Remove 会自动恢复。</summary>
        private void ApplyInsulationToStoredItems()
        {
            if (storage == null || storage.items == null) return;
            for (int i = 0; i < storage.items.Count; i++)
            {
                GameObject item = storage.items[i];
                if (item != null) Storage.MakeItemTemperatureInsulated(item, true, false);
            }
        }

        protected override void OnCleanUp()
        {
            if (eventsHooked)
            {
                eventsHooked = false;
                DiscoveredResources dr = DiscoveredResources.Instance;
                if (dr != null) dr.OnDiscover -= OnResourceDiscovered;
                if (treeFilterable != null) treeFilterable.OnFilterChanged = null;
            }
            if (storage != null) PortStorages.Remove(storage);
            base.OnCleanUp();
        }

        private void HookResourceEvents()
        {
            if (eventsHooked) return;
            eventsHooked = true;
            if (treeFilterable != null)
            {
                treeFilterable.OnFilterChanged = OnTreeFilterChanged;
            }
            DiscoveredResources dr = DiscoveredResources.Instance;
            if (dr != null)
            {
                dr.OnDiscover -= OnResourceDiscovered;
                dr.OnDiscover += OnResourceDiscovered;
            }
        }

        private void OnCopySettings(object data)
        {
            GameObject sourceObject = data as GameObject;
            SNManualMaterialPort source = sourceObject != null ? sourceObject.GetComponent<SNManualMaterialPort>() : null;
            if (source == null || source == this) return;
            OutputRequestEnabled = source.OutputRequestEnabled;
            RequestRateKgPerSecond = source.RequestRateKgPerSecond;
            Sync(force: true, allowPull: false);
        }

        public void Sim1000ms(float dt)
        {
            EnsureResourceFilterInitialized();
            Sync(force: false, allowPull: true);
        }

        // 资源配置清单（原版 TreeFilterable 储存筛选界面）：
        //   - 默认把所有已发现的固体资源都勾选（包括食物/种子/材料），后续新发现的资源由 TreeFilterable 自动加入；
        //   - 玩家在侧屏“筛选/资源”清单里取消勾选的资源，端口不拉取，端口内已有的会在下一秒退回储存网络。
        private void SetupTreeFilter()
        {
            if (treeFilterable == null) treeFilterable = GetComponent<TreeFilterable>();
            if (treeFilterable == null) return;
            treeFilterable.dropIncorrectOnFilterChange = false;   // 取消勾选时不要直接丢到地上，交给端口退回储存网络
            treeFilterable.tintOnNoFiltersSet = false;            // 全部取消时不改建筑颜色
            treeFilterable.shouldShowNoDiscoveredTags = false;    // 不额外挂“没有已发现资源”的状态项
            treeFilterable.autoSelectStoredOnLoad = false;        // 不把已存在端口里的资源重新加回勾选
            treeFilterable.copySettingsEnabled = true;
        }

        private HashSet<Tag> CollectDiscoveredUniverse()
        {
            HashSet<Tag> all = new HashSet<Tag>();
            DiscoveredResources dr = DiscoveredResources.Instance;
            if (dr == null || storage == null || storage.storageFilters == null) return all;
            List<Tag> filters = storage.storageFilters;
            for (int i = 0; i < filters.Count; i++)
            {
                Tag category = filters[i];
                if (!dr.IsDiscovered(category)) continue;
                HashSet<Tag> discovered = dr.GetDiscoveredResourcesFromTag(category);
                if (discovered != null) all.UnionWith(discovered);
            }
            return all;
        }

        private void EnsureResourceFilterInitialized()
        {
            SetupTreeFilter();
            if (treeFilterable == null || ResourceFilterInitialized) return;
            ResourceFilterInitialized = true;
            try
            {
                HookResourceEvents();
                HashSet<Tag> all = CollectDiscoveredUniverse();
                treeFilterable.UpdateFilters(all);
                Debug.Log("[SNOutputPortSupply] resource filter initialized (default all checked): " + all.Count + " resources on " + name);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SNOutputPortSupply] resource filter init failed: " + e);
            }
        }

        // 筛选清单变化（玩家勾选/取消勾选）：记录被取消勾选的资源，用于“新发现资源默认仍勾选”的判定。
        private void OnTreeFilterChanged(HashSet<Tag> accepted)
        {
            if (!ResourceFilterInitialized) return;
            try
            {
                HashSet<Tag> universe = CollectDiscoveredUniverse();
                DisabledResourceTags.Clear();
                foreach (Tag t in universe)
                {
                    if (accepted == null || !accepted.Contains(t)) DisabledResourceTags.Add(t.ToString());
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SNOutputPortSupply] resource filter sync failed: " + e);
            }
        }

        // 新发现资源：默认勾选（除非玩家之前手动取消过它；TreeFilterable 自带逻辑在已有取消项时不会自动勾选新资源）。
        private void OnResourceDiscovered(Tag category, Tag tag)
        {
            if (!ResourceFilterInitialized || treeFilterable == null || tag == Tag.Invalid) return;
            if (DisabledResourceTags.Contains(tag.ToString())) return;
            try
            {
                if (storage == null || storage.storageFilters == null || !storage.storageFilters.Contains(category)) return;
                if (!treeFilterable.AcceptedTags.Contains(tag)) treeFilterable.AddTagToFilter(tag);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SNOutputPortSupply] auto-check new resource failed: " + e);
            }
        }

        /// <summary>该标签是否出现在筛选清单里（已发现、且属于端口可输出的固体分类）。</summary>
        private bool IsTagListedInFilters(Tag tag)
        {
            if (tag == Tag.Invalid) return false;
            DiscoveredResources dr = DiscoveredResources.Instance;
            if (dr == null || storage == null || storage.storageFilters == null) return false;
            List<Tag> filters = storage.storageFilters;
            for (int i = 0; i < filters.Count; i++)
            {
                Tag category = filters[i];
                if (category == tag && dr.IsDiscovered(category)) return true;
                HashSet<Tag> discovered = dr.GetDiscoveredResourcesFromTag(category);
                if (discovered != null && discovered.Contains(tag)) return true;
            }
            return false;
        }

        /// <summary>需求标签是否允许输出：清单里出现但被取消勾选 → false；勾选或未出现在清单（未发现/无分类）→ true。</summary>
        private bool IsResourceAllowed(Tag tag)
        {
            if (tag == Tag.Invalid) return true;
            if (treeFilterable == null) treeFilterable = GetComponent<TreeFilterable>();
            if (treeFilterable == null) return true;
            HashSet<Tag> accepted = treeFilterable.AcceptedTags;
            if (accepted == null) return true;
            if (accepted.Contains(tag)) return true;
            // 若传入的本身就是分类标签：该分类下只要还有任一资源被勾选就允许
            if (storage != null && storage.storageFilters != null && storage.storageFilters.Contains(tag))
            {
                DiscoveredResources dr = DiscoveredResources.Instance;
                HashSet<Tag> discovered = dr != null ? dr.GetDiscoveredResourcesFromTag(tag) : null;
                if (discovered != null)
                {
                    foreach (Tag resource in discovered)
                    {
                        if (accepted.Contains(resource)) return true;
                    }
                    return false;
                }
            }
            return !IsTagListedInFilters(tag);
        }

        /// <summary>物品是否允许留在/进入端口：优先按 prefab 标签判定，其次元素标签；都不在筛选清单里则默认允许。</summary>
        private bool IsItemResourceAllowed(KPrefabID pid, Tag elementTag)
        {
            if (treeFilterable == null) treeFilterable = GetComponent<TreeFilterable>();
            if (treeFilterable == null) return true;
            HashSet<Tag> accepted = treeFilterable.AcceptedTags;
            if (accepted == null) return true;
            Tag prefabTag = pid != null ? pid.PrefabTag : Tag.Invalid;
            if (prefabTag != Tag.Invalid && IsTagListedInFilters(prefabTag))
            {
                return accepted.Contains(prefabTag);
            }
            if (elementTag != Tag.Invalid && IsTagListedInFilters(elementTag))
            {
                return accepted.Contains(elementTag);
            }
            return true;
        }

        private void Sync(bool force, bool allowPull)
        {
            if (storage == null) storage = GetComponent<Storage>();
            if (automatable == null) automatable = GetComponent<Automatable>();
            if (operational == null) operational = GetComponent<Operational>();
            if (storage == null) return;

            // 建筑被禁用（BuildingEnabledButton）、被火箭控制台内部建筑限制（rocketUsageAllowed）或其它原因不可用时，
            // Operational.IsOperational 为 false：此时停止拉料、禁止复制人取货，并把端口缓存退回储存网络，避免小人继续来拿/卡货。
            bool operationalAllowed = operational == null || operational.IsOperational;
            bool manualAllowed = (automatable == null || !automatable.GetAutomationOnly()) && operationalAllowed;
            bool manualChanged = synced && manualAllowed != lastManualAllowed;
            if (force || !synced || manualChanged)
            {
                synced = true;
                lastManualAllowed = manualAllowed;

                if (storage.automatable == null && automatable != null) storage.automatable = automatable;
                storage.allowItemRemoval = manualAllowed;
                storage.allowUIItemRemoval = manualAllowed;
                storage.fetchCategory = manualAllowed ? Storage.FetchCategory.GeneralStorage : Storage.FetchCategory.Building;
                RefreshStoredItemTags();
                if (manualChanged)
                {
                    Debug.Log("[SNOutputPortSupply] manual pickup " + (manualAllowed ? "ENABLED" : "DISABLED") + " on " + name);
                }
            }
            // 每 tick 校正一次：火箭限制组件等外部逻辑可能改动 allowItemRemoval，避免和我们的可用状态不同步
            if (storage.allowItemRemoval != manualAllowed)
            {
                storage.allowItemRemoval = manualAllowed;
                RefreshStoredItemTags();
            }
            if (storage.allowUIItemRemoval != manualAllowed) storage.allowUIItemRemoval = manualAllowed;
            Storage.FetchCategory wantedCategory = manualAllowed ? Storage.FetchCategory.GeneralStorage : Storage.FetchCategory.Building;
            if (storage.fetchCategory != wantedCategory) storage.fetchCategory = wantedCategory;

            bool active = OutputRequestEnabled && manualAllowed;
            if (allowPull)
            {
                UpdateDemandSupply(active);
            }
        }

        private void RefreshStoredItemTags()
        {
            if (storage == null || storage.items == null) return;
            for (int i = 0; i < storage.items.Count; i++)
            {
                GameObject item = storage.items[i];
                if (item == null) continue;
                Pickupable pickup = item.GetComponent<Pickupable>();
                if (pickup != null) pickup.OnStore(storage);
            }
        }

        /// <summary>该端口负责供料的世界集合：自身世界；若端口在火箭内部（模块世界），再加上火箭当前停靠的星球世界。</summary>
        internal void CollectDemandWorldIds(List<int> result)
        {
            result.Clear();
            if (gameObject == null) return;
            int own = gameObject.GetMyWorldId();
            if (own < 0 || own >= 255) return;
            result.Add(own);
            ClusterManager cm = ClusterManager.Instance;
            if (cm == null) return;
            WorldContainer world = cm.GetWorld(own);
            if (world == null || !world.IsModuleInterior) return;
            int parent = world.ParentWorldId;
            if (parent < 0 || parent >= 255 || parent == own) return;
            WorldContainer parentWorld = cm.GetWorld(parent);
            if (parentWorld != null && !parentWorld.IsModuleInterior && !result.Contains(parent))
            {
                result.Add(parent);
            }
        }

        /// <summary>
        /// 汇总需求世界集合里的“待满足材料需求”：
        ///   1) WorldContainer.materialNeeds（建造工地、烹饪台、微调等登记的缺口）；
        ///   2) 原版取货任务 FetchChore（农用站肥料 FarmFetch、电力站工具 PowerFetch、烹饪 CookFetch、
        ///      机器补充 MachineFetch 等 ManualDeliveryKG 需求，这些不进 materialNeeds）。
        /// 每个标签取两者较大值，避免同一需求被重复计算。
        /// </summary>
        private void BuildDemandMap(List<int> worldIds)
        {
            demandMap.Clear();
            choreDemandMap.Clear();
            if (worldIds == null || worldIds.Count == 0) return;

            ClusterManager cm = ClusterManager.Instance;
            for (int wi = 0; wi < worldIds.Count; wi++)
            {
                int wid = worldIds[wi];
                WorldContainer world = cm != null ? cm.GetWorld(wid) : null;
                if (world == null || world.materialNeeds == null) continue;
                foreach (KeyValuePair<Tag, float> kv in world.materialNeeds)
                {
                    if (kv.Value <= 0.05f || !IsResourceAllowed(kv.Key)) continue;
                    float cur;
                    demandMap.TryGetValue(kv.Key, out cur);
                    demandMap[kv.Key] = cur + kv.Value;
                }
            }

            GlobalChoreProvider gcp = GlobalChoreProvider.Instance;
            if (gcp == null || gcp.fetchMap == null) return;
            ChoreType storageFetchType = Db.Get() != null && Db.Get().ChoreTypes != null ? Db.Get().ChoreTypes.StorageFetch : null;

            foreach (List<FetchChore> list in gcp.fetchMap.Values)
            {
                if (list == null) continue;
                for (int i = 0; i < list.Count; i++)
                {
                    FetchChore chore = list[i];
                    if (chore == null) continue;
                    if (storageFetchType != null && chore.choreType == storageFetchType) continue;   // 不替清扫/入网端口供料
                    Storage dest = chore.destination;
                    if (dest == null || dest.gameObject == null) continue;
                    if (dest == storage) continue;
                    int destWorld = dest.gameObject.GetMyWorldId();
                    if (!worldIds.Contains(destWorld)) continue;      // 只统计本端口负责的世界
                    if (IsNetworkOwnedStorage(dest)) continue;

                    float amt = chore.AmountWaitingToFetch();
                    if (amt <= 0.05f) continue;

                    Tag tag = Tag.Invalid;
                    if (chore.tags != null && chore.tags.Count > 0)
                    {
                        foreach (Tag t in chore.tags) { tag = t; break; }
                    }
                    else if (chore.tagsFirst.IsValid)
                    {
                        tag = chore.tagsFirst;
                    }
                    if (tag == Tag.Invalid) continue;
                    if (!IsResourceAllowed(tag)) continue;   // 资源配置清单里被取消勾选的资源不拉取

                    float cur;
                    choreDemandMap.TryGetValue(tag, out cur);
                    choreDemandMap[tag] = cur + amt;
                }
            }

            foreach (KeyValuePair<Tag, float> kv in choreDemandMap)
            {
                float cur;
                if (!demandMap.TryGetValue(kv.Key, out cur) || kv.Value > cur)
                {
                    demandMap[kv.Key] = kv.Value;
                }
            }
        }

        private static bool IsNetworkOwnedStorage(Storage dest)
        {
            if (dest == null) return false;
            Component[] comps = dest.gameObject.GetComponents<Component>();
            if (comps == null) return false;
            for (int i = 0; i < comps.Length; i++)
            {
                Component c = comps[i];
                if (c == null) continue;
                Type t = c.GetType();
                string ns = t.Namespace;
                if (!string.IsNullOrEmpty(ns) && ns.StartsWith("StorageNetwork")) return true;
            }
            return false;
        }

        /// <summary>
        /// 一次 tick 的供料/退料：
        ///   - active 时：按 demandMap 把所有缺口一次性从网络拉进端口（不设容量/速率上限）；
        ///   - 无论 active 与否：把端口里超出当前需求的部分退回储存网络（需求取消/开关关闭时 needed=0 全退）。
        /// </summary>
        private void UpdateDemandSupply(bool active)
        {
            if (storage == null) return;

            // 需求世界：自身世界；若端口在火箭内（模块世界），再加上火箭当前停靠的星球世界，
            // 这样停在副星上的飞船端口也能为星球表面的建造/取货需求供料。
            // 不去重：每个端口都按完整缺口各自拉料，小人可以在最近的端口拿货；需求取消/减少时各自把多余材料退回储存网络。
            CollectDemandWorldIds(demandWorldIds);

            if (active)
            {
                BuildDemandMap(demandWorldIds);
                if (demandMap.Count > 0 && storage.RemainingCapacity() > 0.05f)
                {
                    needSnapshot.Clear();
                    foreach (KeyValuePair<Tag, float> kv in demandMap)
                    {
                        if (kv.Value > 0.05f) needSnapshot.Add(kv);
                    }
                    bool pulledAny = false;
                    float totalPulled = 0f;
                    for (int i = 0; i < needSnapshot.Count; i++)
                    {
                        Tag tag = needSnapshot[i].Key;
                        float need = needSnapshot[i].Value;
                        float inPort = GetStoredMassOfTag(tag);
                        float deficit = need - inPort;
                        if (deficit <= 0.05f) continue;

                        float amount = Mathf.Min(deficit, storage.RemainingCapacity());
                        if (amount <= 0.05f) break;

                        float moved = ModEntry.PullFromNetwork(storage, amount, tag);
                        if (moved > 0f)
                        {
                            pulledAny = true;
                            totalPulled += moved;
                        }
                    }
                    if (pulledAny) RefreshStoredItemTags();
                    LogSupplyDiagnostics(pulledAny, totalPulled);
                }
            }
            else
            {
                demandMap.Clear();
            }

            // 退回多余材料
            if (storage.items == null || storage.items.Count == 0) return;
            itemSnapshot.Clear();
            itemSnapshot.AddRange(storage.items);
            for (int i = 0; i < itemSnapshot.Count; i++)
            {
                GameObject item = itemSnapshot[i];
                if (item == null || !storage.items.Contains(item)) continue;
                PrimaryElement pe = item.GetComponent<PrimaryElement>();
                if (pe == null || pe.Mass <= 0.05f) continue;
                Pickupable pickup = item.GetComponent<Pickupable>();
                if (pickup != null && pickup.ReservedAmount > 0.001f) continue;   // 小人已预留，别抢

                // 物品的“需求标签”优先匹配需求表：有些物品（如种子 WormPlantSeed、工具类）需求是按 prefab 标签登记的，
                // 而 PrimaryElement.Element.tag 可能是 GeneticOoze 之类的元素标签，直接按元素标签比对会误判成“无需求”被退回。
                KPrefabID pid = item.GetComponent<KPrefabID>();
                Tag elementTag = pe.Element != null ? pe.Element.tag : Tag.Invalid;

                // 资源配置清单里被取消勾选的资源：不输出，留在端口里的整件退回储存网络
                if (!IsItemResourceAllowed(pid, elementTag))
                {
                    ModEntry.ReturnItemToNetwork(storage, item);
                    continue;
                }

                Tag itemTag = Tag.Invalid;
                if (active && demandMap.Count > 0)
                {
                    if (elementTag != Tag.Invalid && demandMap.ContainsKey(elementTag))
                    {
                        itemTag = elementTag;
                    }
                    else
                    {
                        foreach (Tag key in demandMap.Keys)
                        {
                            if ((pid != null && pid.HasTag(key)) || (elementTag != Tag.Invalid && elementTag == key))
                            {
                                itemTag = key;
                                break;
                            }
                        }
                    }
                }
                if (itemTag == Tag.Invalid) itemTag = elementTag;
                if (itemTag == Tag.Invalid && pid != null) itemTag = pid.PrefabID();
                if (itemTag == Tag.Invalid) continue;

                float needed = 0f;
                if (active) demandMap.TryGetValue(itemTag, out needed);
                if (needed < 0f) needed = 0f;

                float stored = GetStoredMassOfTag(itemTag);
                if (stored <= needed + 0.05f) continue;

                ModEntry.ReturnItemToNetwork(storage, item);
            }
        }

        // 节流诊断日志：有需求但本秒没拉进任何材料时（约每 10 秒一次）输出需求世界与缺口，方便排查拉料失败原因。
        private void LogSupplyDiagnostics(bool pulledAny, float totalPulled)
        {
            float now = Time.unscaledTime;
            if (now - lastSupplyLogTime < 10f) return;
            lastSupplyLogTime = now;
            try
            {
                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                sb.Append("[SNOutputPortSupply] supply ").Append(name).Append(" worlds=[");
                for (int i = 0; i < demandWorldIds.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(demandWorldIds[i]);
                }
                sb.Append("] demands=").Append(demandMap.Count).Append(" pulledKg=").Append(totalPulled.ToString("F1"));
                int shown = 0;
                foreach (KeyValuePair<Tag, float> kv in demandMap)
                {
                    if (shown++ >= 8) break;
                    sb.Append(" | ").Append(kv.Key.Name).Append('=').Append(kv.Value.ToString("F1"));
                }
                Debug.Log(sb.ToString());
            }
            catch
            {
            }
        }

        private float GetStoredMassOfTag(Tag tag)
        {
            float mass = 0f;
            if (storage == null || storage.items == null) return 0f;
            for (int i = 0; i < storage.items.Count; i++)
            {
                GameObject item = storage.items[i];
                if (item == null) continue;
                PrimaryElement pe = item.GetComponent<PrimaryElement>();
                if (pe == null) continue;
                KPrefabID pid = item.GetComponent<KPrefabID>();
                if ((pid != null && pid.HasTag(tag)) || (pe.Element != null && pe.Element.tag == tag))
                {
                    mass += pe.Mass;
                }
            }
            return mass;
        }

        // ---- 侧屏开关（参考原版“向轨道输出”开关） ----
        public string SidescreenTitle => "材料输出端口（人力）";

        public string SidescreenButtonText => "向人工输出：" + (OutputRequestEnabled ? "已开启" : "已关闭");

        public string SidescreenButtonTooltip => OutputRequestEnabled
            ? "点击关闭：不再自动从网络调取材料（端口内已有的物资保留）。"
            : "点击开启：按当前世界缺少的材料需求，自动从储存网络调取进端口缓冲（需同时勾选「允许人力操作」复制人才会来取）。";

        public void SetButtonTextOverride(ButtonMenuTextOverride textOverride) { }

        public bool SidescreenEnabled() => storage != null;

        public bool SidescreenButtonInteractable() => storage != null;

        public void OnSidescreenButtonPressed()
        {
            OutputRequestEnabled = !OutputRequestEnabled;
            Sync(force: true, allowPull: false);
            Debug.Log("[SNOutputPortSupply] 向人工输出 " + (OutputRequestEnabled ? "ON" : "OFF") + " on " + name);
        }

        public int HorizontalGroupID() => -1;

        public int ButtonSideScreenSortOrder() => 20;
    }

    /// <summary>
    /// 新建筑「材料输出端口（人力）」的建造配置：复用 StorageNetwork 固体输出端口的样式，
    /// 但没有任何轨道接口/轨道模块。
    /// </summary>
    public sealed class SNManualMaterialPortConfig : IBuildingConfig
    {
        public const string ID = ModEntry.NewPortId;
        private const string AnimFile = "StorageNetworkSolidOutputPort_kanim";

        public override BuildingDef CreateBuildingDef()
        {
            BuildingDef def = BuildingTemplates.CreateBuildingDef(
                ID,
                1,
                1,
                AnimFile,
                1000,
                40f,
                BUILDINGS.CONSTRUCTION_MASS_KG.TIER4,
                MATERIALS.REFINED_METALS,
                9999f,
                BuildLocationRule.OnFloor,
                BUILDINGS.DECOR.NONE,
                NOISE_POLLUTION.NOISY.TIER2,
                0.2f);

            def.ObjectLayer = ObjectLayer.Building;
            def.Floodable = false;
            def.Overheatable = false;
            def.AudioCategory = "Metal";
            def.CanMove = false;
            def.UseStructureTemperature = false;
            def.PermittedRotations = PermittedRotations.R360;
            def.AddSearchTerms(global::STRINGS.SEARCH_TERMS.STORAGE);
            return def;
        }

        public override void ConfigureBuildingTemplate(GameObject go, Tag prefabTag)
        {
            go.AddOrGet<UserNameable>();

            Storage storage = go.AddOrGet<Storage>();
            storage.capacityKg = 1000000000f;   // 不设实际上限，可一次装下整批需求材料
            storage.showInUI = true;
            storage.allowItemRemoval = false;
            storage.showDescriptor = true;
            storage.storageFilters = ModEntry.BuildSolidFilters();   // 全固体分类（含食物/烹饪原料），供资源配置清单列出
            storage.fetchCategory = Storage.FetchCategory.Building;
            storage.showCapacityStatusItem = false;
            storage.showCapacityAsMainStatus = false;
            storage.SetDefaultStoredItemModifiers(ModEntry.PortStorageModifiers);   // 端口缓存物品隔热，不参与外部换热

            TreeFilterable treeFilterable = go.AddOrGet<TreeFilterable>();
            treeFilterable.dropIncorrectOnFilterChange = false;
            treeFilterable.tintOnNoFiltersSet = false;
            treeFilterable.shouldShowNoDiscoveredTags = false;
            treeFilterable.autoSelectStoredOnLoad = false;
            treeFilterable.copySettingsEnabled = true;

            go.AddOrGet<CopyBuildingSettings>();
            go.AddOrGet<Automatable>();
            go.AddOrGet<SNManualMaterialPort>();
            go.AddOrGetDef<RocketUsageRestriction.Def>();
        }

        public override void DoPostConfigureComplete(GameObject go)
        {
            UnityEngine.Object.DestroyImmediate(go.GetComponent<RequireOutputs>());
            Prioritizable.AddRef(go);
        }
    }
}
