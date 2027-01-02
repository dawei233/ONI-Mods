using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using KMod;
using UnityEngine;

namespace SNRocketBridge
{
    /// <summary>
    /// StorageNetwork 补丁：让火箭内部世界（飞船船舱）里的储存网络端口与主星网络互通。
    /// 做法：
    ///  1) 把 StorageSceneRegistry.HasRelayInSpace() 固定返回 true（跨星球/跨世界可达性打开）；
    ///  2) 每帧在 StorageNetworkWorldUtility.EnsureCacheFresh() 之后，把所有火箭内部世界登记为主星（起始星球）的"关联世界"，
    ///     使船舱内端口能通过主星核心上线，并访问主星服务器；主星端口也能看到船舱内的服务器/端口。
    /// </summary>
    public class ModEntry : UserMod2
    {
        private static FieldInfo parentByRocketField;
        private static FieldInfo landedByParentField;
        private static MethodInfo invalidateConnectivityMethod;
        private static MethodInfo invalidateWorldUtilCacheMethod;
        private static string lastMapping;
        private static bool installed;

        public override void OnLoad(Harmony harmony)
        {
            base.OnLoad(harmony);
            try
            {
                Install(harmony);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SNRocketBridge] install failed: " + e);
            }
        }

        private static void Install(Harmony harmony)
        {
            if (installed)
            {
                return;
            }

            Type registryType = AccessTools.TypeByName("StorageNetwork.Core.StorageSceneRegistry");
            Type worldUtilType = AccessTools.TypeByName("StorageNetwork.Core.StorageNetworkWorldUtility");
            if (registryType == null || worldUtilType == null)
            {
                Debug.LogWarning("[SNRocketBridge] StorageNetwork not found; patch skipped.");
                return;
            }

            MethodInfo hasRelay = AccessTools.Method(registryType, "HasRelayInSpace", Type.EmptyTypes);
            MethodInfo relayOnline = AccessTools.Method(registryType, "IsCrossPlanetRelayOnline", Type.EmptyTypes);
            MethodInfo ensureCacheFresh = AccessTools.Method(worldUtilType, "EnsureCacheFresh", Type.EmptyTypes);
            parentByRocketField = AccessTools.Field(worldUtilType, "ParentByLandedRocket");
            landedByParentField = AccessTools.Field(worldUtilType, "LandedRocketsByParent");
            if ((hasRelay == null && relayOnline == null) || ensureCacheFresh == null || parentByRocketField == null || landedByParentField == null)
            {
                Debug.LogWarning("[SNRocketBridge] StorageNetwork methods/fields not found (version mismatch?); patch skipped. relay=" + (hasRelay != null) +
                    " ensure=" + (ensureCacheFresh != null) + " parentField=" + (parentByRocketField != null) + " landedField=" + (landedByParentField != null));
                return;
            }

            invalidateConnectivityMethod = AccessTools.Method(registryType, "InvalidateConnectivity", Type.EmptyTypes);
            invalidateWorldUtilCacheMethod = AccessTools.Method(worldUtilType, "InvalidateCache", Type.EmptyTypes);

            if (hasRelay != null)
            {
                harmony.Patch(hasRelay, prefix: new HarmonyMethod(typeof(ModEntry).GetMethod(nameof(RelayAlwaysOnPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
            }
            if (relayOnline != null)
            {
                harmony.Patch(relayOnline, prefix: new HarmonyMethod(typeof(ModEntry).GetMethod(nameof(RelayAlwaysOnPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
            }
            harmony.Patch(ensureCacheFresh, postfix: new HarmonyMethod(typeof(ModEntry).GetMethod(nameof(MapRocketWorldsToMainPostfix), BindingFlags.Static | BindingFlags.NonPublic)));

            // 电力服务按“世界本地核心”判定在线：火箭内部世界没有核心 → 电力出/入网端口显示离线。
            // 把电力服务所有带 int worldId 的公开方法的火箭内部世界重映射到主星世界，使电力端口在船内也走主星网络。
            Type powerServiceType = AccessTools.TypeByName("StorageNetwork.Components.StorageNetworkPowerService");
            int powerPatched = 0;
            if (powerServiceType != null)
            {
                HashSet<string> powerMethods = new HashSet<string>
                {
                    "IsNetworkOnlineForWorld", "GetStoredJoules", "GetCapacityJoules", "GetAvailableCapacityJoules",
                    "GetAvailableChargeCapacityJoules", "GetJoulesLostPerCycle", "GetSnapshot", "GetAutomationSnapshot",
                    "AddEnergy", "ConsumeEnergy"
                };
                MethodInfo powerPrefix = typeof(ModEntry).GetMethod(nameof(PowerWorldRemapPrefix), BindingFlags.Static | BindingFlags.NonPublic);
                foreach (MethodInfo m in powerServiceType.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (!powerMethods.Contains(m.Name)) continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 0 || ps[0].ParameterType != typeof(int)) continue;
                    try
                    {
                        harmony.Patch(m, prefix: new HarmonyMethod(powerPrefix));
                        powerPatched++;
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning("[SNRocketBridge] power patch failed for " + m.Name + ": " + ex.Message);
                    }
                }
            }
            // 中继恒开 = 全网一张网，但 StorageNetwork 原生世界图里其它星球只连自己（或自己+落在它上面的火箭），
            // 落到副星后 MaterialSelector/ProductInfoScreen 等通过 WorldInventory.GetAmount(tag, true)
            // → ClusterUtil.GetAmountFromRelatedWorlds 查库存时只统计副星+船内，看不到主星库存 → 显示没库存 / 无法下单。
            // 这里加一个高优先级前缀直接返回“全部世界汇总库存 - 全部世界待满足需求”，不动世界图，也不影响原版/网络的取货目标选择。
            int worldGraphPatched = 0;
            MethodInfo amountFromRelated = AccessTools.Method(typeof(ClusterUtil), "GetAmountFromRelatedWorlds",
                new[] { typeof(WorldInventory), typeof(Tag) });
            if (amountFromRelated != null)
            {
                try
                {
                    HarmonyMethod amountPrefix = new HarmonyMethod(typeof(ModEntry).GetMethod(nameof(GetAmountFromRelatedWorldsPrefix), BindingFlags.Static | BindingFlags.NonPublic));
                    amountPrefix.priority = Priority.High;
                    harmony.Patch(amountFromRelated, prefix: amountPrefix);
                    worldGraphPatched++;
                }
                catch (Exception ex) { Debug.LogWarning("[SNRocketBridge] GetAmountFromRelatedWorlds patch failed: " + ex.Message); }
            }
            // 没有自己核心的世界（副星、飞船船舱等）借用主星核心的在线状态（原本只靠“落在地上的火箭+船内核心”偶然成立，火箭飞走就会失效）。
            MethodInfo hasOnlineCore = AccessTools.Method(registryType, "HasOnlineCoreInWorld", new[] { typeof(int) });
            if (hasOnlineCore != null)
            {
                try
                {
                    harmony.Patch(hasOnlineCore, postfix: new HarmonyMethod(typeof(ModEntry).GetMethod(nameof(HasOnlineCoreInWorldPostfix), BindingFlags.Static | BindingFlags.NonPublic)));
                    worldGraphPatched++;
                }
                catch (Exception ex) { Debug.LogWarning("[SNRocketBridge] HasOnlineCoreInWorld patch failed: " + ex.Message); }
            }

            // v1.1.4：游戏自带资源统计界面（AllResourcesScreen / 固定资源面板）通过 WorldInventory.GetAmount / GetTotalAmount
            // 读取当前世界的可拾取物数量。StorageNetwork 的液体/气体服务器 allowItemRemoval=false，里面的液体/气体块
            // 会被打上 StoredPrivate 标记，WorldInventory 会跳过它们 → 资源统计里液体/气体全为 0（固体/食物服务器
            // allowItemRemoval=true 所以正常）。这里给两个方法加后置补丁，把液体/气体服务器内被跳过的流体质量补回去。
            int resourcePatched = 0;
            MethodInfo worldInvTotal = AccessTools.Method(typeof(WorldInventory), "GetTotalAmount", new[] { typeof(Tag), typeof(bool) });
            MethodInfo worldInvAmount = AccessTools.Method(typeof(WorldInventory), "GetAmount", new[] { typeof(Tag), typeof(bool) });
            if (worldInvTotal != null)
            {
                try
                {
                    harmony.Patch(worldInvTotal, postfix: new HarmonyMethod(typeof(ModEntry).GetMethod(nameof(WorldInventoryGetTotalAmountPostfix), BindingFlags.Static | BindingFlags.NonPublic)));
                    resourcePatched++;
                }
                catch (Exception ex) { Debug.LogWarning("[SNRocketBridge] WorldInventory.GetTotalAmount patch failed: " + ex.Message); }
            }

            // v1.2.0：建筑配置预设（“默认蓝图”）——保存已配置建筑的设置，新建成同类型建筑时自动套用；
            // 并在带复制设置按钮的建筑右键菜单里提供“保存/套用/清除默认蓝图”。
            int presetPatched = 0;
            try
            {
                MethodInfo refreshMenu = AccessTools.Method(typeof(CopyBuildingSettings), "OnRefreshUserMenu", new[] { typeof(object) });
                if (refreshMenu != null)
                {
                    harmony.Patch(refreshMenu, postfix: new HarmonyMethod(typeof(ModEntry).GetMethod(nameof(CopyBuildingSettingsRefreshMenuPostfix), BindingFlags.Static | BindingFlags.NonPublic)));
                    presetPatched++;
                }
                foreach (MethodInfo bm in typeof(BuildingDef).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (bm.Name != "Build" || bm.ReturnType != typeof(GameObject)) continue;
                    ParameterInfo[] bps = bm.GetParameters();
                    if (bps.Length < 2 || bps[0].ParameterType != typeof(int)) continue;
                    try
                    {
                        harmony.Patch(bm, postfix: new HarmonyMethod(typeof(ModEntry).GetMethod(nameof(BuildingDefBuildPresetPostfix), BindingFlags.Static | BindingFlags.NonPublic)));
                        presetPatched++;
                    }
                    catch (Exception ex) { Debug.LogWarning("[SNRocketBridge] BuildingDef.Build patch failed: " + ex.Message); }
                }
            }
            catch (Exception ex) { Debug.LogWarning("[SNRocketBridge] preset patch install failed: " + ex); }

            installed = true;
            Debug.Log("[SNRocketBridge] installed (v1.2.3 building config presets): rocket interior worlds linked to main world's storage network; global inventory amount queries + main-core fallback; power ports on coreless worlds share main world's power network; WorldInventory resource amounts include liquids/gases stored in storage-network servers; per-building-type default config presets auto-applied to new buildings. powerWorldRemapPatched=" + powerPatched + " methods, worldGraphPatched=" + worldGraphPatched + " methods, resourcePatched=" + resourcePatched + " methods, presetPatched=" + presetPatched + " methods.");
        }

        // 新建建筑：套用该类型默认预设（延迟到下一帧，等所有组件 OnSpawn 完成后再触发 CopySettings）
        private static void BuildingDefBuildPresetPostfix(GameObject __result)
        {
            if (__result == null) return;
            try { ConfigPresetManager.ScheduleAutoApply(__result); }
            catch (Exception e) { Debug.LogWarning("[SNRocketBridge] schedule preset failed: " + e.Message); }
        }

        // 右键菜单：在原生“复制设置”按钮旁追加默认蓝图按钮
        private static void CopyBuildingSettingsRefreshMenuPostfix(CopyBuildingSettings __instance)
        {
            try
            {
                if (__instance == null || Game.Instance == null || Game.Instance.userMenu == null) return;
                GameObject go = __instance.gameObject;
                if (go == null) return;
                if (go.GetComponent<KPrefabID>() == null) return;
                if (!ConfigPresetManager.IsSupportedBuilding(go)) return;
                UserMenu menu = Game.Instance.userMenu;
                menu.AddButton(go, new KIconButtonMenu.ButtonInfo(
                    iconName: "action_mirror",
                    text: "保存为默认蓝图",
                    on_click: (System.Action)(() => ConfigPresetManager.CaptureFromBuilding(go)),
                    shortcutKey: Action.NumActions,
                    tooltipText: "把当前建筑的配置保存为该类型新建建筑的默认预设，新建设备会自动套用"));
                if (ConfigPresetManager.HasPreset(go))
                {
                    menu.AddButton(go, new KIconButtonMenu.ButtonInfo(
                        iconName: "action_mirror",
                        text: "套用默认蓝图",
                        on_click: (System.Action)(() => ConfigPresetManager.ApplyPresetToExisting(go)),
                        shortcutKey: Action.NumActions,
                        tooltipText: "把已保存的该类型默认预设套用到这个建筑上"));
                    menu.AddButton(go, new KIconButtonMenu.ButtonInfo(
                        iconName: "action_deconstruct",
                        text: "清除该类型默认蓝图",
                        on_click: (System.Action)(() => ConfigPresetManager.RemovePreset(go)),
                        shortcutKey: Action.NumActions,
                        tooltipText: "删除该类型建筑的默认预设（已建好的建筑不受影响）"));
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SNRocketBridge] refresh preset menu failed: " + e.Message);
            }
        }

        // ---- v1.1.4：让游戏自带资源统计识别储存网络服务器里的液体和气体 ----

        private sealed class NetworkFluidAggregate
        {
            // 按物品标签汇总“被原版 WorldInventory 漏掉的隐藏物品”数量（元素标签/材料分类/prefab标签等都入表）
            public readonly Dictionary<Tag, float> ByTag = new Dictionary<Tag, float>();
        }

        private const float NetworkFluidCacheSeconds = 0.5f;
        private static readonly Dictionary<int, NetworkFluidAggregate> networkFluidCache = new Dictionary<int, NetworkFluidAggregate>();
        private static readonly Dictionary<int, float> networkFluidCacheAt = new Dictionary<int, float>();
        private static MethodInfo snGetStoragesMethod;
        private static MethodInfo snIsServerStorageMethod;
        private static bool snResourceApiResolved;
        private static bool manualPortStoragesResolved;
        private static FieldInfo manualPortStoragesField;
        private static readonly HashSet<Tag> hiddenItemTagsBuffer = new HashSet<Tag>();

        private static void ResolveNetworkResourceApi()
        {
            if (snResourceApiResolved) return;
            snResourceApiResolved = true;
            try
            {
                Type apiType = AccessTools.TypeByName("StorageNetwork.API.StorageNetworkInventoryAccess");
                if (apiType == null) return;
                snGetStoragesMethod = AccessTools.Method(apiType, "GetStorages", Type.EmptyTypes);
                snIsServerStorageMethod = AccessTools.Method(apiType, "IsServerStorage", new[] { typeof(Storage) });
            }
            catch
            {
            }
        }

        private static bool IsStorageNetworkServer(Storage storage)
        {
            if (storage == null || snIsServerStorageMethod == null) return false;
            try
            {
                object r = snIsServerStorageMethod.Invoke(null, new object[] { storage });
                return r is bool && (bool)r;
            }
            catch
            {
                return false;
            }
        }

        // scopeKey: 具体 worldId（只统计该世界的服务器），或 -1（统计所有世界，对应 includeRelatedWorlds=true）。
        private static NetworkFluidAggregate GetNetworkFluidAggregate(int scopeKey)
        {
            ResolveNetworkResourceApi();
            float now = Time.unscaledTime;
            float builtAt;
            NetworkFluidAggregate cached;
            if (networkFluidCache.TryGetValue(scopeKey, out cached) && networkFluidCacheAt.TryGetValue(scopeKey, out builtAt) && now - builtAt < NetworkFluidCacheSeconds && now >= builtAt)
            {
                return cached;
            }

            NetworkFluidAggregate agg = new NetworkFluidAggregate();
            try
            {
                if (snGetStoragesMethod != null)
                {
                    object raw = snGetStoragesMethod.Invoke(null, null);
                    AddHiddenStoredItems(agg, raw as System.Collections.IEnumerable, scopeKey);
                }
                // 附带统计「材料输出端口（人力）」（SNOutputPortSupply）里因禁用/自动化而变成隐藏状态的缓存物品
                AddHiddenStoredItems(agg, GetManualPortStorages(), scopeKey);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SNRocketBridge] network hidden-inventory aggregate failed: " + e.Message);
            }

            networkFluidCache[scopeKey] = agg;
            networkFluidCacheAt[scopeKey] = now;
            return agg;
        }

        private static System.Collections.IEnumerable GetManualPortStorages()
        {
            if (!manualPortStoragesResolved)
            {
                manualPortStoragesResolved = true;
                Type portType = AccessTools.TypeByName("SNOutputPortSupply.SNManualMaterialPort");
                if (portType != null)
                {
                    manualPortStoragesField = portType.GetField("PortStorages", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                }
            }
            return manualPortStoragesField != null ? manualPortStoragesField.GetValue(null) as System.Collections.IEnumerable : null;
        }

        // 原版 WorldInventory 的 accessibleAmounts 会跳过带 GameTags.StoredPrivate 的物品（allowItemRemoval=false 的
        // 服务器/端口缓存/禁用的人力端口等）。这里把这些被漏掉的物品按全部 KPrefabID 标签汇总补回去，
        // 液体、气体、固体、食物等所有类别统一处理；非隐藏物品原版已经计入，不会重复加。
        private static void AddHiddenStoredItems(NetworkFluidAggregate agg, System.Collections.IEnumerable storages, int scopeKey)
        {
            if (storages == null) return;
            foreach (object obj in storages)
            {
                Storage storage = obj as Storage;
                if (storage == null || storage.items == null) continue;
                if (scopeKey != -1)
                {
                    int storageWorld = storage.gameObject != null ? storage.gameObject.GetMyWorldId() : -1;
                    if (storageWorld != scopeKey) continue;
                }

                for (int i = 0; i < storage.items.Count; i++)
                {
                    GameObject item = storage.items[i];
                    if (item == null) continue;
                    KPrefabID prefabId = item.GetComponent<KPrefabID>();
                    if (prefabId == null || !prefabId.HasTag(GameTags.StoredPrivate)) continue;
                    Pickupable pickupable = item.GetComponent<Pickupable>();
                    PrimaryElement pe = item.GetComponent<PrimaryElement>();
                    float amount = pickupable != null ? pickupable.TotalAmount : (pe != null ? pe.Mass : 0f);
                    if (amount <= 0.001f) continue;

                    // 同一物品的 PrefabTag / KPrefabID.Tags / Element.tag 往往互相重叠（如 Hydrogen 三者同名），
                    // 必须先去重，否则同一个标签会被累加两三次，资源面板就会翻倍。
                    hiddenItemTagsBuffer.Clear();
                    hiddenItemTagsBuffer.Add(prefabId.PrefabTag);
                    if (prefabId.Tags != null)
                    {
                        foreach (Tag tag in prefabId.Tags)
                        {
                            hiddenItemTagsBuffer.Add(tag);
                        }
                    }
                    if (pe != null && pe.Element != null)
                    {
                        hiddenItemTagsBuffer.Add(pe.Element.tag);
                        hiddenItemTagsBuffer.Add(pe.Element.materialCategory);
                    }
                    foreach (Tag tag in hiddenItemTagsBuffer)
                    {
                        AddTaggedAmount(agg, tag, amount);
                    }
                }
            }
        }

        private static void AddTaggedAmount(NetworkFluidAggregate agg, Tag tag, float amount)
        {
            if (tag == Tag.Invalid) return;
            float cur;
            agg.ByTag.TryGetValue(tag, out cur);
            agg.ByTag[tag] = cur + amount;
        }

        // 查询 tag 对应的、被原版 WorldInventory 漏掉的储存网络隐藏物品数量。
        private static float GetNetworkFluidAmount(WorldInventory inventory, Tag tag, bool includeRelatedWorlds)
        {
            if (inventory == null || tag == Tag.Invalid) return 0f;
            try
            {
                WorldContainer wc = inventory.WorldContainer;
                if (wc == null || wc.id < 0) return 0f;
                int scopeKey = includeRelatedWorlds ? -1 : wc.id;
                NetworkFluidAggregate agg = GetNetworkFluidAggregate(scopeKey);
                float value;
                return agg.ByTag.TryGetValue(tag, out value) ? value : 0f;
            }
            catch
            {
                return 0f;
            }
        }

        private static void WorldInventoryGetTotalAmountPostfix(WorldInventory __instance, Tag tag, bool includeRelatedWorlds, ref float __result)
        {
            float extra = GetNetworkFluidAmount(__instance, tag, includeRelatedWorlds);
            if (extra > 0f) __result += extra;
        }

        // 全网络库存查询：ClusterUtil.GetAmountFromRelatedWorlds 统一返回“所有世界库存合计 - 所有世界待满足需求”。
        // 优先级 Priority.High，先于 StorageNetwork 自己的同名前缀执行（它只统计落地火箭关联的局部世界）。
        private static bool GetAmountFromRelatedWorldsPrefix(WorldInventory worldInventory, Tag element, ref float __result)
        {
            if (worldInventory == null || element == Tag.Invalid) return true;
            try
            {
                ClusterManager cm = ClusterManager.Instance;
                if (cm == null || cm.WorldContainers == null) return true;
                float raw = 0f;
                float needs = 0f;
                List<WorldContainer> containers = cm.WorldContainers;
                for (int i = 0; i < containers.Count; i++)
                {
                    WorldContainer wc = containers[i];
                    if (wc == null || wc.worldInventory == null) continue;
                    float worldRaw = 0f;
                    ICollection<Pickupable> pickupables = wc.worldInventory.GetPickupables(element, false);
                    if (pickupables != null && pickupables.Count > 0)
                    {
                        foreach (Pickupable p in pickupables)
                        {
                            if (p == null) continue;
                            if (p.KPrefabID != null && p.KPrefabID.HasTag(GameTags.StoredPrivate)) continue;
                            if (p.gameObject != null && p.gameObject.GetMyWorldId() != wc.id) continue;
                            worldRaw += p.TotalAmount;
                        }
                    }
                    // 液体/气体服务器里的物品带 StoredPrivate，原版可拾取统计会跳过，这里补上该世界网络服务器里的液体/气体质量（只加一次）
                    worldRaw += GetNetworkFluidAmount(wc.worldInventory, element, false);
                    raw += worldRaw;
                    if (wc.materialNeeds != null)
                    {
                        float need;
                        if (wc.materialNeeds.TryGetValue(element, out need)) needs += need;
                    }
                }
                __result = Mathf.Max(0f, raw - needs);
                return false;
            }
            catch
            {
                return true;
            }
        }

        // 没有自己核心的世界（副星、飞船船舱等）借用主星核心的在线状态。
        private static void HasOnlineCoreInWorldPostfix(int worldId, ref bool __result)
        {
            if (__result) return;
            if (worldId < 0 || worldId >= 255) return;
            try
            {
                ClusterManager cm = ClusterManager.Instance;
                if (cm == null) return;
                WorldContainer start = cm.GetStartWorld();
                if (start == null || start.id == worldId) return;
                if (StorageSceneRegistryHasOnlineCore(start.id)) __result = true;
            }
            catch
            {
            }
        }

        private static MethodInfo hasOnlineCoreMethod;
        private static bool StorageSceneRegistryHasOnlineCore(int worldId)
        {
            if (hasOnlineCoreMethod == null)
            {
                Type registryType = AccessTools.TypeByName("StorageNetwork.Core.StorageSceneRegistry");
                if (registryType != null) hasOnlineCoreMethod = AccessTools.Method(registryType, "HasOnlineCoreInWorld", new[] { typeof(int) });
            }
            if (hasOnlineCoreMethod == null) return false;
            object r = hasOnlineCoreMethod.Invoke(null, new object[] { worldId });
            return r is bool && (bool)r;
        }

        private static bool RelayAlwaysOnPrefix(ref bool __result)
        {
            __result = true;
            return false;
        }

        // 没有自己在线核心的世界（火箭船舱、副星等）电力服务会按“该世界自己的电力聚合”判为离线；
        // 把这里传入的 worldId 重映射到主星（起始星球）世界，让船内/副星的电力端口共用主星电力网络状态。
        // 若某个世界自己就有在线核心，则保持它自己的聚合不变。
        private static void PowerWorldRemapPrefix(ref int worldId)
        {
            try
            {
                if (worldId < 0 || ClusterManager.Instance == null)
                {
                    return;
                }
                WorldContainer world = ClusterManager.Instance.GetWorld(worldId);
                if (world == null)
                {
                    return;
                }
                WorldContainer start = ClusterManager.Instance.GetStartWorld();
                if (start == null || start.id == worldId)
                {
                    return;
                }
                if (world.IsModuleInterior || !HasDirectOnlineCore(worldId))
                {
                    worldId = start.id;
                }
            }
            catch
            {
            }
        }

        private static MethodInfo checkDirectCoreMethod;

        // StorageSceneRegistry.CheckDirectCoreOnlineInWorld(worldId)：该世界自己是否有在线核心（不走我们给 HasOnlineCoreInWorld 加的后置补丁）。
        private static bool HasDirectOnlineCore(int worldId)
        {
            if (checkDirectCoreMethod == null)
            {
                Type registryType = AccessTools.TypeByName("StorageNetwork.Core.StorageSceneRegistry");
                if (registryType != null)
                {
                    checkDirectCoreMethod = AccessTools.Method(registryType, "CheckDirectCoreOnlineInWorld", new[] { typeof(int) });
                    if (checkDirectCoreMethod == null)
                    {
                        foreach (MethodInfo m in registryType.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                        {
                            if (m.Name == "CheckDirectCoreOnlineInWorld" && m.GetParameters().Length == 1) { checkDirectCoreMethod = m; break; }
                        }
                    }
                }
            }
            if (checkDirectCoreMethod == null) return false;
            object r = checkDirectCoreMethod.Invoke(null, new object[] { worldId });
            return r is bool && (bool)r;
        }

        private static void MapRocketWorldsToMainPostfix()
        {
            try
            {
                if (ClusterManager.Instance == null)
                {
                    return;
                }

                WorldContainer startWorld = ClusterManager.Instance.GetStartWorld();
                if (startWorld == null)
                {
                    return;
                }

                int mainId = startWorld.id;
                var parentByRocket = parentByRocketField.GetValue(null) as Dictionary<int, int>;
                var landedByParent = landedByParentField.GetValue(null) as Dictionary<int, List<int>>;
                if (parentByRocket == null || landedByParent == null)
                {
                    return;
                }

                var containers = ClusterManager.Instance.WorldContainers;
                if (containers == null)
                {
                    return;
                }

                System.Text.StringBuilder mapBuilder = new System.Text.StringBuilder();
                for (int i = 0; i < containers.Count; i++)
                {
                    WorldContainer world = containers[i];
                    if (world == null || world.id == mainId || !world.IsModuleInterior)
                    {
                        continue;
                    }

                    if (!parentByRocket.TryGetValue(world.id, out int existing) || existing != mainId)
                    {
                        parentByRocket[world.id] = mainId;
                    }

                    if (!landedByParent.TryGetValue(mainId, out List<int> list))
                    {
                        list = new List<int>();
                        landedByParent[mainId] = list;
                    }

                    if (!list.Contains(world.id))
                    {
                        list.Add(world.id);
                    }

                    mapBuilder.Append(world.id).Append('>').Append(mainId).Append(';');
                }

                string mapping = mapBuilder.ToString();
                if (mapping != lastMapping)
                {
                    lastMapping = mapping;
                    if (invalidateConnectivityMethod != null)
                    {
                        invalidateConnectivityMethod.Invoke(null, null);
                    }
                    if (invalidateWorldUtilCacheMethod != null)
                    {
                        invalidateWorldUtilCacheMethod.Invoke(null, null);
                    }
                    Debug.Log("[SNRocketBridge] rocket worlds linked to main world: " + (mapping.Length == 0 ? "<none>" : mapping));
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SNRocketBridge] mapping failed: " + e);
            }
        }
    }
}
