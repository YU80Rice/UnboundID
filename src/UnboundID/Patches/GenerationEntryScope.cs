using System;
using System.Reflection.Emit;
using SDG.Unturned;
using UnboundID.Carriers;
using UnboundID.Identity;
using UnboundID.Index;
using UnboundID.Resolution;

namespace UnboundID.Patches
{
    /// <summary>
    /// Shared plumbing for the generation-entry frames (task-17). Every entry opens a stack frame
    /// around its own body and closes it in a Harmony finalizer, so an exception in the vanilla
    /// method can never leave a frame behind. A frame carries the entry's referencer (a source key
    /// derived from the asset that referred to the id, or an exact record) and never a query result.
    /// </summary>
    internal static class GenEntryScope
    {
        internal const string SiteZombieLoot = "ZombieManager.dropLoot";
        internal const string SiteItemRespawn = "ItemManager.respawnItems";
        internal const string SiteItemGenerate = "ItemManager.generateItems";
        internal const string SiteCraft = "PlayerCrafting.HandleCraftRequestInternal";
        internal const string SiteVendorBuy = "VendorSellingItem.buy";
        internal const string SiteGiveAsset = "CommandGive.GiveAsset";
        internal const string SiteGiveItem = "CommandGive.giveItem";
        internal const string SiteAnimalLoot = "AnimalManager.dropLoot";
        internal const string SiteFarmHarvest = "InteractableFarm.ReceiveHarvestRequest";
        internal const string SiteCarepackage = "Carepackage.OnCollisionEnter";
        internal const string SiteObjectDrop = "InteractableObjectDropper.drop";
        internal const string SiteObjectRubble = "InteractableObjectRubble.updateRubble";
        internal const string SiteVehicleScrap = "InteractableVehicle.DropScrapItems";
        internal const string SiteItemSpawner = "ItemSpawner.Spawn";
        internal const string SiteNpcRandomReward = "NPCRandomItemReward.GrantReward";
        internal const string SiteNpcItemReward = "NPCItemReward.GrantReward";

        /// <summary>
        /// Field handle for the fallback path below; the compiled getter is the primary reader.
        /// </summary>
        private static readonly System.Reflection.FieldInfo FarmAssetField = FindFarmAssetField();

        /// <summary>
        /// InteractableFarm keeps its ItemFarmAsset in the private field farmAsset and exposes no getter.
        /// Classic reflection on that field forces the type initializer, which runs NetReflection (a Unity
        /// only dependency) before any of its registrations can complete. A dynamic method compiles to the
        /// same ldfld the game itself performs, with no initializer and no side effect.
        /// </summary>
        private static readonly Func<InteractableFarm, ItemFarmAsset> FarmAssetGetter = BuildFarmAssetGetter();

        /// <summary>
        /// InteractableVehicle keeps its VehicleAsset in the private field _asset. The type's static
        /// constructor touches UnityEngine.Shader.PropertyToID, a Unity ECall that only exists inside the
        /// player, so neither get_asset() nor classic reflection (which forces the type initializer) can be
        /// relied on. A dynamic method reading the very same field compiles to the same ldfld as the public
        /// getter, with no initializer and no side effect.
        /// </summary>
        private static readonly Func<InteractableVehicle, VehicleAsset> VehicleAssetGetter =
            BuildVehicleAssetGetter();

        private static readonly System.Reflection.FieldInfo VehicleAssetField = FindVehicleAssetField();

        /// <summary>
        /// Source key of an asset the entry already holds, by reference identity in the published
        /// snapshot first (exact) and by origin walk second (still the asset's own origin, never a
        /// query result). Returns null when neither can answer, in which case the frame opens with
        /// no referencer and the fallback is counted instead of guessed.
        /// </summary>
        internal static string ResolveReferencerSourceKey(Asset asset)
        {
            if (asset == null)
            {
                return null;
            }

            try
            {
                IdentityIndex index;
                LiveAssetSnapshot liveAssets;
                if (RuntimeIndexRegistry.TryGetSnapshot(out index, out liveAssets) && liveAssets != null)
                {
                    string sourceKey;
                    if (liveAssets.TryGetSourceKey(asset, out sourceKey) && !string.IsNullOrEmpty(sourceKey))
                    {
                        return sourceKey;
                    }
                }

                SourceKeyResult resolved = SourceKeyResolver.Resolve(asset);
                return string.IsNullOrEmpty(resolved.SourceKey) ? null : resolved.SourceKey;
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen referencer source resolve failed - " + exception.Message);
                return null;
            }
        }

