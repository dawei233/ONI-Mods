using System.Collections.Generic;
using StorageNetwork.Core;
using UnityEngine;

namespace StorageNetwork.Services
{
    /// <summary>
    /// 活体实体守卫。
    /// 机器人（飞寻机 / FixWing 各机型）、复制人和生物都是 Pickupable：飞寻机没电后带
    /// NoElectroBank 标签，复制人可以把它抱起来，于是有机会被搬进服务器或端口缓存。
    /// 但它们不属于任何筛选分类，筛选界面里根本没有条目，一旦存进去就再也拿不出来。
    /// 这里在所有入库入口统一拒绝，并在发现已经卡在里面的实体时把它们弹回世界。
    /// </summary>
    internal static class StorageNetworkEntityGuard
    {
        /// <summary>
        /// 禁止进入储存网络的标签。全部是“活体”标记，蛋、袋装以外的普通物品不会命中。
        /// </summary>
        private static readonly Tag[] BlockedTags =
        {
            GameTags.Robot,
            GameTags.DupeBrain,
            GameTags.CreatureBrain,
            GameTags.Creature,
            GameTags.BaseMinion,
            GameTags.BagableCreature,
            GameTags.SwimmingCreature
        };

        private static readonly Dictionary<Tag, bool> BlockedPrefabTags = new Dictionary<Tag, bool>();
        private static readonly List<GameObject> EjectWorkspace = new List<GameObject>();

        /// <summary>
        /// 供 FilteredStorage 使用的禁止标签，避免复制人/机械臂把实体搬进服务器和端口缓存。
        /// </summary>
        public static Tag[] ForbiddenTags => BlockedTags;

        public static void ResetRuntimeState()
        {
            BlockedPrefabTags.Clear();
            EjectWorkspace.Clear();
        }

        public static bool IsBlockedEntity(GameObject item)
        {
            if (item == null)
            {
                return false;
            }

            KPrefabID prefabId = item.GetComponent<KPrefabID>();
            return prefabId != null && IsBlockedEntity(prefabId);
        }

        public static bool IsBlockedEntity(KPrefabID prefabId)
        {
            if (prefabId == null)
            {
                return false;
            }

            Tag prefabTag = prefabId.PrefabTag;
            if (prefabTag.IsValid && BlockedPrefabTags.TryGetValue(prefabTag, out bool cached))
            {
                return cached;
            }

            bool blocked = prefabId.HasAnyTags(BlockedTags) ||
                           prefabId.GetComponent<MinionIdentity>() != null;

            // 只缓存“已判定为实体”的结果：模组可能在运行期给实例加标签，缓存否定结果会漏判。
            if (blocked && prefabTag.IsValid)
            {
                BlockedPrefabTags[prefabTag] = true;
            }

            return blocked;
        }

        /// <summary>
        /// 判断 Storage 是否属于需要拦截实体的储存网络容器（服务器、端口缓存、已接入的普通储存）。
        /// 复制人随身储存和生产建筑内部储存不做处理。
        /// </summary>
        public static bool IsGuardedNetworkStorage(Storage storage)
        {
            if (storage == null)
            {
                return false;
            }

            if (StorageNetworkStorageRules.IsMinionStorage(storage) ||
                StorageNetworkStorageRules.IsProductionStorage(storage))
            {
                return false;
            }

            return StorageNetworkMembership.IsNetworkMember(storage.gameObject, out _);
        }

        /// <summary>
        /// 把已经卡在容器里的实体弹回世界，返回弹出数量。
        /// </summary>
        public static int EjectBlockedEntities(Storage storage)
        {
            if (storage == null || storage.items == null || storage.items.Count == 0)
            {
                return 0;
            }

            List<GameObject> items = storage.items;
            bool found = false;
            for (int index = 0; index < items.Count; index++)
            {
                GameObject item = items[index];
                if (item != null && IsBlockedEntity(item))
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                return 0;
            }

            EjectWorkspace.Clear();
            for (int index = 0; index < items.Count; index++)
            {
                GameObject item = items[index];
                if (item != null && IsBlockedEntity(item))
                {
                    EjectWorkspace.Add(item);
                }
            }

            int ejected = 0;
            for (int index = 0; index < EjectWorkspace.Count; index++)
            {
                GameObject item = EjectWorkspace[index];
                if (item == null)
                {
                    continue;
                }

                try
                {
                    if (storage.Drop(item, true) != null)
                    {
                        ejected++;
                    }
                }
                catch (System.Exception)
                {
                    // 弹出失败时保持原状，避免打断模拟。
                }
            }

            EjectWorkspace.Clear();
            return ejected;
        }
    }
}
