using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace SNRocketBridge
{
    /// <summary>
    /// 建筑配置预设（“蓝图”）：
    ///   - 在任意带 CopyBuildingSettings 的储存网络建筑（服务器、各类端口）上右键可“保存为默认配置预设”；
    ///   - 之后新建成同类型建筑时自动套用该预设（不需要手动复制设置）；
    ///   - 也可对已有建筑“套用默认配置预设”或“清除该类型预设”。
    /// 实现方式：捕获源建筑上参与复制设置的组件字段 + TreeFilterable 过滤清单 + 冷库目标温度；
    /// 套用时用一个不激活的临时 GameObject 作为“假源建筑”，把快照填进同类型组件，
    /// 再触发游戏原生的 CopySettings 事件，让各组件走自己的 OnCopySettings 逻辑（含全部副作用）。
    /// 预设保存在模组目录的 SNRocketBridge_Presets.txt，跨存档生效。
    /// </summary>
    internal sealed class BuildingPreset
    {
        public string PrefabId;
        public bool HasFilters;
        public List<string> FilterTags = new List<string>();
        public bool HasColdTemp;
        public float ColdTemp;
        // 组件类型全名 -> 字段名 -> 字段快照
        public readonly Dictionary<string, Dictionary<string, FieldSnapshot>> ComponentFields =
            new Dictionary<string, Dictionary<string, FieldSnapshot>>();
    }

    internal sealed class FieldSnapshot
    {
        public string TypeTag;
        public string Value;
        public FieldSnapshot(string typeTag, string value)
        {
            TypeTag = typeTag;
            Value = value;
        }
    }

    internal static class ConfigPresetManager
    {
        private const string PresetFileName = "SNRocketBridge_Presets.txt";
        private static readonly Dictionary<string, BuildingPreset> Presets = new Dictionary<string, BuildingPreset>();
        private static readonly Dictionary<string, Type> TypeCache = new Dictionary<string, Type>();
        private static bool loaded;

        private static string PresetFilePath
        {
            get
            {
                string dir = Path.GetDirectoryName(typeof(ConfigPresetManager).Assembly.Location);
                if (string.IsNullOrEmpty(dir)) dir = ".";
                return Path.Combine(dir, PresetFileName);
            }
        }

        // ---- 存取 ----

        private static void EnsureLoaded()
        {
            if (loaded) return;
            loaded = true;
            try
            {
                string path = PresetFilePath;
                if (!File.Exists(path)) return;
                string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                BuildingPreset current = null;
                foreach (string raw in lines)
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    string[] parts = line.Split('|');
                    if (parts.Length < 2) continue;
                    try
                    {
                        switch (parts[0])
                        {
                            case "P":
                                current = new BuildingPreset { PrefabId = Decode(parts[1]) };
                                Presets[current.PrefabId] = current;
                                break;
                            case "F":
                                if (current != null)
                                {
                                    current.HasFilters = true;
                                    current.FilterTags.Add(Decode(parts[1]));
                                }
                                break;
                            case "C":
                                if (current != null && parts.Length >= 2)
                                {
                                    current.HasColdTemp = true;
                                    current.ColdTemp = float.Parse(Decode(parts[1]), CultureInfo.InvariantCulture);
                                }
                                break;
                            case "K":
                                if (current != null && parts.Length >= 5)
                                {
                                    string typeName = Decode(parts[1]);
                                    string fieldName = Decode(parts[2]);
                                    string typeTag = parts[3];
                                    string value = parts[4];
                                    Dictionary<string, FieldSnapshot> fields;
                                    if (!current.ComponentFields.TryGetValue(typeName, out fields))
                                    {
                                        fields = new Dictionary<string, FieldSnapshot>();
                                        current.ComponentFields[typeName] = fields;
                                    }
                                    fields[fieldName] = new FieldSnapshot(typeTag, value);
                                }
                                break;
                        }
                    }
                    catch
                    {
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SNRocketBridge] load presets failed: " + e.Message);
            }
        }

        private static void SaveAll()
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("# SNRocketBridge building config presets (auto-generated)");
                foreach (BuildingPreset p in Presets.Values)
                {
                    sb.Append("P|").Append(Encode(p.PrefabId)).AppendLine();
                    if (p.HasFilters)
                    {
                        for (int i = 0; i < p.FilterTags.Count; i++)
                        {
                            sb.Append("F|").Append(Encode(p.FilterTags[i])).AppendLine();
                        }
                    }
                    if (p.HasColdTemp)
                    {
                        sb.Append("C|").Append(p.ColdTemp.ToString("R", CultureInfo.InvariantCulture)).AppendLine();
                    }
                    foreach (KeyValuePair<string, Dictionary<string, FieldSnapshot>> comp in p.ComponentFields)
                    {
                        foreach (KeyValuePair<string, FieldSnapshot> f in comp.Value)
                        {
                            sb.Append("K|").Append(Encode(comp.Key)).Append('|')
                              .Append(Encode(f.Key)).Append('|')
                              .Append(f.Value.TypeTag).Append('|')
                              .Append(f.Value.Value).AppendLine();
                        }
                    }
                }
                string path = PresetFilePath;
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SNRocketBridge] save presets failed: " + e.Message);
            }
        }

        private static string Encode(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(s));
        }

        private static string Decode(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            try
            {
                return Encoding.UTF8.GetString(Convert.FromBase64String(s));
            }
            catch
            {
                return s;
            }
        }

        // ---- 外部入口 ----

        public static bool HasPreset(GameObject go)
        {
            if (go == null) return false;
            KPrefabID kp = go.GetComponent<KPrefabID>();
            if (kp == null) return false;
            EnsureLoaded();
            return Presets.ContainsKey(kp.PrefabID().Name);
        }

        public static bool HasPreset(string prefabId)
        {
            EnsureLoaded();
            return prefabId != null && Presets.ContainsKey(prefabId);
        }

        public static bool IsSupportedBuilding(GameObject go)
        {
            if (go == null) return false;
            Component[] comps = go.GetComponents<Component>();
            for (int i = 0; i < comps.Length; i++)
            {
                Component c = comps[i];
                if (c == null) continue;
                Type t = c.GetType();
                string ns = t.Namespace;
                if (!string.IsNullOrEmpty(ns) && (ns.StartsWith("StorageNetwork") || ns.StartsWith("SNOutputPortSupply")))
                {
                    return true;
                }
            }
            return false;
        }

        public static void CaptureFromBuilding(GameObject go)
        {
            if (go == null) return;
            try
            {
                EnsureLoaded();
                KPrefabID kp = go.GetComponent<KPrefabID>();
                if (kp == null) return;
                string prefabId = kp.PrefabID().Name;
                BuildingPreset preset = new BuildingPreset { PrefabId = prefabId };

                TreeFilterable tf = go.GetComponent<TreeFilterable>();
                if (tf != null)
                {
                    preset.HasFilters = true;
                    HashSet<Tag> accepted = tf.AcceptedTags;
                    if (accepted != null)
                    {
                        foreach (Tag t in accepted)
                        {
                            if (t != Tag.Invalid) preset.FilterTags.Add(t.Name);
                        }
                    }
                }

                // 冷库目标温度（属性，非组件复制事件的一部分）
                Component cooling = FindComponentByTypeName(go, "StorageNetworkColdStorageCooling");
                if (cooling != null)
                {
                    PropertyInfo tempProp = cooling.GetType().GetProperty("TargetTemperature", BindingFlags.Instance | BindingFlags.Public);
                    if (tempProp != null && tempProp.CanRead && tempProp.CanWrite)
                    {
                        preset.HasColdTemp = true;
                        preset.ColdTemp = Convert.ToSingle(tempProp.GetValue(cooling, null), CultureInfo.InvariantCulture);
                    }
                }

                // 参与 CopySettings 的组件字段快照（只抓简单值类型/字符串）
                Component[] comps = go.GetComponents<Component>();
                for (int i = 0; i < comps.Length; i++)
                {
                    Component comp = comps[i];
                    if (comp == null) continue;
                    Type t = comp.GetType();
                    if (!IsCopySettingsComponent(t)) continue;
                    Dictionary<string, FieldSnapshot> fields = CaptureSimpleFields(comp, t);
                    if (fields.Count > 0)
                    {
                        preset.ComponentFields[t.FullName] = fields;
                    }
                }

                Presets[prefabId] = preset;
                SaveAll();
                string name = GetDisplayName(go);
                Debug.Log("[SNRocketBridge] preset saved for prefab '" + prefabId + "' (" + name + "): filters=" + preset.FilterTags.Count + ", components=" + preset.ComponentFields.Count);
                Toast(go, "已保存默认蓝图：" + name);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SNRocketBridge] capture preset failed: " + e);
            }
        }

        public static void RemovePreset(GameObject go)
        {
            if (go == null) return;
            try
            {
                KPrefabID kp = go.GetComponent<KPrefabID>();
                if (kp == null) return;
                EnsureLoaded();
                string prefabId = kp.PrefabID().Name;
                if (Presets.Remove(prefabId))
                {
                    SaveAll();
                    Debug.Log("[SNRocketBridge] preset removed for prefab '" + prefabId + "'");
                    Toast(go, "已清除该类型默认蓝图");
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SNRocketBridge] remove preset failed: " + e.Message);
            }
        }

        public static bool ApplyPresetToExisting(GameObject go)
        {
            if (go == null) return false;
            EnsureLoaded();
            KPrefabID kp = go.GetComponent<KPrefabID>();
            if (kp == null) return false;
            BuildingPreset preset;
            if (!Presets.TryGetValue(kp.PrefabID().Name, out preset)) return false;
            bool ok = ApplyPreset(go, preset);
            if (ok)
            {
                Debug.Log("[SNRocketBridge] preset applied manually to " + GetDisplayName(go));
                Toast(go, "已套用默认蓝图");
            }
            return ok;
        }

        // 新建建筑（BuildingDef.Build 返回后）自动套用
        public static void AutoApplyNow(GameObject go)
        {
            if (go == null) return;
            try
            {
                if (go.GetComponent<SNPresetAppliedTag>() != null) return;
                if (go.GetComponent<CopyBuildingSettings>() == null && go.GetComponent<TreeFilterable>() == null) return;
                KPrefabID kp = go.GetComponent<KPrefabID>();
                if (kp == null) return;
                EnsureLoaded();
                BuildingPreset preset;
                if (!Presets.TryGetValue(kp.PrefabID().Name, out preset)) return;
                // 只有真正“带配置”的建筑才套（至少有一个可复制组件或过滤清单或冷库温度）
                if (!preset.HasFilters && !preset.HasColdTemp && preset.ComponentFields.Count == 0) return;
                if (ApplyPreset(go, preset))
                {
                    go.AddOrGet<SNPresetAppliedTag>();
                    Debug.Log("[SNRocketBridge] preset auto-applied to newly built " + GetDisplayName(go) + " (" + preset.PrefabId + ")");
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SNRocketBridge] auto apply preset failed: " + e);
            }
        }

        public static void ScheduleAutoApply(GameObject builtGo)
        {
            if (builtGo == null) return;
            try
            {
                if (builtGo.GetComponent<SNPresetAppliedTag>() != null) return;
                if (builtGo.GetComponent<SNPresetApplier>() != null) return;
                if (builtGo.GetComponent<CopyBuildingSettings>() == null && builtGo.GetComponent<TreeFilterable>() == null) return;
                if (!IsSupportedBuilding(builtGo)) return;
                KPrefabID kp = builtGo.GetComponent<KPrefabID>();
                if (kp == null) return;
                EnsureLoaded();
                if (!Presets.ContainsKey(kp.PrefabID().Name)) return;
                SNPresetApplier applier = builtGo.AddComponent<SNPresetApplier>();
                applier.target = builtGo;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SNRocketBridge] schedule preset apply failed: " + e.Message);
            }
        }

        // ---- 套用核心 ----

        private static bool ApplyPreset(GameObject target, BuildingPreset preset)
        {
            if (target == null || preset == null) return false;
            GameObject fake = null;
            try
            {
                // 假源建筑：保持 inactive，避免 Awake/OnPrefabInit/OnSpawn 触发任何游戏逻辑
                fake = new GameObject("SNPreset_FakeSource");
                fake.SetActive(false);

                if (preset.HasFilters)
                {
                    TreeFilterable fakeTf = fake.AddComponent<TreeFilterable>();
                    HashSet<Tag> tags = new HashSet<Tag>();
                    for (int i = 0; i < preset.FilterTags.Count; i++)
                    {
                        string name = preset.FilterTags[i];
                        if (!string.IsNullOrEmpty(name)) tags.Add(new Tag(name));
                    }
                    FieldInfo acceptedField = typeof(TreeFilterable).GetField("acceptedTagSet", BindingFlags.Instance | BindingFlags.NonPublic);
                    if (acceptedField != null) acceptedField.SetValue(fakeTf, tags);
                    FieldInfo forbiddenField = typeof(TreeFilterable).GetField("ForbiddenTags", BindingFlags.Instance | BindingFlags.Public);
                    if (forbiddenField != null) forbiddenField.SetValue(fakeTf, new HashSet<Tag>());
                    fakeTf.copySettingsEnabled = true;
                }

                foreach (KeyValuePair<string, Dictionary<string, FieldSnapshot>> compEntry in preset.ComponentFields)
                {
                    Type compType = ResolveType(compEntry.Key);
                    if (compType == null) continue;
                    Component fakeComp;
                    try
                    {
                        fakeComp = fake.AddComponent(compType);
                    }
                    catch
                    {
                        continue;
                    }
                    if (fakeComp == null) continue;
                    foreach (KeyValuePair<string, FieldSnapshot> f in compEntry.Value)
                    {
                        FieldInfo fi = compType.GetField(f.Key, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (fi == null || fi.IsInitOnly || fi.IsLiteral) continue;
                        object parsed;
                        if (TryParseValue(fi.FieldType, f.Value.TypeTag, f.Value.Value, out parsed))
                        {
                            try { fi.SetValue(fakeComp, parsed); } catch { }
                        }
                    }
                }

                // 触发目标建筑的原生 CopySettings 事件，让各组件按自己的 OnCopySettings 逻辑处理
                KPrefabID targetKp = target.GetComponent<KPrefabID>();
                if (targetKp != null)
                {
                    targetKp.Trigger((int)GameHashes.CopySettings, fake);
                }

                // 过滤清单：StorageNetwork 的建筑把 TreeFilterable.copySettingsEnabled 关了（改用自家 CopyFilters），
                // 所以 TreeFilterable 的原生复制事件不会生效；这里直接对目标任务写过滤清单，并标记为“用户已配置”。
                if (preset.HasFilters)
                {
                    TreeFilterable targetTf = target.GetComponent<TreeFilterable>();
                    if (targetTf != null)
                    {
                        HashSet<Tag> tags = new HashSet<Tag>();
                        for (int i = 0; i < preset.FilterTags.Count; i++)
                        {
                            string name = preset.FilterTags[i];
                            if (!string.IsNullOrEmpty(name)) tags.Add(new Tag(name));
                        }
                        try { targetTf.UpdateFilters(tags); } catch { }
                        try { MarkStorageNetworkFilterUserConfigured(targetTf); } catch { }
                    }
                }

                // 冷库目标温度（不依赖 StorageNetworkServerCopySettings 的源存储校验）
                if (preset.HasColdTemp)
                {
                    Component targetCooling = FindComponentByTypeName(target, "StorageNetworkColdStorageCooling");
                    if (targetCooling != null)
                    {
                        PropertyInfo tempProp = targetCooling.GetType().GetProperty("TargetTemperature", BindingFlags.Instance | BindingFlags.Public);
                        if (tempProp != null && tempProp.CanWrite)
                        {
                            try { tempProp.SetValue(targetCooling, preset.ColdTemp, null); } catch { }
                        }
                    }
                }

                // 人力材料输出端口：原生 CopySettings 只复制开关/速率，过滤清单已经被 TreeFilterable 的事件复制；
                // 这里补上“过滤已初始化”标记并重算手动取消勾选清单，避免首次 Sim 被默认全选覆盖。
                Component manualPort = FindComponentByTypeName(target, "SNManualMaterialPort");
                if (manualPort != null)
                {
                    Type mpType = manualPort.GetType();
                    FieldInfo rif = mpType.GetField("ResourceFilterInitialized", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (rif != null) rif.SetValue(manualPort, true);
                    MethodInfo onChanged = mpType.GetMethod("OnTreeFilterChanged", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (onChanged != null && preset.HasFilters)
                    {
                        HashSet<Tag> tags = new HashSet<Tag>();
                        for (int i = 0; i < preset.FilterTags.Count; i++)
                        {
                            string name = preset.FilterTags[i];
                            if (!string.IsNullOrEmpty(name)) tags.Add(new Tag(name));
                        }
                        try { onChanged.Invoke(manualPort, new object[] { tags }); } catch { }
                    }
                }

                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SNRocketBridge] apply preset failed: " + e);
                return false;
            }
            finally
            {
                if (fake != null)
                {
                    try { UnityEngine.Object.Destroy(fake); } catch { }
                }
            }
        }

        // ---- 捕获辅助 ----

        private static bool IsCopySettingsComponent(Type t)
        {
            if (t == null) return false;
            string ns = t.Namespace;
            if (string.IsNullOrEmpty(ns)) return false;
            if (!ns.StartsWith("StorageNetwork") && !ns.StartsWith("SNOutputPortSupply")) return false;
            return t.GetMethod("OnCopySettings", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(object) }, null) != null;
        }

        private static Dictionary<string, FieldSnapshot> CaptureSimpleFields(Component comp, Type t)
        {
            Dictionary<string, FieldSnapshot> result = new Dictionary<string, FieldSnapshot>();
            FieldInfo[] fields = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            for (int i = 0; i < fields.Length; i++)
            {
                FieldInfo fi = fields[i];
                if (fi.IsStatic || fi.IsInitOnly || fi.IsLiteral) continue;
                string tag;
                if (!TryGetSimpleTypeTag(fi.FieldType, out tag)) continue;
                object v;
                try { v = fi.GetValue(comp); } catch { continue; }
                if (v == null && tag != "string") continue;
                result[fi.Name] = new FieldSnapshot(tag, FormatValue(tag, v));
            }
            return result;
        }

        private static bool TryGetSimpleTypeTag(Type ft, out string tag)
        {
            tag = null;
            if (ft == typeof(bool)) { tag = "bool"; return true; }
            if (ft == typeof(int)) { tag = "int"; return true; }
            if (ft == typeof(float)) { tag = "float"; return true; }
            if (ft == typeof(double)) { tag = "double"; return true; }
            if (ft == typeof(long)) { tag = "long"; return true; }
            if (ft == typeof(byte)) { tag = "byte"; return true; }
            if (ft == typeof(uint)) { tag = "uint"; return true; }
            if (ft == typeof(string)) { tag = "string"; return true; }
            if (ft.IsEnum) { tag = "enum"; return true; }
            return false;
        }

        private static string FormatValue(string tag, object v)
        {
            if (tag == "string") return Encode(v as string);
            if (tag == "bool") return ((bool)v) ? "1" : "0";
            if (tag == "float") return ((float)v).ToString("R", CultureInfo.InvariantCulture);
            if (tag == "double") return ((double)v).ToString("R", CultureInfo.InvariantCulture);
            if (tag == "enum") return v.ToString();
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        private static bool TryParseValue(Type ft, string tag, string s, out object result)
        {
            result = null;
            try
            {
                switch (tag)
                {
                    case "bool": result = s == "1" || string.Equals(s, "true", StringComparison.OrdinalIgnoreCase); return true;
                    case "int": result = int.Parse(s, CultureInfo.InvariantCulture); return true;
                    case "float": result = float.Parse(s, CultureInfo.InvariantCulture); return true;
                    case "double": result = double.Parse(s, CultureInfo.InvariantCulture); return true;
                    case "long": result = long.Parse(s, CultureInfo.InvariantCulture); return true;
                    case "byte": result = byte.Parse(s, CultureInfo.InvariantCulture); return true;
                    case "uint": result = uint.Parse(s, CultureInfo.InvariantCulture); return true;
                    case "string": result = Decode(s); return true;
                    case "enum":
                        if (ft.IsEnum) { result = Enum.Parse(ft, s); return true; }
                        return false;
                    default:
                        return false;
                }
            }
            catch
            {
                return false;
            }
        }

        private static Type ResolveType(string fullName)
        {
            Type cached;
            if (TypeCache.TryGetValue(fullName, out cached)) return cached;
            Type found = AccessTools.TypeByName(fullName);
            if (found == null)
            {
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try
                    {
                        found = asm.GetType(fullName, false);
                    }
                    catch
                    {
                        found = null;
                    }
                    if (found != null) break;
                }
            }
            TypeCache[fullName] = found;
            return found;
        }

        private static void MarkStorageNetworkFilterUserConfigured(TreeFilterable tf)
        {
            if (tf == null) return;
            Type stateType = ResolveType("StorageNetwork.Components.StorageNetworkFilterState");
            if (stateType == null) return;
            MethodInfo ensure = stateType.GetMethod("Ensure", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(TreeFilterable) }, null);
            if (ensure == null) return;
            object state = ensure.Invoke(null, new object[] { tf });
            if (state == null) return;
            MethodInfo mark = stateType.GetMethod("MarkUserConfigured", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (mark != null) mark.Invoke(state, null);
        }

        private static Component FindComponentByTypeName(GameObject go, string simpleTypeName)
        {
            if (go == null) return null;
            Component[] comps = go.GetComponents<Component>();
            for (int i = 0; i < comps.Length; i++)
            {
                if (comps[i] != null && comps[i].GetType().Name == simpleTypeName) return comps[i];
            }
            return null;
        }

        private static string GetDisplayName(GameObject go)
        {
            if (go == null) return "";
            KSelectable sel = go.GetComponent<KSelectable>();
            if (sel != null)
            {
                string n = sel.GetProperName();
                if (!string.IsNullOrEmpty(n)) return n;
            }
            return go.name;
        }

        private static void Toast(GameObject go, string text)
        {
            try
            {
                if (PopFXManager.Instance != null && go != null)
                {
                    PopFXManager.Instance.SpawnFX(PopFXManager.Instance.sprite_Plus, text, go.transform, new Vector3(0f, 0.5f, 0f));
                }
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 新建建筑后延迟一帧再套用预设（等所有组件的 OnSpawn 完成后再触发 CopySettings）。
    /// </summary>
    public sealed class SNPresetApplier : KMonoBehaviour
    {
        public GameObject target;
        private int frames;

        private void Update()
        {
            frames++;
            if (frames < 2) return;
            GameObject go = target != null ? target : gameObject;
            Destroy(this);
            ConfigPresetManager.AutoApplyNow(go);
        }
    }

    /// <summary>已套用过默认预设的标记，避免同一次建造流程（多个 Build 重载）重复套用。</summary>
    public sealed class SNPresetAppliedTag : KMonoBehaviour
    {
    }
}