        /// <summary>
        /// D7: a spawn table is taking part in the generation, so the numbers it yields belong to the
        /// table's own bundle. Called from the spawn-table selection hook while an item generation frame is
        /// already open; the frame is narrowed in place and stays narrowed for the rest of the entry,
        /// because the item is constructed from the bare number only after the table returned.
        /// Fail-closed: no frame, a non-ITEM target, or a table the published snapshot does not own leaves
        /// the frame untouched and the vanilla result standing.
        /// </summary>
        internal static void RefineFromSpawnTable(Asset spawnTableAsset)
        {
            try
            {
                // Counted, not guessed: every draw that passes through this hook lands in exactly one
                // bucket, so a live run can be reconciled against the frames actually narrowed.
                if (!AssetsFindContextScope.IsGenerationFrameActive)
                {
                    AssetsQueryInterceptor.RecordGenerationRefineSkippedNoFrame();
                    return;
                }

                if (!AssetsFindContextScope.IsGenerationFrameTargeting(EAssetType.ITEM))
                {
                    AssetsQueryInterceptor.RecordGenerationRefineSkippedNotItemTarget();
                    return;
                }

                if (spawnTableAsset == null)
                {
                    AssetsQueryInterceptor.RecordGenerationRefineSkippedTableUnknown();
                    return;
                }

                // Snapshot-only on purpose. The origin walk in ResolveReferencerSourceKey falls back to
                // "origin:unknown" for an asset the index never saw, which would narrow the frame onto a
                // bundle that owns nothing; a table the published snapshot does not own must leave the
                // frame alone so vanilla keeps winning.
                string sourceKey = ResolveSnapshotSourceKey(spawnTableAsset);
                if (string.IsNullOrEmpty(sourceKey))
                {
                    AssetsQueryInterceptor.RecordGenerationRefineSkippedTableUnknown();
                    return;
                }

                AssetsFindContextScope.RefineGenerationReferencer(sourceKey);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen spawn table refine failed - " + exception.Message);
            }
        }

        /// <summary>
        /// C-2: called before each item-table draw starts. Restores the current generation frame to the
        /// context the entry opened with, so a D7 refinement produced by the previous item's spawn table
        /// cannot leak into this item. Outside a generation frame, or when nothing was refined, this is
        /// a no-op; it never throws.
        /// </summary>
        internal static void RestoreBaseBeforeTableDraw()
        {
            try
            {
                AssetsFindContextScope.RestoreGenerationReferencerBase();
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen table draw restore failed - " + exception.Message);
            }
        }

        /// <summary>
        /// Source key of a spawn table the published snapshot actually maps, by reference identity only.
        /// Returns null for a table the index does not own, including a table whose origin walk would
        /// otherwise produce a placeholder key.
        /// </summary>
        private static string ResolveSnapshotSourceKey(Asset asset)
        {
            IdentityIndex index;
            LiveAssetSnapshot liveAssets;
            if (!RuntimeIndexRegistry.TryGetSnapshot(out index, out liveAssets) || liveAssets == null)
            {
                return null;
            }

            string sourceKey;
            if (!liveAssets.TryGetSourceKey(asset, out sourceKey))
            {
                return null;
            }

            return string.IsNullOrEmpty(sourceKey) ? null : sourceKey;
        }

        /// <summary>Opens a frame keyed on an asset the entry holds (record looked up by reference).</summary>
        internal static bool OpenFromAsset(Asset asset, string siteLabel)
        {
            try
            {
                return AssetsFindContextScope.BeginAssetFrame(asset, siteLabel);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen entry frame (asset) failed at " + siteLabel + " - " + exception.Message);
                return false;
            }
        }

