using HarmonyLib;
using StorageNetwork.Services;
using UnityEngine;

namespace StorageNetwork.Patches
{
    /// <summary>
    /// 兜底拦截：无论哪条路径（其它模组直接调用 Storage.Store、面板拖放、读档残留等）把机器人 /
    /// 复制人 / 生物存进储存网络容器，都在存入之后立刻弹回世界，避免它们卡死在没有筛选条目的容器里。
    /// 这里不在 Store 上直接拒绝，是因为 Storage.Transfer 会先从源移除再 Store，直接拒绝会丢物品。
    /// </summary>
    public static class StorageNetworkEntityGuardPatch
    {
        [HarmonyPatch(typeof(Storage), nameof(Storage.Store))]
        public static class StorageStorePatch
        {
            public static void Postfix(Storage __instance, GameObject go, bool is_deserializing)
            {
                if (is_deserializing || __instance == null || go == null)
                {
                    return;
                }

                if (!StorageNetworkEntityGuard.IsBlockedEntity(go))
                {
                    return;
                }

                if (!StorageNetworkEntityGuard.IsGuardedNetworkStorage(__instance))
                {
                    return;
                }

                try
                {
                    __instance.Drop(go, true);
                }
                catch (System.Exception)
                {
                    // 弹出失败时保持原状，交由后台清理器重试。
                }
            }
        }
    }
}
