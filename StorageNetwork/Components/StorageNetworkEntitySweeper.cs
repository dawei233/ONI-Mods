using System.Collections.Generic;
using StorageNetwork.Core;
using StorageNetwork.Services;

namespace StorageNetwork.Components
{
    /// <summary>
    /// 定期清理已经卡在储存网络服务器 / 端口缓存里的活体实体（飞寻机等机器人、复制人、生物）。
    /// 读档时 Storage.Store 走的是 is_deserializing 分支不会被即时拦截，这里负责兜底。
    /// </summary>
    internal sealed class StorageNetworkEntitySweeper : KMonoBehaviour, ISim4000ms
    {
        public void Sim4000ms(float dt)
        {
            IReadOnlyCollection<Storage> storages = StorageSceneRegistry.GetCollectableStoragesForWorld(-1, true);
            if (storages == null || storages.Count == 0)
            {
                return;
            }

            foreach (Storage storage in storages)
            {
                if (storage == null || storage.items == null || storage.items.Count == 0)
                {
                    continue;
                }

                StorageNetworkEntityGuard.EjectBlockedEntities(storage);
            }
        }
    }
}