        /// <summary>
        /// Opens a frame from a referencer source key, optionally narrowed by an exact record the
        /// entry derived from its own referencer fields. With neither, the frame still opens so the
        /// vanilla fallback is counted rather than guessed.
        /// </summary>
        internal static bool OpenFromReferencer(string sourceKey, IdentityRecord hint, string siteLabel)
        {
            try
            {
                ResolveContext context = null;
                if (!string.IsNullOrEmpty(sourceKey))
                {
                    context = new ResolveContext
                    {
                        CallerSourceKey = sourceKey,
                        Dependencies = AssetsQueryInterceptor.DefaultDependencyProvider
                    };
                }

                return AssetsFindContextScope.BeginGenerationFrame(context, hint, siteLabel);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen entry frame (referencer) failed at " + siteLabel + " - " + exception.Message);
                return false;
            }
        }

        /// <summary>
        /// Opens a frame for a map-driven entry (item respawn / generateItems / zombie loot). The
        /// referencer is the map itself: a workshop map uses workshop:&lt;publishedFileId&gt;; a local
        /// (non-workshop) map with a non-empty name uses origin:Map "&lt;name&gt;" (the same key as the
        /// index Map origin); null/empty-name/unreachable shapes open without a caller and keep the
        /// vanilla result, counted as fallback.
        /// </summary>
        internal static bool OpenFromMap(string siteLabel)
        {
            try
            {
                ResolveContext context = GenerationContext.TryBuildMapContext();
                return AssetsFindContextScope.BeginGenerationFrame(context, null, siteLabel);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen entry frame (map) failed at " + siteLabel + " - " + exception.Message);
                return false;
            }
        }

        /// <summary>
        /// /give with a bare legacy id has no referencer anywhere (giveItem only forwards a ushort to
        /// ItemTool), so nothing is guessed: the vanilla winner stands and the no-context fallback is
        /// counted for conflicted ids only. Returns true when a count was recorded.
        /// </summary>
        internal static bool TryCountBareGive(ushort itemId)
        {
            try
            {
                if (itemId == 0 || !RuntimeIndexRegistry.IsConflictId(EAssetType.ITEM, itemId))
                {
                    return false;
                }

                AssetsQueryInterceptor.RecordGenerationFallbackNoContext();
                return true;
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen bare give counting failed - " + exception.Message);
                return false;
            }
        }

        /// <summary>
        /// Read-back style construction (Item(ushort, byte, byte, byte[])) never queries Assets.find, so
        /// an entry frame is the only witness left. Inside a generation frame the record for the item's
        /// own id is resolved from the frame referencer and stamped immediately; outside one, or when
        /// the referencer cannot decide the id, nothing is stamped (the no-context fallback is counted
        /// by the scope) and the vanilla result stands. Returns true only when a stamp was written.
        /// </summary>
        internal static bool TryStampFromGenerationFrame(Item item)
        {
            if (item == null)
            {
                return false;
            }

            try
            {
                if (!AssetsFindContextScope.IsGenerationFrameActive)
                {
                    return false;
                }

                // C phase: the world-construction frame carries the ALREADY confirmed identity, and the C
                // spawn path is the only thing that opens such a frame. Re-resolving it here by id would let
                // the redirector chain or another same-id record answer for an item the spawn side already
                // paired with one specific (record, asset) - the model would use our asset while the stamp
                // lands on somebody else's source. So the exact frame's identity is used verbatim, and the
                // existing first-come-first-served stamp keeps a second stamp from overwriting it.
                ItemIdentity exactIdentity = AssetsFindContextScope.CurrentExactIdentity;
                if (exactIdentity != null && exactIdentity.Stamped)
                {
                    ItemIdentityTable.Stamp(item, exactIdentity);
                    return true;
                }

                ushort itemId;
                try
                {
                    itemId = item.id;
                }
                catch (Exception)
                {
                    return false;
                }

                IdentityRecord record;
                bool inConflictGroup;
                if (!AssetsFindContextScope.TryCaptureGenerationIdentity(itemId, out record, out inConflictGroup))
                {
                    return false;
                }

                if (record == null)
                {
                    return false;
                }

                ItemIdentity identity = ItemIdentity.FromRecord(
                    record, inConflictGroup, "gen-ctor", "Item(ushort,byte,byte,byte[]) inside a generation frame");
                ItemIdentityTable.Stamp(item, identity);
                return true;
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen read-back ctor stamp failed - " + exception.Message);
                return false;
            }
        }


