using System.Collections.Generic;
using System;
using KSerialization;
using StorageNetwork.Core;
using StorageNetwork.ProductionOrders;
using StorageNetwork.Services;
using UnityEngine;
using Loc = StorageNetwork.STRINGS;

namespace StorageNetwork.Components
{
    /// <summary>
    /// 生产建筑材料请求与成品入网组件。挂在 ComplexFabricator 上，按队列从储存网络调拨材料。
    /// </summary>
    public sealed partial class StorageNetworkMaterialRequester : KMonoBehaviour, ISim1000ms
    {
        private const float EmptyOutputRetrySeconds = 5f;

        public enum RequestMode
        {
            SearchNetwork = 0,
            SpecificStorage = 1
        }

        public enum OutputStoreMode
        {
            AutoNetwork = 0,
            SpecificStorage = 1
        }

        [Serialize]
        public bool RequestEnabled;

        [Serialize]
        public int Mode;

        [Serialize]
        public int SourceStorageInstanceId = KPrefabID.InvalidInstanceID;

        [Serialize]
        public bool LimitEnabled;

        [Serialize]
        public float LimitKg = Config.Instance.DefaultMaterialRequestLimitKg;

        [Serialize]
        public float RequestedKg;

        [Serialize]
        public bool OutputStoreEnabled;

        [Serialize]
        public int OutputStoreModeValue;

        [Serialize]
        public int OutputStorageInstanceId = KPrefabID.InvalidInstanceID;

        [MyCmpGet]
        private ComplexFabricator fabricator;

        private static StatusItem materialRequestStatusItem;
        private Guid materialRequestStatusHandle = Guid.Empty;
        private float requestCooldown;
        private readonly StorageNetworkPortRequestWake materialRequestWake = new StorageNetworkPortRequestWake();
        private readonly List<Tag> materialRequestWakeTags = new List<Tag>();
        private readonly StorageNetworkPortRequestWake outputRequestWake = new StorageNetworkPortRequestWake();
        private float outputStoreCooldown;
        private string lastStatus;
        private string lastOutputStatus;
        private readonly HashSet<Tag> lastRecipeResultTags = new HashSet<Tag>();
        private readonly HashSet<Tag> currentRecipeResultTagBuffer = new HashSet<Tag>();
        private readonly HashSet<Tag> knownRecipeResultTags = new HashSet<Tag>();
        private readonly HashSet<Storage> fabricatorStorageExclusions = new HashSet<Storage>();
        private readonly List<Storage> sourceStorageBuffer = new List<Storage>();
        private readonly List<ComplexRecipe> queuedRecipeBuffer = new List<ComplexRecipe>();
        private readonly List<GameObject> producedOutputBuffer = new List<GameObject>();
        private readonly Tag[] sourceWantedTagBuffer = new Tag[1];
        private readonly QueuedRecipeComparer queuedRecipeComparer = new QueuedRecipeComparer();
        private bool knownRecipeResultTagsBuilt;
        // 材料请求配方回退：为缺料卡住的配方囤在进料栏里的固体材料退回网络、改用下一条能凑齐原料的排队配方。
        private readonly List<ComplexRecipe> recipeCandidateBuffer = new List<ComplexRecipe>(8);
        private readonly List<Storage> materialAvailabilitySourceBuffer = new List<Storage>();
        private readonly Dictionary<Tag, float> materialNetworkAvailabilityUnits = new Dictionary<Tag, float>();
        private readonly List<GameObject> materialReleaseBuffer = new List<GameObject>();
        private string activeRecipeId;
        private string blockedRecipeId;

        public string LastStatus => lastStatus;
        public string LastOutputStatus => lastOutputStatus;

        /// <summary>
        /// 当前材料请求模式，封装序列化 int，避免 UI 直接处理魔法数字。
        /// </summary>
        public RequestMode CurrentMode
        {
            get => (RequestMode)Mathf.Clamp(Mode, 0, 1);
            set => Mode = (int)value;
        }

        /// <summary>
        /// 当前成品入网模式，封装序列化 int，避免 UI 直接处理魔法数字。
        /// </summary>
        public OutputStoreMode CurrentOutputStoreMode
        {
            get => (OutputStoreMode)Mathf.Clamp(OutputStoreModeValue, 0, 1);
            set => OutputStoreModeValue = (int)value;
        }

