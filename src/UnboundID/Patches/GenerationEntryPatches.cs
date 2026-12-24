using System;
using HarmonyLib;
using SDG.Unturned;
using UnboundID.Carriers;
using UnboundID.Identity;
using UnboundID.Index;
using UnboundID.Resolution;

namespace UnboundID.Patches
{

    /// <summary>
    /// Map item respawn: the referencer is the current map, so every number in the spawn table is
    /// attributed to the map bundle instead of whichever mod happens to own the id.
    /// </summary>
    [HarmonyPatch(typeof(ItemManager), "respawnItems", new Type[0])]
    internal static class GenItemManagerRespawnItemsPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(out bool __state)
        {
            __state = GenEntryScope.OpenFromMap(GenEntryScope.SiteItemRespawn);
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            GenEntryScope.Close(__state);
        }
    }

    /// <summary>
    /// Map item generation for one spawn chunk: same map referencer as respawnItems, which is the
    /// consumer that walks LevelItems and constructs the items.
    /// </summary>
    [HarmonyPatch(typeof(ItemManager), "generateItems", new Type[] { typeof(byte), typeof(byte) })]
    internal static class GenItemManagerGenerateItemsPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(out bool __state)
        {
            __state = GenEntryScope.OpenFromMap(GenEntryScope.SiteItemGenerate);
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            GenEntryScope.Close(__state);
        }
    }

    /// <summary>
    /// Zombie loot. The table entry itself is a bare legacy id (ZombieTable.lootID) with no asset
    /// referencer, and ZombieTable / LevelZombies are on the forbidden-target list, so the frame is
    /// opened at this consumer from the map source: entries the map defines resolve to the map, and
    /// anything the map cannot answer keeps the vanilla winner and is counted.
    /// </summary>
    [HarmonyPatch(typeof(ZombieManager), "dropLoot", new Type[] { typeof(Zombie) })]
    internal static class GenZombieManagerDropLootPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(out bool __state)
        {
            __state = GenEntryScope.OpenFromMap(GenEntryScope.SiteZombieLoot);
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            GenEntryScope.Close(__state);
        }
    }

    /// <summary>
    /// Animal loot: reward id, meat and pelt all belong to the animal asset the method already holds,
    /// so the referencer is that asset's own source. No referencer means no frame here (nothing to
    /// attribute the numbers to) and the vanilla result stands.
    /// </summary>
    [HarmonyPatch(typeof(AnimalManager), "dropLoot", new Type[] { typeof(Animal) })]
    internal static class GenAnimalManagerDropLootPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(Animal animal, out bool __state)
        {
            __state = GenEntryScope.OpenFromReferencer(
                GenEntryScope.ResolveAnimalReferencerSourceKey(animal), null, GenEntryScope.SiteAnimalLoot);
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            GenEntryScope.Close(__state);
        }
    }


    /// <summary>
    /// Crafting. The referencer is the blueprint owner asset (IBlueprintOwner) that produced the
    /// output. 3.26.3.16 does expose Blueprint.sourceItem, but its getter is exactly
    /// "GetOwnerAsset() isinst ItemAsset", so reading the owner is the same attribution without
    /// depending on a member the 3.26.3.14 SDK lacks. The frame must be a generation frame because
    /// the output is built by both the state-carrying and the plain constructor, and amount &gt; 1
    /// constructs many items, so every one of them resolves inside this one stack scope.
    /// </summary>
    [HarmonyPatch(typeof(PlayerCrafting), "HandleCraftRequestInternal")]
    internal static class GenPlayerCraftHandlePatch
    {
        [HarmonyPrefix]
        internal static void Prefix(Blueprint blueprint, out bool __state)
        {
            __state = GenEntryScope.OpenFromReferencer(
                GenEntryScope.ResolveCraftReferencerSourceKey(blueprint), null, GenEntryScope.SiteCraft);
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            GenEntryScope.Close(__state);
        }
    }

    /// <summary>
    /// Vendor purchase. FindItemAsset() is deliberately NOT used as the referencer: it returns a
    /// cached CachingBcAssetRef value that a frame-less call may already have filled with whichever
    /// mod won the vanilla query. The record is re-derived from the vendor element's own fields
    /// (TargetAssetGuid / id) plus the source of the vendor asset that declares the element.
    /// </summary>
    [HarmonyPatch(typeof(VendorSellingItem), "buy", new Type[] { typeof(Player) })]
    internal static class GenVendorSellingItemBuyPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(VendorSellingItem __instance, out bool __state)
        {
            __state = false;
            string sourceKey = null;
            IdentityRecord hint = null;
            try
            {
                hint = GenEntryScope.ResolveVendorRecord(__instance, out sourceKey);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen vendor referencer failed - " + exception.Message);
            }

            __state = GenEntryScope.OpenFromReferencer(sourceKey, hint, GenEntryScope.SiteVendorBuy);
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            GenEntryScope.Close(__state);
        }
    }

    /// <summary>
    /// /give with an asset already resolved by name: the entry holds the very asset the admin asked
    /// for, so the frame is opened from that asset instance by reference. An asset the published
    /// snapshot does not own opens no frame and the vanilla path runs unchanged.
    /// </summary>
    [HarmonyPatch(typeof(CommandGive), "GiveAsset", new Type[]
    {
        typeof(SteamPlayer),
        typeof(Asset),
        typeof(uint)
    })]
    internal static class GenCommandGiveAssetPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(Asset asset, out bool __state)
        {
            __state = GenEntryScope.OpenFromAsset(asset, GenEntryScope.SiteGiveAsset);
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            GenEntryScope.Close(__state);
        }
    }

    /// <summary>
    /// /give with a bare legacy id. There is no referencer anywhere in this entry (giveItem only
    /// forwards a ushort to ItemTool), so nothing is guessed: the vanilla winner stands and the
    /// no-context fallback is counted for conflicted ids only. Counting is the whole job of this
    /// patch, which is why it declares no frame.
    /// </summary>
    [HarmonyPatch(typeof(CommandGive), "giveItem", new Type[] { typeof(SteamPlayer), typeof(ushort), typeof(byte) })]
    internal static class GenCommandGiveItemPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(ushort itemID)
        {
            GenEntryScope.TryCountBareGive(itemID);
        }
    }

    /// <summary>
    /// /give by display/internal name fallback. Vanilla FindByString only walks
    /// Assets.find(List&lt;ItemAsset&gt;) (the registered current mapping), so an item whose legacy id lost the
    /// AddToMapping race is invisible to /give by name. This postfix runs only when vanilla returned null and
    /// therefore can never change an existing vanilla hit. It only considers ghost ItemAssets whose current
    /// mapping observation is still valid AND whose CommandGive.GiveAsset numeric path is provably able to
    /// return the same instance; the first non-empty vanilla comparison round decides, and more than one
    /// distinct match is ambiguous (no giveaway).
    /// </summary>
    [HarmonyPatch(typeof(CommandGive), "FindByString", new Type[] { typeof(string) })]
    internal static class GenCommandGiveFindByStringPatch
    {
        [HarmonyPostfix]
        internal static void Postfix(string input, ref Asset __result)
        {
            if (__result != null)
            {
                return;
            }

            try
            {
                IdentityIndex index;
                LiveAssetSnapshot liveAssets;
                if (!RuntimeIndexRegistry.TryGetSnapshot(out index, out liveAssets))
                {
                    return;
                }

                AssetMappingObservation observation;
                if (!UnturnedReflection.TryCaptureCurrentAssetMapping(out observation))
                {
                    return;
                }

                ItemAsset match;
                if (GiveNameFallback.TryFindUnregistered(input, index, liveAssets, observation, out match) && match != null)
                {
                    __result = match;
                }
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("CommandGive.FindByString ghost fallback failed - " + exception);
            }
        }
    }

    /// <summary>
    /// Farm harvest. InteractableFarm keeps its ItemFarmAsset in a private field, so the referencer is
    /// read reflectively; the harvest spawn table guid and the second construction point both belong
    /// to that farm asset.
    /// </summary>
    [HarmonyPatch(typeof(InteractableFarm), "ReceiveHarvestRequest")]
    internal static class GenInteractableFarmHarvestPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(InteractableFarm __instance, out bool __state)
        {
            __state = GenEntryScope.OpenFromReferencer(
                GenEntryScope.ResolveFarmReferencerSourceKey(__instance), null, GenEntryScope.SiteFarmHarvest);
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            GenEntryScope.Close(__state);
        }
    }

    /// <summary>
    /// Airdrop landing. Carepackage exposes its ItemBarricadeAsset publicly; the barricade id lookup
    /// and the cargo spawn table both belong to that asset's source.
    /// </summary>
    [HarmonyPatch(typeof(Carepackage), "OnCollisionEnter")]
    internal static class GenCarepackageCollisionPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(Carepackage __instance, out bool __state)
        {
            __state = GenEntryScope.OpenFromReferencer(
                GenEntryScope.ResolveCarepackageReferencerSourceKey(__instance), null, GenEntryScope.SiteCarepackage);
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            GenEntryScope.Close(__state);
        }
    }



    /// <summary>
    /// Object drop: the interactable already holds the ObjectAsset whose drop table / reward id
    /// produced the item, so the frame is opened from that asset's own source and the leaf lookup
    /// resolves the number to the same mod the object came from.
    /// </summary>
    [HarmonyPatch(typeof(InteractableObjectDropper), "drop", new Type[0])]
    internal static class GenObjectDropperDropPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(InteractableObjectDropper __instance, out bool __state)
        {
            ObjectAsset referencer = null;
            try
            {
                referencer = __instance == null ? null : __instance.objectAsset;
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen object drop referencer failed - " + exception.Message);
            }

            __state = GenEntryScope.OpenFromReferencer(
                GenEntryScope.ResolveObjectReferencerSourceKey(referencer), null, GenEntryScope.SiteObjectDrop);
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            GenEntryScope.Close(__state);
        }
    }

    /// <summary>
    /// Object rubble reward: same referencer as the dropper — the ObjectAsset the rubble belongs to.
    /// </summary>
    [HarmonyPatch(typeof(InteractableObjectRubble), "updateRubble", new Type[]
    {
        typeof(byte),
        typeof(bool),
        typeof(bool),
        typeof(UnityEngine.Vector3)
    })]
    internal static class GenObjectRubbleUpdatePatch
    {
        [HarmonyPrefix]
        internal static void Prefix(InteractableObjectRubble __instance, out bool __state)
        {
            ObjectAsset referencer = null;
            try
            {
                referencer = __instance == null ? null : __instance.asset;
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("gen rubble referencer failed - " + exception.Message);
            }

            __state = GenEntryScope.OpenFromReferencer(
                GenEntryScope.ResolveObjectReferencerSourceKey(referencer), null, GenEntryScope.SiteObjectRubble);
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            GenEntryScope.Close(__state);
        }
    }

    /// <summary>
    /// Vehicle scrap drops: the vehicle asset's dropsTableId names the loot, so the frame is opened
    /// from the vehicle asset's source. DropScrapItems is private; Harmony binds private members.
    /// </summary>
    [HarmonyPatch(typeof(InteractableVehicle), "DropScrapItems", new Type[0])]
    internal static class GenVehicleDropScrapPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(InteractableVehicle __instance, out bool __state)
        {
            __state = GenEntryScope.OpenFromReferencer(
                GenEntryScope.ResolveVehicleReferencerSourceKey(__instance), null, GenEntryScope.SiteVehicleScrap);
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            GenEntryScope.Close(__state);
        }
    }

    /// <summary>
    /// D7. Spawn table selection. Loot tables, animal rewards, farm growth, airdrops and the three
    /// mod-hook spawners all read a legacy number out of a table and then construct the item from that
    /// bare number, so the table -- not the outer referencer -- is the thing that decides which bundle
    /// the number came from. SpawnTableTool.Resolve walks the table chain and calls PickRandomEntry once
    /// per level, and the obsolete SpawnAsset.resolve goes through the same member, so hooking it here
    /// refines every level of a nested chain as well as the legacy path, without a single extra lookup.
    ///
    /// The frame is refined in place and stays refined for the rest of that entry (see
    /// AssetsFindContextScope.RefineGenerationReferencer): the item construction happens after the table
    /// returns, so a refinement that unwound with this call would be invisible to the very lookup it
    /// exists to fix. Entry frames are objects created per entry, so popping the frame drops the
    /// refinement without leaking into the next entry.
    ///
    /// PickRandomEntry itself is not disturbed: the prefix returns void, reads only __instance, and never
    /// touches the return value, the weights or the random draw.
    /// </summary>
    [HarmonyPatch(typeof(SpawnAsset), "PickRandomEntry", new Type[] { typeof(Func<string>) })]
    internal static class GenSpawnTablePickEntryPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(SpawnAsset __instance)
        {
            GenEntryScope.RefineFromSpawnTable(__instance);
        }
    }

    /// <summary>
    /// C-2. Item table draw boundary. LevelItems.getItem returns tables[type].getItem(), and one
    /// ItemManager.generateItems / respawnItems call walks many spawn points under one generation frame.
    /// The D7 refinement made by the previous item's spawn table must not remain active when the next
    /// table is drawn. Restoring the frame's base context before every ItemTable.getItem() makes the
    /// refinement single-item: it still covers the bare id returned by this draw and the item
    /// constructed from it, and is cleared before the next draw. ItemTable (unlike LevelItems) is not
    /// on the forbidden Harmony target list and declares exactly one parameterless getItem().
    /// </summary>
    [HarmonyPatch(typeof(ItemTable), "getItem", new Type[0])]
    internal static class GenItemTableGetItemPatch
    {
        [HarmonyPrefix]
        internal static void Prefix()
        {
            GenEntryScope.RestoreBaseBeforeTableDraw();
        }
    }

    /// <summary>
    /// C-1. Level.load(LevelInfo, bool) sets Level.info and starts the loading scene before the
    /// Level.init coroutine yields through its many loading frames. Starting the workshop dependency
    /// query here gives Steam's callback pump (SteamworksProvider.update) time to deliver the
    /// result before ItemManager.onLevelLoaded runs its first generateItems batch. It only reads
    /// first-party metadata (Level.info.publishedFileId / configData.RequiredWorkshopFileIds); an
    /// unavailable Steam or offline instance degrades to fail-closed and is logged by the provider.
    /// Uses the Harmony __0 positional parameter name so the binding does not depend on the target
    /// method's parameter name.
    /// </summary>
    [HarmonyPatch(typeof(Level), "load", new Type[] { typeof(LevelInfo), typeof(bool) })]
    internal static class LevelLoadDependencyPrefetchPatch
    {
        [HarmonyPostfix]
        internal static void Postfix(LevelInfo __0)
        {
            try
            {
                UnboundID.Resolution.WorkshopDependencyProvider.Instance.PrefetchMap(__0);
            }
            catch (Exception exception)
            {
                UnboundIDPlugin.SafeLogWarning("workshop dependency prefetch postfix failed - "
                    + exception.Message);
            }
        }
    }

    /// <summary>
    /// Item spawner: the component receives the spawn table id as a string and keeps no asset field,
    /// so the reference is parsed from that very string (text only, no Assets.find) and the frame is
    /// opened from the spawn table's own source. The table's entry numbers then resolve inside the
    /// spawning mod instead of to whichever mod wins the vanilla query.
    /// </summary>
    [HarmonyPatch(typeof(ItemSpawner), "Spawn", new Type[] { typeof(string) })]
    internal static class GenItemSpawnerSpawnPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(string assetId, out bool __state)
        {
            __state = GenEntryScope.OpenFromSpawnTableId(assetId, GenEntryScope.SiteItemSpawner);
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            GenEntryScope.Close(__state);
        }
    }

    /// <summary>
    /// NPC random item reward. FindSpawnAsset() is deliberately NOT used as the referencer: it reads
    /// the cached CachingBcAssetRef value, which a frame-less call may already have filled with the
    /// vanilla winner. The raw Guid is read from the reward's own read-only SpawnAssetRef instead, so
    /// the granted item is attributed to the mod that authored the reward's spawn table.
    /// </summary>
    [HarmonyPatch(typeof(NPCRandomItemReward), "GrantReward", new Type[] { typeof(Player) })]
    internal static class GenNpcRandomItemRewardPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(NPCRandomItemReward __instance, out bool __state)
        {
            __state = GenEntryScope.OpenFromNpcSpawnReward(__instance, GenEntryScope.SiteNpcRandomReward);
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            GenEntryScope.Close(__state);
        }
    }

    /// <summary>
    /// NPC fixed item reward. GetItemAsset() is the cached value, so the raw Guid is read from the
    /// reward's own read-only ItemAssetRef; the grant (including its state-carrying constructor) is
    /// attributed to the mod that authored the reward.
    /// </summary>
    [HarmonyPatch(typeof(NPCItemReward), "GrantReward", new Type[] { typeof(Player) })]
    internal static class GenNpcItemRewardPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(NPCItemReward __instance, out bool __state)
        {
            __state = GenEntryScope.OpenFromNpcItemReward(__instance, GenEntryScope.SiteNpcItemReward);
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            GenEntryScope.Close(__state);
        }
    }

    /// <summary>
    /// E line: Item(ItemAsset asset, EItemOrigin origin) is the only entry where the caller hands over
    /// the asset itself. The frame is opened from that instance by reference identity in the published
    /// snapshot, so the nested Item(ushort, EItemOrigin) lookup below it resolves to the very asset the
    /// caller named instead of whichever mod wins the vanilla query. An asset the snapshot does not own
    /// (or an unpublished index) opens no frame, and the vanilla behaviour is kept byte for byte.
    /// </summary>
    [HarmonyPatch(typeof(Item), MethodType.Constructor, new Type[] { typeof(ItemAsset), typeof(EItemOrigin) })]
    internal static class ItemCtorAssetOriginContextPatch
    {
        [HarmonyPrefix]
        internal static void Prefix(ItemAsset asset, out bool __state)
        {
            __state = GenEntryScope.OpenFromAsset(asset, "Item(ItemAsset,EItemOrigin)");
        }

        [HarmonyFinalizer]
        internal static void Finalizer(bool __state)
        {
            GenEntryScope.Close(__state);
        }
    }

    /// <summary>
    /// Read-back style construction (Item(ushort, byte, byte, byte[])) never queries Assets.find, so a
    /// frame opened by the entry is the only witness left. Inside a generation frame the record for the
    /// item's own id is resolved from the frame's referencer and stamped immediately; outside one, or
    /// when the referencer cannot decide the id, nothing is stamped and the vanilla result stands.
    /// </summary>
    [HarmonyPatch(typeof(Item), MethodType.Constructor, new Type[]
    {
        typeof(ushort),
        typeof(byte),
        typeof(byte),
        typeof(byte[])
    })]
    internal static class ItemCtorIdAmountQualityStateContextPatch
    {
        [HarmonyFinalizer]
        internal static void Finalizer(Item __instance, Exception __exception)
        {
            if (__exception != null || __instance == null)
            {
                return;
            }

            GenEntryScope.TryStampFromGenerationFrame(__instance);
        }
    }
}