        private static Func<InteractableVehicle, VehicleAsset> BuildVehicleAssetGetter()
        {
            try
            {
                System.Reflection.FieldInfo field = FindVehicleAssetField();
                if (field == null)
                {
                    return null;
                }

                DynamicMethod method = new DynamicMethod(
                    "UnboundID_GetVehicleAsset",
                    typeof(VehicleAsset),
                    new Type[] { typeof(InteractableVehicle) },
                    typeof(GenEntryScope).Module,
                    true);
                ILGenerator il = method.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, field);
                il.Emit(OpCodes.Ret);
                return (Func<InteractableVehicle, VehicleAsset>)method.CreateDelegate(
                    typeof(Func<InteractableVehicle, VehicleAsset>));
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen vehicle getter build failed - " + exception.Message);
                return null;
            }
        }

        private static System.Reflection.FieldInfo FindVehicleAssetField()
        {
            try
            {
                return typeof(InteractableVehicle).GetField(
                    "_asset",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen vehicle field lookup failed - " + exception.Message);
                return null;
            }
        }

        private static Func<InteractableFarm, ItemFarmAsset> BuildFarmAssetGetter()
        {
            try
            {
                System.Reflection.FieldInfo field = FindFarmAssetField();
                if (field == null)
                {
                    return null;
                }

                DynamicMethod method = new DynamicMethod(
                    "UnboundID_GetFarmAsset",
                    typeof(ItemFarmAsset),
                    new Type[] { typeof(InteractableFarm) },
                    typeof(GenEntryScope).Module,
                    true);
                ILGenerator il = method.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, field);
                il.Emit(OpCodes.Ret);
                return (Func<InteractableFarm, ItemFarmAsset>)method.CreateDelegate(
                    typeof(Func<InteractableFarm, ItemFarmAsset>));
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen farm getter build failed - " + exception.Message);
                return null;
            }
        }

        /// <summary>
        /// Object drop / rubble referencer: both interactable types already hold the ObjectAsset whose
        /// drop table and reward id produced the item, so that asset is the attribution.
        /// </summary>
        internal static string ResolveObjectReferencerSourceKey(ObjectAsset objectAsset)
        {
            return ResolveReferencerSourceKey(objectAsset);
        }

        /// <summary>
        /// Vehicle scrap referencer: the vehicle asset the vehicle was built from; its dropsTableId is
        /// what the entry resolves.
        /// </summary>
        internal static string ResolveVehicleReferencerSourceKey(InteractableVehicle vehicle)
        {
            if (vehicle == null)
            {
                return null;
            }

            try
            {
                Func<InteractableVehicle, VehicleAsset> getter = VehicleAssetGetter;
                if (getter != null)
                {
                    return ResolveReferencerSourceKey(getter(vehicle));
                }

                System.Reflection.FieldInfo field = VehicleAssetField;
                if (field == null)
                {
                    return null;
                }

                return ResolveReferencerSourceKey(field.GetValue(vehicle) as Asset);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen vehicle referencer failed - " + exception.Message);
                return null;
            }
        }