        public void Sim1000ms(float dt)
        {
            EnsureFabricator();
            if (fabricator == null)
            {
                lastStatus = string.Empty;
                lastOutputStatus = string.Empty;
                outputStoreCooldown = 0f;
                RemoveMaterialRequestStatus();
                return;
            }

            StoreOutputsToNetwork();

            if (!RequestEnabled || fabricator.inStorage == null)
            {
                activeRecipeId = null;
                blockedRecipeId = null;
                materialRequestWake.Reset();
                RemoveMaterialRequestStatus();
                return;
            }

            ComplexRecipe recipe = GetRecipeToRequest();
            if (recipe == null || recipe.ingredients == null)
            {
                activeRecipeId = null;
                blockedRecipeId = null;
                lastStatus = Loc.Get(Loc.UI.STORAGE_NETWORK.MATERIAL_STATUS_NO_QUEUE);
                requestCooldown = Config.Instance.MaterialRequestRetryCooldownSeconds;
                RemoveMaterialRequestStatus();
                return;
            }

            if (!string.Equals(activeRecipeId, recipe.id, StringComparison.Ordinal))
            {
                activeRecipeId = recipe.id;
                blockedRecipeId = null;
                requestCooldown = 0f;
                materialRequestWake.Reset();
            }

            RefreshMaterialRequestStatus();

            // 非订单中心制造台：按“网络里能否真的凑齐至少一批原料”来校验当前选中的配方；
            // 当前配方缺料（例如炼钢缺精炼碳）时已在 GetRecipeToRequest 里改选下一条可做的排队配方，
            // 这里只负责报告缺料状态、不拉半截材料，并把卡住配方囤在进料栏里的材料退回网络。
            if (!(fabricator is StorageNetworkOrderProductionCenterFabricator))
            {
                if (!IsRecipeSuppliable(recipe))
                {
                    blockedRecipeId = recipe.id;
                    Tag shortageTag = FindRecipeShortageTag(recipe);
                    lastStatus = shortageTag != Tag.Invalid
                        ? string.Format(Loc.Get(Loc.UI.STORAGE_NETWORK.MATERIAL_STATUS_MISSING_SOURCE), GetTagDisplayName(shortageTag))
                        : Loc.Get(Loc.UI.STORAGE_NETWORK.MATERIAL_STATUS_NO_QUEUE);
                    requestCooldown = Config.Instance.MaterialRequestRetryCooldownSeconds;
                    return;
                }

                if (string.Equals(blockedRecipeId, recipe.id, StringComparison.Ordinal))
                {
                    blockedRecipeId = null;
                    requestCooldown = 0f;
                    materialRequestWake.Reset();
                }

                ReleaseBlockedRecipeMaterials(recipe);
            }
            if (!materialRequestWake.IsWaiting && requestCooldown > 0f)
            {
                requestCooldown -= dt;
                return;
            }

            float remainingLimit = LimitEnabled ? Mathf.Max(0f, LimitKg - RequestedKg) : float.MaxValue;
            if (remainingLimit <= PICKUPABLETUNING.MINIMUM_PICKABLE_AMOUNT)
            {
                lastStatus = Loc.Get(Loc.UI.STORAGE_NETWORK.MATERIAL_STATUS_LIMIT_REACHED);
                requestCooldown = Config.Instance.MaterialRequestSuccessCooldownSeconds;
                return;
            }

            bool requestedAny = false;
            bool movedAny = false;
            materialRequestWakeTags.Clear();
            long requestSettings = recipe.GetHashCode();
            unchecked
            {
                requestSettings = requestSettings * 397 ^ Mode;
                requestSettings = requestSettings * 397 ^ remainingLimit.GetHashCode();
                foreach (ComplexRecipe.RecipeElement ingredient in recipe.ingredients)
                {
                    materialRequestWakeTags.Add(ingredient.material);
                    requestSettings = requestSettings * 397 ^ GetTargetIngredientAmount(recipe, ingredient).GetHashCode();
                }
            }
            int requestWorld = StorageNetworkWorldUtility.GetObjectWorldId(gameObject);
            Storage requestSource = CurrentMode == RequestMode.SpecificStorage ? ResolveSourceStorage() : null;
            if (!materialRequestWake.ShouldAttempt(fabricator.inStorage, requestWorld,
                    materialRequestWakeTags, requestSource, out _, requestSettings)) return;
            foreach (ComplexRecipe.RecipeElement ingredient in recipe.ingredients)
            {
                if (remainingLimit <= PICKUPABLETUNING.MINIMUM_PICKABLE_AMOUNT)
                {
                    break;
                }

                float targetAmount = GetTargetIngredientAmount(recipe, ingredient);
                float availableInBuilding = GetAmountAvailableInFabricator(ingredient.material);
                float missing = Mathf.Max(0f, targetAmount - availableInBuilding);
                if (missing <= PICKUPABLETUNING.MINIMUM_PICKABLE_AMOUNT)
                {
                    continue;
                }

                requestedAny = true;
                float moved = RequestIngredient(recipe, ingredient.material, missing, remainingLimit);
                if (moved <= PICKUPABLETUNING.MINIMUM_PICKABLE_AMOUNT)
                {
                    lastStatus = string.Format(Loc.Get(Loc.UI.STORAGE_NETWORK.MATERIAL_STATUS_MISSING_SOURCE), GetTagDisplayName(ingredient.material));
                    requestCooldown = Config.Instance.MaterialRequestRetryCooldownSeconds;
                    break;
                }

                movedAny = true;
                RequestedKg += moved;
                lastStatus = string.Format(Loc.Get(Loc.UI.STORAGE_NETWORK.MATERIAL_STATUS_REQUESTED), GameUtil.GetFormattedMass(moved), GetTagDisplayName(ingredient.material));
                remainingLimit -= moved;
            }

            if (!requestedAny)
            {
                lastStatus = Loc.Get(Loc.UI.STORAGE_NETWORK.MATERIAL_STATUS_SATISFIED);
                requestCooldown = Config.Instance.MaterialRequestSuccessCooldownSeconds;
            }
            else if (!movedAny && requestCooldown <= 0f)
            {
                requestCooldown = Config.Instance.MaterialRequestRetryCooldownSeconds;
            }
            materialRequestWake.RecordResult(!requestedAny || movedAny, requestWorld,
                materialRequestWakeTags, requestSource, requestSettings,
                Mathf.Max(5f, Config.Instance.MaterialRequestRetryCooldownSeconds));
        }

        /// <summary>
        /// 解析当前指定的材料来源箱子。
        /// </summary>
        public Storage ResolveSourceStorage()
        {
            if (SourceStorageInstanceId == KPrefabID.InvalidInstanceID)
            {
                return null;
            }

            int worldId = StorageNetworkWorldUtility.GetObjectWorldId(gameObject);
            return StorageSceneRegistry.TryGetReachableStorage(
                       SourceStorageInstanceId,
                       worldId,
                       out Storage storage) &&
                   IsUsableSourceForWorld(storage, worldId)
                ? storage
                : null;
        }

        /// <summary>
        /// 解析当前指定的成品入网目标箱子。
        /// </summary>
        public Storage ResolveOutputStorage()
        {
            if (OutputStorageInstanceId == KPrefabID.InvalidInstanceID)
            {
                return null;
            }

            int worldId = StorageNetworkWorldUtility.GetObjectWorldId(gameObject);
            return StorageSceneRegistry.TryGetReachableStorage(
                       OutputStorageInstanceId,
                       worldId,
                       out Storage storage) &&
                   StorageSceneRegistry.HasOnlineCoreInWorld(worldId) &&
                   StorageSceneRegistry.IsLive(storage) &&
                   StorageNetworkStorageRules.IsNetworkStorageTarget(storage) &&
                   StorageTargetSelector.IsStorageReachableFromWorld(storage, worldId)
                ? storage
                : null;
        }

        /// <summary>
        /// 设置固定材料来源箱子。
        /// </summary>
        public void SetSourceStorage(Storage storage)
        {
            SourceStorageInstanceId = GetStorageInstanceId(storage);
            CurrentMode = RequestMode.SpecificStorage;
        }

        /// <summary>
        /// 设置固定成品入网目标箱子。
        /// </summary>
        public void SetOutputStorage(Storage storage)
        {
            OutputStorageInstanceId = GetStorageInstanceId(storage);
            CurrentOutputStoreMode = OutputStoreMode.SpecificStorage;
        }