        /// <summary>
        /// Opens a frame from a reference struct (CachingBcAssetRef) by reading only its RAW fields:
        /// Guid / LegacyId / LegacyType through the public getters, never Get(), whose cachedAsset may
        /// already hold the vanilla winner from a frame-less call. The GUID (or, for a legacy-only
        /// reference, the number) is then resolved against the referencer's own source into the exact
        /// record the entry meant, and that record is what the frame carries.
        /// </summary>
        internal static bool OpenFromAssetReference(
            Guid referenceGuid, ushort legacyId, EAssetType legacyType, string siteLabel)
        {
            string sourceKey = null;
            IdentityRecord hint = null;
            try
            {
                IdentityIndex index;
                LiveAssetSnapshot liveAssets;
                if (!RuntimeIndexRegistry.TryGetSnapshot(out index, out liveAssets) || index == null)
                {
                    return AssetsFindContextScope.BeginGenerationFrame(null, null, siteLabel);
                }

                if (referenceGuid != Guid.Empty)
                {
                    // The record is looked up by the reference's own GUID only; a GUID is globally unique
                    // per asset, so this is the exact record the entry named and needs no source narrowing.
                    System.Collections.Generic.List<IdentityRecord> byGuid =
                        index.FindByGuid(referenceGuid, 8);
                    if (byGuid != null && byGuid.Count == 1 && byGuid[0] != null)
                    {
                        // Only an ITEM record may serve as the frame's exact identity: the hint has to
                        // describe the item id about to be constructed, not the table that names it.
                        if (byGuid[0].Type == EAssetType.ITEM)
                        {
                            hint = byGuid[0];
                        }

                        sourceKey = byGuid[0].SourceKey;
                    }
                }

                if (hint == null && legacyId != 0 && legacyType != EAssetType.NONE)
                {
                    System.Collections.Generic.List<IdentityRecord> byId;
                    if (index.TryGet(new AssetIdKey(legacyType, legacyId), out byId) && byId != null)
                    {
                        string assetSource = FindSingleSourceKey(byId);
                        if (assetSource != null)
                        {
                            sourceKey = assetSource;
                        }
                    }
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen asset reference resolve failed - " + exception.Message);
            }

            return OpenFromReferencer(sourceKey, hint, siteLabel);
        }

        /// <summary>
        /// Returns the one source key shared by every member of a candidate list, or null when the
        /// members disagree (in which case the entry has no single referencer and must not guess).
        /// </summary>
        private static string FindSingleSourceKey(System.Collections.Generic.IReadOnlyList<IdentityRecord> members)
        {
            string single = null;
            for (int i = 0; i < members.Count; i++)
            {
                IdentityRecord member = members[i];
                if (member == null || string.IsNullOrEmpty(member.SourceKey))
                {
                    continue;
                }

                if (single == null)
                {
                    single = member.SourceKey;
                }
                else if (!string.Equals(single, member.SourceKey, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
            }

            return single;
        }

        /// <summary>
        /// Item spawner referencer: the component is handed the spawn table id as a string and keeps no
        /// asset field, so the reference is parsed from that string. CachingBcAssetRef.TryParse only
        /// reads text (no Assets.find), so the raw Guid / legacy id is observed before any lookup.
        /// </summary>
        internal static bool OpenFromSpawnTableId(string spawnTableId, string siteLabel)
        {
            Guid referenceGuid = Guid.Empty;
            ushort legacyId = 0;
            EAssetType legacyType = EAssetType.NONE;
            try
            {
                // Parse(String, EAssetType) is the public text-only overload: it forwards to TryParse
                // and returns the raw reference, so no assembly beyond the ones already referenced here
                // is needed (the IDatNode overloads would pull in UnturnedDat).
                CachingBcAssetRef reference = CachingBcAssetRef.Parse(spawnTableId, EAssetType.SPAWN);
                referenceGuid = reference.Guid;
                legacyId = reference.LegacyId;
                legacyType = reference.LegacyType;
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen spawn table id parse failed - " + exception.Message);
            }

            return OpenFromAssetReference(referenceGuid, legacyId, legacyType, siteLabel);
        }

        /// <summary>
        /// NPC random reward referencer: the reward's own _spawnAssetRef, read through the public
        /// read-only property so the raw Guid is observed instead of FindSpawnAsset()'s cache.
        /// </summary>
        internal static bool OpenFromNpcSpawnReward(NPCRandomItemReward reward, string siteLabel)
        {
            return OpenFromNpcRewardReference(reward, true, siteLabel);
        }

        /// <summary>
        /// NPC item reward referencer: the reward's own _itemAssetRef, read the same way. The item the
        /// reward grants is the one that reference names, never whichever mod wins the vanilla query.
        /// </summary>
        internal static bool OpenFromNpcItemReward(NPCItemReward reward, string siteLabel)
        {
            return OpenFromNpcRewardReference(reward, false, siteLabel);
        }

        private static bool OpenFromNpcRewardReference(object reward, bool spawn, string siteLabel)
        {
            if (reward == null)
            {
                return AssetsFindContextScope.BeginGenerationFrame(null, null, siteLabel);
            }

            Guid referenceGuid = Guid.Empty;
            ushort legacyId = 0;
            EAssetType legacyType = EAssetType.NONE;
            try
            {
                if (spawn)
                {
                    CachingBcAssetRef reference = ((NPCRandomItemReward)reward).SpawnAssetRef;
                    referenceGuid = reference.Guid;
                    legacyId = reference.LegacyId;
                    legacyType = reference.LegacyType;
                }
                else
                {
                    CachingBcAssetRef reference = ((NPCItemReward)reward).ItemAssetRef;
                    referenceGuid = reference.Guid;
                    legacyId = reference.LegacyId;
                    legacyType = reference.LegacyType;
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen npc reward reference read failed - " + exception.Message);
            }

            // The declaring quest/dialogue is authoritative for numeric references.
            IdentityIndex index;
            LiveAssetSnapshot live;
            string source;
            if (referenceGuid == Guid.Empty && legacyId != 0
                && RuntimeIndexRegistry.TryGetSnapshot(out index, out live)
                && live != null && live.TryGetDialogueSource(reward, out source))
            {
                var choice = ContextResolver.Resolve(index, legacyType, legacyId, new ResolveContext
                {
                    CallerSourceKey = source,
                    Dependencies = AssetsQueryInterceptor.DefaultDependencyProvider
                });
                if (choice.IsConfirmed && choice.Resolved != null)
                    return OpenFromReferencer(choice.Resolved.SourceKey, choice.Resolved, siteLabel);
            }
            return OpenFromAssetReference(referenceGuid, legacyId, legacyType, siteLabel);
        }

        internal static void Close(bool state)
        {
            try
            {
                AssetsFindContextScope.EndGenerationFrame(state);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen entry frame close failed - " + exception.Message);
            }
        }

        private static System.Reflection.FieldInfo FindFarmAssetField()
        {
            try
            {
                return typeof(InteractableFarm).GetField(
                    "farmAsset",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen farm field lookup failed - " + exception.Message);
                return null;
            }
        }

        /// <summary>
        /// Animal loot referencer: the animal asset the drop method already holds (reward id, meat
        /// and pelt all belong to it).
        /// </summary>
        internal static string ResolveAnimalReferencerSourceKey(Animal animal)
        {
            Asset referencer = null;
            try
            {
                referencer = animal == null ? null : animal.asset;
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen animal referencer failed - " + exception.Message);
            }

            return ResolveReferencerSourceKey(referencer);
        }

        /// <summary>
        /// Crafting referencer: the blueprint owner asset. Blueprint.sourceItem exists on 3.26.3.16
        /// but is only "GetOwnerAsset() isinst ItemAsset", so reading the owner attributes the output
        /// to the same asset without depending on a member the 3.26.3.14 SDK lacks.
        /// </summary>
        internal static string ResolveCraftReferencerSourceKey(Blueprint blueprint)
        {
            Asset referencer = null;
            try
            {
                if (blueprint != null)
                {
                    IBlueprintOwner owner = blueprint.Owner;
                    if (owner != null)
                    {
                        referencer = owner.GetBlueprintOwnerAsset();
                    }
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen craft referencer failed - " + exception.Message);
            }

            return ResolveReferencerSourceKey(referencer);
        }

        /// <summary>
        /// Farm harvest referencer: InteractableFarm keeps its ItemFarmAsset in the private field
        /// farmAsset and exposes no getter, so the compiled getter reads that very field. Plain
        /// reflection is only a fallback: on this type it forces the initializer, which needs Unity.
        /// </summary>
        internal static string ResolveFarmReferencerSourceKey(InteractableFarm farm)
        {
            if (farm == null)
            {
                return null;
            }

            try
            {
                Func<InteractableFarm, ItemFarmAsset> getter = FarmAssetGetter;
                if (getter != null)
                {
                    return ResolveReferencerSourceKey(getter(farm));
                }

                System.Reflection.FieldInfo field = FarmAssetField;
                if (field == null)
                {
                    return null;
                }

                return ResolveReferencerSourceKey(field.GetValue(farm) as Asset);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen farm referencer failed - " + exception.Message);
                return null;
            }
        }

        /// <summary>
        /// Carepackage referencer: the barricade asset the package was built from (public field
        /// barricadeAsset); its cargo spawn table is what produces the dropped items.
        /// </summary>
        internal static string ResolveCarepackageReferencerSourceKey(Carepackage carepackage)
        {
            if (carepackage == null)
            {
                return null;
            }

            try
            {
                return ResolveReferencerSourceKey(carepackage.barricadeAsset);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen carepackage referencer failed - " + exception.Message);
                return null;
            }
        }

        /// <summary>
        /// Resolves the record a vendor element names, using only the vendor element's own fields
        /// (target GUID / legacy id) and the source of the vendor asset that declares the element.
        /// Never uses FindItemAsset(), whose cached value may be the vanilla winner from a frame-less
        /// call (that would make the entry agree with whichever mod won the query).
        /// </summary>
        internal static IdentityRecord ResolveVendorRecord(VendorElement element, out string sourceKey)
        {
            sourceKey = null;
            if (element == null)
            {
                return null;
            }

            Asset outerAsset = null;
            try
            {
                outerAsset = element.outerAsset;
            }
            catch (Exception)
            {
                outerAsset = null;
            }

            sourceKey = ResolveReferencerSourceKey(outerAsset);

            IdentityIndex index;
            LiveAssetSnapshot liveAssets;
            if (!RuntimeIndexRegistry.TryGetSnapshot(out index, out liveAssets) || index == null)
            {
                return null;
            }

            Guid targetGuid = Guid.Empty;
            ushort targetLegacyId = 0;
            try
            {
                targetGuid = element.TargetAssetGuid;
                // The legacy number is deprecated in 3.26.3.16 in favour of the Guid, but a vendor entry whose
                // Guid is empty can still only be identified by that number, so it stays as the documented fallback.
#pragma warning disable 612
                targetLegacyId = element.id;
#pragma warning restore 612
            }
            catch (Exception)
            {
                return null;
            }

            if (targetGuid != Guid.Empty)
            {
                // A shop may deliberately sell another pack's asset. The game resolves the GUID
                // first, then constructs an Item by number. Keep that identity through both calls.
                System.Collections.Generic.IReadOnlyList<IdentityRecord> targets;
                if (liveAssets != null && liveAssets.TryGetRecordsByGuid(targetGuid, out targets)
                    && targets.Count == 1 && targets[0].Type == EAssetType.ITEM)
                {
                    sourceKey = targets[0].SourceKey;
                    return targets[0];
                }
                // Missing or ambiguous explicit references must not silently select a local namesake.
                sourceKey = null;
                return null;
            }

            if (targetLegacyId == 0 || string.IsNullOrEmpty(sourceKey))
            {
                return null;
            }

            try
            {
                ResolveContext context = new ResolveContext
                {
                    CallerSourceKey = sourceKey,
                    Dependencies = AssetsQueryInterceptor.DefaultDependencyProvider
                };
                ResolutionResult resolution = ContextResolver.Resolve(index, EAssetType.ITEM, targetLegacyId, context);
                if (resolution != null && resolution.IsConfirmed && resolution.Resolved != null)
                {
                    return resolution.Resolved;
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen vendor id resolve failed - " + exception.Message);
            }

            return null;
        }
    }
}