        /// <summary>
        /// 切换为自动寻找材料来源。
        /// </summary>
        public void UseAutomaticMaterialSource()
        {
            CurrentMode = RequestMode.SearchNetwork;
            SourceStorageInstanceId = KPrefabID.InvalidInstanceID;
        }

        /// <summary>
        /// 切换为自动寻找成品入网目标。
        /// </summary>
        public void UseAutomaticOutputStorage()
        {
            CurrentOutputStoreMode = OutputStoreMode.AutoNetwork;
            OutputStorageInstanceId = KPrefabID.InvalidInstanceID;
        }

        /// <summary>
        /// 获取当前已请求材料量，供 UI 展示。
        /// </summary>
        public float GetRequestedAmountForDisplay()
        {
            return RequestedKg;
        }

        /// <summary>
        /// 重置已请求材料计数。
        /// </summary>
        public void ResetRequestedAmount()
        {
            RequestedKg = 0f;
        }

        protected override void OnSpawn()
        {
            base.OnSpawn();
            EnsureFabricator();
            StorageNetworkRuntimeCatalog.RegisterMaterialRequester(fabricator, this);
            materialRequestWake.Bind(fabricator?.inStorage);
            outputRequestWake.Bind(fabricator?.outStorage);
        }

        protected override void OnCleanUp()
        {
            materialRequestWake.Dispose();
            outputRequestWake.Dispose();
            StorageNetworkRuntimeCatalog.UnregisterMaterialRequester(fabricator, this);
            RemoveMaterialRequestStatus();
            base.OnCleanUp();
        }

        private ComplexRecipe GetRecipeToRequest()
        {
            if (fabricator is StorageNetworkOrderProductionCenterFabricator)
            {
                return GetRecipeToRequestLegacy();
            }

            recipeCandidateBuffer.Clear();
            ComplexRecipe current = fabricator.CurrentWorkingOrder;
            if (current != null && NeedsAnyIngredient(current) && !recipeCandidateBuffer.Contains(current))
            {
                recipeCandidateBuffer.Add(current);
            }

            ComplexRecipe next = fabricator.NextOrder;
            if (next != null && NeedsAnyIngredient(next) && !recipeCandidateBuffer.Contains(next))
            {
                recipeCandidateBuffer.Add(next);
            }

            List<ComplexRecipe> queuedRecipes = queuedRecipeBuffer;
            queuedRecipes.Clear();
            foreach (ComplexRecipe recipe in fabricator.GetRecipes())
            {
                if (recipe != null && fabricator.IsRecipeQueued(recipe))
                {
                    queuedRecipes.Add(recipe);
                }
            }

            queuedRecipeComparer.Fabricator = fabricator;
            queuedRecipes.Sort(queuedRecipeComparer);
            for (int i = 0; i < queuedRecipes.Count; i++)
            {
                ComplexRecipe recipe = queuedRecipes[i];
                if (NeedsAnyIngredient(recipe) && !recipeCandidateBuffer.Contains(recipe))
                {
                    recipeCandidateBuffer.Add(recipe);
                }
            }

            if (recipeCandidateBuffer.Count == 0)
            {
                return null;
            }

            // 按原优先级（当前工作配方 → 下一配方 → 排队配方）找第一条“网络里确实能凑齐至少一批原料”的配方；
            // 炼钢缺精炼碳时可自动改用同样排队的炼铁，而不是一直卡在炼钢上报缺料。
            materialNetworkAvailabilityUnits.Clear();
            for (int i = 0; i < recipeCandidateBuffer.Count; i++)
            {
                if (IsRecipeSuppliable(recipeCandidateBuffer[i]))
                {
                    return recipeCandidateBuffer[i];
                }
            }

            // 全都没法凑齐时保留原第一候选（只用于显示缺什么材料，不再拉半截材料）。
            return recipeCandidateBuffer[0];
        }

        private ComplexRecipe GetRecipeToRequestLegacy()
        {
            if (fabricator.CurrentWorkingOrder != null && NeedsAnyIngredient(fabricator.CurrentWorkingOrder))
            {
                return fabricator.CurrentWorkingOrder;
            }

            if (fabricator.NextOrder != null && NeedsAnyIngredient(fabricator.NextOrder))
            {
                return fabricator.NextOrder;
            }

            List<ComplexRecipe> queuedRecipes = queuedRecipeBuffer;
            queuedRecipes.Clear();
            foreach (ComplexRecipe recipe in fabricator.GetRecipes())
            {
                if (recipe != null && fabricator.IsRecipeQueued(recipe))
                {
                    queuedRecipes.Add(recipe);
                }
            }

            queuedRecipeComparer.Fabricator = fabricator;
            queuedRecipes.Sort(queuedRecipeComparer);

            for (int i = 0; i < queuedRecipes.Count; i++)
            {
                ComplexRecipe recipe = queuedRecipes[i];
                if (NeedsAnyIngredient(recipe))
                {
                    return recipe;
                }
            }

            return null;
        }

        /// <summary>
        /// 该配方是否至少能凑齐“一批”原料：对每个原料，判断进料栏已有量 + 网络可用量是否达到单批需求。
        /// 只要求至少一批，不要求一次凑满全部批次目标，避免网络库存分批到达时被误判为缺料。
        /// </summary>
        private bool IsRecipeSuppliable(ComplexRecipe recipe)
        {
            if (recipe?.ingredients == null || fabricator?.inStorage == null)
            {
                return false;
            }

            foreach (ComplexRecipe.RecipeElement ingredient in recipe.ingredients)
            {
                if (ingredient.material == Tag.Invalid || ingredient.amount <= PICKUPABLETUNING.MINIMUM_PICKABLE_AMOUNT)
                {
                    continue;
                }

                float inStorage = GetMatchingAmountAvailable(fabricator.inStorage, ingredient.material);
                if (inStorage >= ingredient.amount - PICKUPABLETUNING.MINIMUM_PICKABLE_AMOUNT)
                {
                    continue;
                }

                float network = GetNetworkAvailableUnits(ingredient.material);
                if (inStorage + network < ingredient.amount - PICKUPABLETUNING.MINIMUM_PICKABLE_AMOUNT)
                {
                    return false;
                }
            }

            return true;
        }

        private Tag FindRecipeShortageTag(ComplexRecipe recipe)
        {
            if (recipe?.ingredients == null || fabricator?.inStorage == null)
            {
                return Tag.Invalid;
            }

            foreach (ComplexRecipe.RecipeElement ingredient in recipe.ingredients)
            {
                if (ingredient.material == Tag.Invalid || ingredient.amount <= PICKUPABLETUNING.MINIMUM_PICKABLE_AMOUNT)
                {
                    continue;
                }

                float inStorage = GetMatchingAmountAvailable(fabricator.inStorage, ingredient.material);
                if (inStorage >= ingredient.amount - PICKUPABLETUNING.MINIMUM_PICKABLE_AMOUNT)
                {
                    continue;
                }

                if (inStorage + GetNetworkAvailableUnits(ingredient.material) < ingredient.amount - PICKUPABLETUNING.MINIMUM_PICKABLE_AMOUNT)
                {
                    return ingredient.material;
                }
            }

            return Tag.Invalid;
        }

        private float GetNetworkAvailableUnits(Tag tag)
        {
            if (tag == Tag.Invalid)
            {
                return 0f;
            }

            float cached;
            if (materialNetworkAvailabilityUnits.TryGetValue(tag, out cached))
            {
                return cached;
            }

            float massPerUnit = GetMassPerUnit(tag);
            FillSourceStorages(tag, materialAvailabilitySourceBuffer);
            float mass = 0f;
            for (int i = 0; i < materialAvailabilitySourceBuffer.Count; i++)
            {
                Storage source = materialAvailabilitySourceBuffer[i];
                if (source != null)
                {
                    mass += GetMatchingMassAvailable(source, tag);
                }
            }

            float units = massPerUnit > 0f ? mass / massPerUnit : mass;
            materialNetworkAvailabilityUnits[tag] = units;
            return units;
        }

        private static bool MatchesRecipeIngredients(ComplexRecipe recipe, GameObject item)
        {
            if (recipe?.ingredients == null || item == null)
            {
                return false;
            }

            foreach (ComplexRecipe.RecipeElement ingredient in recipe.ingredients)
            {
                if (ingredient.material != Tag.Invalid && StorageItemUtility.MatchesStorageTag(item, ingredient.material))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 把进料栏（inStorage）里属于“已排队但目前凑不齐原料”的其它配方、且当前选中配方用不到的固体材料退回储存网络。
        /// 只动固体：金属精炼器的冷却液等液体（以及气体）留在建筑里，不动。
        /// </summary>
        private void ReleaseBlockedRecipeMaterials(ComplexRecipe selectedRecipe)
        {
            if (selectedRecipe == null || fabricator?.inStorage?.items == null)
            {
                return;
            }

            materialReleaseBuffer.Clear();
            List<GameObject> items = fabricator.inStorage.items;
            for (int i = 0; i < items.Count; i++)
            {
                GameObject item = items[i];
                if (item != null)
                {
                    materialReleaseBuffer.Add(item);
                }
            }

            if (materialReleaseBuffer.Count == 0)
            {
                return;
            }

            float releasedMassKg = 0f;
            ComplexRecipe[] recipes = fabricator.GetRecipes();
            for (int i = 0; i < materialReleaseBuffer.Count; i++)
            {
                GameObject item = materialReleaseBuffer[i];
                if (item == null || !fabricator.inStorage.items.Contains(item))
                {
                    continue;
                }

                PrimaryElement primaryElement = item.GetComponent<PrimaryElement>();
                if (primaryElement == null ||
                    primaryElement.Element == null ||
                    primaryElement.Mass <= PICKUPABLETUNING.MINIMUM_PICKABLE_AMOUNT ||
                    primaryElement.Element.IsLiquid ||
                    primaryElement.Element.IsGas)
                {
                    continue;
                }

                KPrefabID prefabId = item.GetComponent<KPrefabID>();
                if (prefabId == null)
                {
                    continue;
                }

                if (fabricator.keepAdditionalTag != Tag.Invalid && prefabId.HasTag(fabricator.keepAdditionalTag))
                {
                    continue;
                }

                if (MatchesRecipeIngredients(selectedRecipe, item))
                {
                    continue;
                }

                bool belongsToBlockedQueuedRecipe = false;
                bool belongsToSuppliableRecipe = false;
                for (int r = 0; r < recipes.Length; r++)
                {
                    ComplexRecipe other = recipes[r];
                    if (other == null || other.id == selectedRecipe.id)
                    {
                        continue;
                    }

                    if (!fabricator.IsRecipeQueued(other) || !MatchesRecipeIngredients(other, item))
                    {
                        continue;
                    }

                    if (IsRecipeSuppliable(other))
                    {
                        belongsToSuppliableRecipe = true;
                        break;
                    }

                    belongsToBlockedQueuedRecipe = true;
                }

                if (!belongsToBlockedQueuedRecipe || belongsToSuppliableRecipe)
                {
                    continue;
                }

                Pickupable pickupable = item.GetComponent<Pickupable>();
                if (pickupable != null && pickupable.ReservedAmount > 0.001f)
                {
                    continue;
                }

                StorageTransferResult result = NetworkStorageTransferService.TransferStoredItemToNetwork(
                    fabricator.inStorage,
                    item,
                    BuildSourceExclusions(),
                    null,
                    false,
                    null);
                releasedMassKg += result.MovedKg;
            }

            if (releasedMassKg > PICKUPABLETUNING.MINIMUM_PICKABLE_AMOUNT)
            {
                RequestedKg = Mathf.Max(0f, RequestedKg - releasedMassKg);
                fabricator.SetQueueDirty();
            }
        }

        private bool NeedsAnyIngredient(ComplexRecipe recipe)
        {
            if (recipe.ingredients == null)
            {
                return false;
            }

            int targetOrderCount = GetRequestOrderCount(recipe);
            if (targetOrderCount <= 0)
            {
                return false;
            }

            foreach (ComplexRecipe.RecipeElement ingredient in recipe.ingredients)
            {
                if (GetTargetIngredientAmount(recipe, ingredient) - GetAmountAvailableInFabricator(ingredient.material) > PICKUPABLETUNING.MINIMUM_PICKABLE_AMOUNT)
                {
                    return true;
                }
            }

            return false;
        }

        private float GetTargetIngredientAmount(ComplexRecipe recipe, ComplexRecipe.RecipeElement ingredient)
        {
            return ingredient.amount * GetRequestOrderCount(recipe);
        }

        private int GetRequestOrderCount(ComplexRecipe recipe)
        {
            if (recipe == null || fabricator == null)
            {
                return 1;
            }

            if (fabricator is StorageNetworkOrderProductionCenterFabricator orderCenter)
            {
                return orderCenter.GetTargetBatchCountForRecipe(recipe);
            }

            int count = 0;
            if (fabricator.IsRecipeQueued(recipe))
            {
                count = StorageNetworkFabricatorProgress.GetRecipeQueueCountSafe(fabricator, recipe);
                if (count == ComplexFabricator.QUEUE_INFINITE)
                {
                    count = Config.Instance.InfiniteQueueRequestBatchCount;
                }
            }

            if (StorageNetworkFabricatorProgress.IsWorkingOnRecipe(fabricator, recipe) || fabricator.NextOrder == recipe)
            {
                count = Mathf.Max(count, 1);
            }

            return Mathf.Clamp(count, 1, Config.Instance.MaxRequestBatchCount);
        }

        private float RequestIngredient(ComplexRecipe recipe, Tag tag, float amountUnits, float maximumMassKg)
        {
            float massPerUnit = GetMassPerUnit(tag);
            float allowedUnits = Mathf.Min(amountUnits, maximumMassKg / massPerUnit);
            float amount = allowedUnits * massPerUnit;
            float moved = 0f;
            if (CurrentMode == RequestMode.SearchNetwork)
            {
                moved += ProductionOrderService.RequestLeasedMaterial(fabricator, recipe, tag, amount, fabricator.inStorage);
            }

            FillSourceStorages(tag, sourceStorageBuffer);
            for (int sourceIndex = 0;
                 sourceIndex < sourceStorageBuffer.Count;
                 sourceIndex++)
            {
                Storage source = sourceStorageBuffer[sourceIndex];
                if (amount - moved <= PICKUPABLETUNING.MINIMUM_PICKABLE_AMOUNT)
                {
                    break;
                }

                int destinationWorldId = StorageNetworkWorldUtility.GetObjectWorldId(gameObject);
                if (!IsUsableSourceForWorld(source, destinationWorldId))
                {
                    continue;
                }

                float sourceAmount = GetMatchingMassAvailable(source, tag);
                if (sourceAmount <= PICKUPABLETUNING.MINIMUM_PICKABLE_AMOUNT)
                {
                    continue;
                }

                float transferAmount = Mathf.Min(amount - moved, sourceAmount, Mathf.Max(0f, fabricator.inStorage.RemainingCapacity()));
                if (transferAmount <= PICKUPABLETUNING.MINIMUM_PICKABLE_AMOUNT)
                {
                    break;
                }

                // Source membership, power and relay state can change after the indexed
                // enumeration. Revalidate immediately before the native storage mutation.
                if (!IsUsableSourceForWorld(source, destinationWorldId))
                {
                    continue;
                }

                float requestedUnits = transferAmount / massPerUnit;
                float transferredUnits = NetworkStorageTransferService.TransferMatchingItemUnitsFromStorage(source, fabricator.inStorage, tag, requestedUnits);
                moved += transferredUnits * massPerUnit;
            }

            return moved;
        }

        private void FillSourceStorages(Tag tag, List<Storage> result)
        {
            result.Clear();
            if (CurrentMode == RequestMode.SpecificStorage)
            {
                Storage source = ResolveSourceStorage();
                if (IsUsableSource(source, tag))
                {
                    result.Add(source);
                }

                return;
            }

            int worldId = StorageTargetSelector.GetObjectWorldId(gameObject);
            sourceWantedTagBuffer[0] = tag;
            StorageNetworkSourceIndexService.FillSourceStorages(
                worldId,
                includeReachableWorlds: true,
                sourceWantedTagBuffer,
                BuildSourceExclusions(),
                specificSource: null,
                result);
            for (int i = result.Count - 1; i >= 0; i--)
            {
                if (!IsUsableSource(result[i], tag))
                {
                    result.RemoveAt(i);
                }
            }
        }

        private bool IsUsableSource(Storage storage, Tag tag)
        {
            int worldId = StorageNetworkWorldUtility.GetObjectWorldId(gameObject);
            return IsUsableSourceForWorld(storage, worldId) &&
                   storage != fabricator.inStorage &&
                   storage != fabricator.buildStorage &&
                   storage != fabricator.outStorage &&
                   GetMatchingAmountAvailable(storage, tag) > PICKUPABLETUNING.MINIMUM_PICKABLE_AMOUNT;
        }

        private static bool IsUsableSourceForWorld(Storage storage, int destinationWorldId)
        {
            if (destinationWorldId < 0 ||
                !StorageSceneRegistry.HasOnlineCoreInWorld(destinationWorldId) ||
                !StorageSceneRegistry.IsLive(storage) ||
                !StorageTargetSelector.IsStorageReachableFromWorld(storage, destinationWorldId) ||
                !StorageNetworkStorageRules.IsServerStorage(storage) ||
                !StorageNetworkStorageRules.IsConnectedNetworkStorage(storage) ||
                StorageNetworkStorageRules.IsMinionStorage(storage) ||
                StorageNetworkStorageRules.IsProductionStorage(storage))
            {
                return false;
            }

            int sourceWorldId = StorageNetworkWorldUtility.GetObjectWorldId(storage.gameObject);
            return sourceWorldId >= 0 && StorageSceneRegistry.HasOnlineCoreInWorld(sourceWorldId);
        }

        private float GetAmountAvailableInFabricator(Tag tag)
        {
            if (fabricator is StorageNetworkOrderProductionCenterFabricator)
            {
                return GetMatchingAmountAvailable(fabricator.inStorage, tag);
            }

            return GetMatchingAmountAvailable(fabricator.inStorage, tag) +
                   GetMatchingAmountAvailable(fabricator.buildStorage, tag);
        }

        private static float GetMatchingAmountAvailable(Storage storage, Tag tag)
        {
            if (storage?.items == null || tag == Tag.Invalid)
            {
                return 0f;
            }

            float amount = 0f;
            foreach (GameObject item in storage.items)
            {
                if (item != null && StorageItemUtility.MatchesStorageTag(item, tag))
                {
                    PrimaryElement primaryElement = item.GetComponent<PrimaryElement>();
                    amount += primaryElement != null ? primaryElement.Units : 0f;
                }
            }

            return amount;
        }

        private static float GetMatchingMassAvailable(Storage storage, Tag tag)
        {
            if (storage?.items == null || tag == Tag.Invalid)
            {
                return 0f;
            }

            float amount = 0f;
            foreach (GameObject item in storage.items)
            {
                if (item != null && StorageItemUtility.MatchesStorageTag(item, tag))
                {
                    amount += StorageItemUtility.GetMass(item);
                }
            }

            return amount;
        }

        private static float GetMassPerUnit(Tag tag)
        {
            GameObject prefab = tag != Tag.Invalid ? Assets.GetPrefab(tag) : null;
            PrimaryElement primaryElement = prefab != null ? prefab.GetComponent<PrimaryElement>() : null;
            return primaryElement != null && primaryElement.MassPerUnit > 0f ? primaryElement.MassPerUnit : 1f;
        }

        private void EnsureFabricator()
        {
            if (fabricator == null)
            {
                fabricator = GetComponent<ComplexFabricator>();
            }
        }

        private sealed class QueuedRecipeComparer : IComparer<ComplexRecipe>
        {
            public ComplexFabricator Fabricator { get; set; }

            public int Compare(ComplexRecipe left, ComplexRecipe right)
            {
                bool leftInfinite =
                    StorageNetworkFabricatorProgress.GetRecipeQueueCountSafe(
                        Fabricator,
                        left) == ComplexFabricator.QUEUE_INFINITE;
                bool rightInfinite =
                    StorageNetworkFabricatorProgress.GetRecipeQueueCountSafe(
                        Fabricator,
                        right) == ComplexFabricator.QUEUE_INFINITE;
                int compare = rightInfinite.CompareTo(leftInfinite);
                return compare != 0
                    ? compare
                    : string.Compare(
                        left?.GetUIName(false),
                        right?.GetUIName(false),
                        StringComparison.CurrentCulture);
            }
        }

    }
}
