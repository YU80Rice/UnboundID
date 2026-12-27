using System;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using SDG.Unturned;
using UnboundID.Alias;
using UnboundID.Carriers;
using UnboundID.Commands;
using UnboundID.Diagnostics;
using UnboundID.Identity;
using UnboundID.Index;
using UnboundID.Runtime;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnboundID
{
    /// <summary>
    /// BepInEx plugin bootstrap shell: performs initial runtime setup in Awake() and transfers
    /// long-lived subscriptions (static delegates) and Watchdog hosting to UnboundIDSurvivor so
    /// destroying BepInEx_Manager during Unturned's placeholder-scene unload never breaks patches.
    /// </summary>
    [BepInPlugin("com.unboundid.plugin", "UnboundID", PluginVersion)]
    public sealed class UnboundIDPlugin : BaseUnityPlugin
    {
        public const string PluginVersion = "0.1.0";

        private const string HarmonyId = "com.unboundid.plugin";

        private struct PatchSpec
        {
            public readonly Type PatchType;
            public readonly string Label;

            public PatchSpec(Type patchType, string label)
            {
                PatchType = patchType;
                Label = label;
            }
        }

        internal static readonly UnboundIDLifecycleCoordinator Lifecycle = new UnboundIDLifecycleCoordinator();

        private static ManualLogSource sharedLogger;
        private static Harmony sharedHarmony;
        private static PatchSpec[] registeredPatchSpecs;
        private static bool b2DegradationWarningLogged;

        // Mirrors sharedHarmony while the BepInEx_Manager shell is alive for phase-0 probes.
        private Harmony harmony;

        internal static UnboundIDPlugin Instance { get; private set; }

        internal static void SafeLog(string message)
        {
            try
            {
                ManualLogSource log = (Instance != null ? Instance.Logger : null) ?? sharedLogger;
                if (log != null)
                {
                    log.LogInfo(message ?? string.Empty);
                }
            }
            catch (Exception)
            {
            }
        }

        internal static void SafeLogWarning(string message)
        {
            try
            {
                ManualLogSource log = (Instance != null ? Instance.Logger : null) ?? sharedLogger;
                if (log != null)
                {
                    log.LogWarning(message ?? string.Empty);
                }
            }
            catch (Exception)
            {
            }
        }

        internal static void SafeLogError(string message)
        {
            try
            {
                ManualLogSource log = (Instance != null ? Instance.Logger : null) ?? sharedLogger;
                if (log != null)
                {
                    log.LogError(message ?? string.Empty);
                }
            }
            catch (Exception)
            {
            }
        }

        internal static LifecycleCallbacks CreateLifecycleCallbacks()
        {
            return new LifecycleCallbacks
            {
                ApplyAllPatches = ApplyAllRegisteredPatchesCore,
                CountActivePatches = CountActivePatchedMethodsCore,
                UnpatchAllPatches = UnpatchAllPatchesCore,
                SubscribeStaticEvents = SubscribeStaticEventsCore,
                UnsubscribeStaticEvents = UnsubscribeStaticEventsCore,
                LogInfo = SafeLog,
                LogWarning = SafeLogWarning
            };
        }

        internal static void EnsureLifecycleInstalled()
        {
            Lifecycle.EnsureInstalled(CreateLifecycleCallbacks());
            if (Instance != null)
            {
                Instance.harmony = sharedHarmony;
            }
        }

        private void Awake()
        {
            Instance = this;
            sharedLogger = Logger;

            try
            {
                SafeLog("UnboundID " + PluginVersion + " starting (identity/index/diagnostics + runtime carriers).");

                // Observational stage: give every constructed Item a native-resolution stamp.
                ItemIdentityTable.Source = new LiveItemIdentitySource();

                // B1 (P4-2): inventory save/load identity carrier + first-upgrade backup + alias fallback.
                AliasLoadStatus aliasStatus;
                string aliasNote;
                PlayerInventoryCodecBridge.GetOrLoadSharedAliasTable(
                    DiagnosticLog.GetDirectory(),
                    out aliasStatus,
                    out aliasNote);
                if (aliasStatus == AliasLoadStatus.Corrupted || aliasStatus == AliasLoadStatus.IoError)
                {
                    SafeLogWarning("SourceAliasTable load degraded (" + aliasStatus + "): " + aliasNote);
                }

                Resolution.AssetsQueryInterceptor.VanillaFindByGuid = SDG.Unturned.Assets.find;

                // C-1: install the real dependency provider before any map/asset frame is opened.
                // Both calls are pure managed setup; the first Steam query is started later from the
                // Level.load postfix (or an on-demand queue) so Steamworks is already initialized.
                Resolution.WorkshopDependencyProvider.Instance.QueryStarter =
                    Resolution.SteamUgcDependencySource.TryStartQuery;
                Resolution.AssetsQueryInterceptor.DefaultDependencyProvider =
                    Resolution.WorkshopDependencyProvider.Instance;

                // Keep all typeof(Patches.*) tokens directly in Awake() so compiled-DLL contract assertions
                // (p4-Bx3-5, r7-b7-8, r3-b3-10) can verify every registered patch class against Awake IL.
                registeredPatchSpecs = new PatchSpec[]
                {
                    new PatchSpec(typeof(Patches.RequestAddSearchLocationPatch), "Assets.RequestAddSearchLocation"),
                    new PatchSpec(typeof(Patches.CommanderInitPatch), "Commander.init"),
                    new PatchSpec(typeof(Patches.CommandGiveRc8Patch), "CommandGive.execute [RC8]"),

                    // P3-a: seven observational postfixes on the Item constructors.
                    new PatchSpec(typeof(Patches.ItemCtorIdFullPatch), "Item(ushort, bool)"),
                    new PatchSpec(typeof(Patches.ItemCtorAssetOriginPatch), "Item(ItemAsset, EItemOrigin)"),
                    new PatchSpec(typeof(Patches.ItemCtorIdOriginPatch), "Item(ushort, EItemOrigin)"),
                    new PatchSpec(typeof(Patches.ItemCtorIdFullQualityPatch), "Item(ushort, bool, byte)"),
                    new PatchSpec(typeof(Patches.ItemCtorIdOriginQualityPatch), "Item(ushort, EItemOrigin, byte)"),
                    new PatchSpec(typeof(Patches.ItemCtorIdAmountQualityPatch), "Item(ushort, byte, byte)"),
                    new PatchSpec(typeof(Patches.ItemCtorIdAmountQualityStatePatch), "Item(ushort, byte, byte, byte[])"),

                    // B1: PlayerInventory save/load carrier.
                    new PatchSpec(typeof(Patches.PlayerInventorySavePatch), "PlayerInventory.save"),
                    new PatchSpec(typeof(Patches.PlayerInventoryLoadPatch), "PlayerInventory.load"),

                    // B2: non-inventory carrier patches (Storage/Display, VehicleTrunk, Mannequin, DroppedItem).
                    new PatchSpec(typeof(Patches.InteractableStorageRebuildStatePatch), "InteractableStorage.rebuildState"),
                    new PatchSpec(typeof(Patches.InteractableStorageUpdateStatePatch), "InteractableStorage.updateState"),
                    new PatchSpec(typeof(Patches.InteractableStorageReceiveDisplayWritePatch), "InteractableStorage_NetMethods.ReceiveDisplay_Write"),
                    new PatchSpec(typeof(Patches.InteractableStorageSetDisplayPatch), "InteractableStorage.setDisplay"),
                    new PatchSpec(typeof(Patches.VehicleManagerSaveTrunkPatch), "VehicleManager.save"),
                    new PatchSpec(typeof(Patches.VehicleManagerLoadTrunkPatch), "VehicleManager.load"),
                    new PatchSpec(typeof(Patches.InteractableMannequinRebuildStatePatch), "InteractableMannequin.rebuildState"),
                    new PatchSpec(typeof(Patches.InteractableMannequinUpdateStatePatch), "InteractableMannequin.updateState"),
                    new PatchSpec(typeof(Patches.InteractableMannequinReceiveUpdateWritePatch), "InteractableMannequin_NetMethods.ReceiveUpdate_Write"),
                    new PatchSpec(typeof(Patches.ItemManagerDropItemPatch), "ItemManager.dropItem"),
                    new PatchSpec(typeof(Patches.ItemManagerReceiveItemWritePatch), "ItemManager_NetMethods.ReceiveItem_Write"),
                    new PatchSpec(typeof(Patches.ItemManagerReceiveItemPatch), "ItemManager.ReceiveItem"),

                    // B7: item tooltip and world crosshair hint source attribution.
                    new PatchSpec(typeof(Patches.SleekItemUpdateItemPatch), "SleekItem.updateItem"),
                    new PatchSpec(typeof(Patches.InteractableItemCheckHintPatch), "InteractableItem.checkHint"),

                    // B3: dual-leaf Assets.find takeover + 6 receiver-bearing context injection points.
                    new PatchSpec(typeof(Patches.AssetsFindByTypeIdPatch), "Assets.find(EAssetType,ushort)"),
                    new PatchSpec(typeof(Patches.AssetsFindByGuidPatch), "Assets.find(Guid)"),
                    new PatchSpec(typeof(Patches.ItemGetAssetPatch), "Item.GetAsset"),
                    new PatchSpec(typeof(Patches.UseableGunReceiveAttachSightContextPatch), "UseableGun.ReceiveAttachSight"),
                    new PatchSpec(typeof(Patches.UseableGunReceiveAttachTacticalContextPatch), "UseableGun.ReceiveAttachTactical"),
                    new PatchSpec(typeof(Patches.UseableGunReceiveAttachGripContextPatch), "UseableGun.ReceiveAttachGrip"),
                    new PatchSpec(typeof(Patches.UseableGunReceiveAttachBarrelContextPatch), "UseableGun.ReceiveAttachBarrel"),
                    new PatchSpec(typeof(Patches.UseableGunReceiveAttachMagazineContextPatch), "UseableGun.ReceiveAttachMagazine"),
                    new PatchSpec(typeof(Patches.ItemCtorIdOriginContextPatch), "Item(ushort,EItemOrigin) [B3]"),
                    new PatchSpec(typeof(Patches.ItemCtorIdOriginQualityContextPatch), "Item(ushort,EItemOrigin,byte) [B3]"),
                    new PatchSpec(typeof(Patches.ItemCtorIdAmountQualityContextPatch), "Item(ushort,byte,byte) [B3]"),
                    new PatchSpec(typeof(Patches.AttachmentsUpdateAttachmentsPatch), "Attachments.updateAttachments"),

                    // E line: generation-entry identity takeover. Each entry opens a generation frame from the
                    // referencer it actually holds, so the nested Assets.find resolves to that referencer's own
                    // record instead of whichever mod wins the vanilla query.
                    new PatchSpec(typeof(Patches.ItemCtorAssetOriginContextPatch), "Item(ItemAsset,EItemOrigin) [E]"),
                    new PatchSpec(typeof(Patches.ItemCtorIdAmountQualityStateContextPatch), "Item(ushort,byte,byte,byte[]) [E]"),
                    new PatchSpec(typeof(Patches.GenItemManagerRespawnItemsPatch), "ItemManager.respawnItems [E]"),
                    new PatchSpec(typeof(Patches.GenItemManagerGenerateItemsPatch), "ItemManager.generateItems [E]"),
                    new PatchSpec(typeof(Patches.GenZombieManagerDropLootPatch), "ZombieManager.dropLoot [E]"),
                    new PatchSpec(typeof(Patches.GenAnimalManagerDropLootPatch), "AnimalManager.dropLoot [E]"),
                    new PatchSpec(typeof(Patches.GenPlayerCraftHandlePatch), "PlayerCrafting.HandleCraftRequestInternal [E]"),
                    new PatchSpec(typeof(Patches.ResolveVendorRefPatch), "DialogueResponse.FindVendorAsset"),
                    new PatchSpec(typeof(Patches.ResolveQuestRefPatch), "DialogueResponse.FindQuestAsset"),
                    new PatchSpec(typeof(Patches.NPCQuestConditionSourcePatch), "NPCQuestCondition.GetQuestAsset"),
                    new PatchSpec(typeof(Patches.NPCQuestRewardSourcePatch), "NPCQuestReward.GetQuestAsset"),
                    new PatchSpec(typeof(Patches.ResolveDialogueRefPatch), "DialogueResponse.FindDialogueAsset"),
                    new PatchSpec(typeof(Patches.ResolvePrevDialogueRefPatch), "DialogueMessage.FindPrevDialogueAsset"),
                    new PatchSpec(typeof(Patches.VendorBuyingSourcePatch), "VendorBuying.FindItemAsset"),
                    new PatchSpec(typeof(Patches.VendorSellingItemSourcePatch), "VendorSellingItem.FindItemAsset"),
                    new PatchSpec(typeof(Patches.SleekVendorSourcePatch), "SleekVendor.ctor"),
                    new PatchSpec(typeof(Patches.NPCItemRewardSourcePatch), "NPCItemReward.GetItemAsset"),
                    new PatchSpec(typeof(Patches.BlueprintSourcePatch), "Blueprint.FindItemAsset"),
                    new PatchSpec(typeof(Patches.BlueprintInputRefPatch), "BlueprintSupply.ItemRef"),
                    new PatchSpec(typeof(Patches.BlueprintMatchPatch), "Blueprint.IsItem"),
                    new PatchSpec(typeof(Patches.NPCItemConditionSourcePatch), "NPCItemCondition.GetItemAsset"),
                    new PatchSpec(typeof(Patches.NPCRandomItemRewardSourcePatch), "NPCRandomItemReward.FindSpawnAsset"),
                    new PatchSpec(typeof(Patches.GenVendorSellingItemBuyPatch), "VendorSellingItem.buy [E]"),
                    new PatchSpec(typeof(Patches.GenCommandGiveAssetPatch), "CommandGive.GiveAsset [E]"),
                    new PatchSpec(typeof(Patches.GenCommandGiveItemPatch), "CommandGive.giveItem [E]"),
                    new PatchSpec(typeof(Patches.GenCommandGiveFindByStringPatch), "CommandGive.FindByString [D]"),
                    new PatchSpec(typeof(Patches.GenInteractableFarmHarvestPatch), "InteractableFarm.ReceiveHarvestRequest [E]"),
                    new PatchSpec(typeof(Patches.GenCarepackageCollisionPatch), "Carepackage.OnCollisionEnter [E]"),
                    new PatchSpec(typeof(Patches.GenObjectDropperDropPatch), "InteractableObjectDropper.drop [E]"),
                    new PatchSpec(typeof(Patches.GenObjectRubbleUpdatePatch), "InteractableObjectRubble.updateRubble [E]"),
                    new PatchSpec(typeof(Patches.GenVehicleDropScrapPatch), "InteractableVehicle.DropScrapItems [E]"),
                    new PatchSpec(typeof(Patches.GenItemSpawnerSpawnPatch), "ItemSpawner.Spawn [E]"),
                    new PatchSpec(typeof(Patches.GenNpcRandomItemRewardPatch), "NPCRandomItemReward.GrantReward [E]"),
                    new PatchSpec(typeof(Patches.GenNpcItemRewardPatch), "NPCItemReward.GrantReward [E]"),

                    // D7: spawn-table selection refines the in-progress item generation frame to the
                    // bundle that authored the table, so the number the table just handed out is
                    // attributed to the table author instead of the outer referencer.
                    new PatchSpec(typeof(Patches.GenSpawnTablePickEntryPatch), "SpawnAsset.PickRandomEntry [E]"),

                    // C-2: every item table draw starts from the entry's own referencer again, so a D7
                    // refinement from the previous item's spawn table cannot leak into the next item
                    // of a map generateItems/respawnItems batch.
                    new PatchSpec(typeof(Patches.GenItemTableGetItemPatch), "ItemTable.getItem [C-2]"),

                    // C-1: start the asynchronous workshop dependency lookup as soon as a workshop map
                    // starts loading (Level.load sets Level.info before the loading coroutine runs).
                    new PatchSpec(typeof(Patches.LevelLoadDependencyPrefetchPatch), "Level.load [C-1]"),

                    // G line (task-3): the connection handshake. Registered as one group - the two write
                    // hooks append the payload to an existing message and the two read hooks judge the
                    // peer's payload - because a half-installed handshake is worse than none: a writer
                    // without a reader puts 100 unknown bytes in front of vanilla's field parsing on the
                    // other side.
                    new PatchSpec(typeof(Patches.HandshakeClientSendPatch), "NetMessages.SendMessageToServer(ReadyToConnect) [G]"),
                    new PatchSpec(typeof(Patches.HandshakeServerSendPatch), "NetMessages.SendMessageToClient(Verify) [G]"),
                    new PatchSpec(typeof(Patches.HandshakeServerReadPatch), "ServerMessageHandler_ReadyToConnect.ReadMessage [G]"),
                    new PatchSpec(typeof(Patches.HandshakeClientReadPatch), "ClientMessageHandler_Verify.ReadMessage [G]"),

                    // Layer 2 of the same gate: the packet intake itself. The read hooks above can only refuse
                    // the packets vanilla routes to them, so if either of those hooks fails to mount there is
                    // nothing left to judge a peer with. These two run on NetMessages' single intake method per
                    // direction, before dispatch, and only read one registration-time flag per packet.
                    new PatchSpec(typeof(Patches.HandshakeNetIntakeServerPatch), "NetMessages.ReceiveMessageFromClient [G]"),
                    new PatchSpec(typeof(Patches.HandshakeNetIntakeClientPatch), "NetMessages.ReceiveMessageFromServer [G]"),

                    // Layer 3: the connection entry points. They exist to notice that layer 2 is missing - each
                    // layer can only vouch for the one below it, and the ring closes because Plugin disarms the
                    // gate when any of them fails to mount.
                    new PatchSpec(typeof(Patches.HandshakeServerEntryCheckPatch), "ServerMessageHandler_ReadyToConnect.ReadMessage (entry) [G]"),
                    new PatchSpec(typeof(Patches.HandshakeClientEntryCheckPatch), "Provider.connect (entry) [G]"),

                    // Lifecycle extras around the gate (not part of the all-or-nothing ring): the per-connection
                    // negotiation state has to die with the connection, and the client has to have a table
                    // before it announces one.
                    new PatchSpec(typeof(Patches.WorkshopSessionScopePatch), "Assets.ApplyServerAssetMapping (client scope)"),
                    new PatchSpec(typeof(Patches.HandshakeDisconnectResetPatch), "Provider.disconnect (reset) [G]"),
                    new PatchSpec(typeof(Patches.HandshakeClientPreConnectIndexPatch), "Provider.onLevelLoaded (pre-connect index) [G]"),

                    // H line (task-4): identity on the inventory channels. The two write-side hooks remember
                    // the Item at the business call site (the only place the ItemJar still exists) and append
                    // the tail after vanilla finished writing. Registered as one group with the intake hooks:
                    // a writer without a reader would put a tail in front of nothing, and a reader without a
                    // writer would look for a tail that is never sent.
                    new PatchSpec(typeof(Patches.WireItemAddSendPrefixPatch), "PlayerInventory.sendItemAdd [H]"),
                    new PatchSpec(typeof(Patches.WireItemAddWritePostfixPatch), "PlayerInventory_NetMethods.ReceiveItemAdd_Write [H]"),

                    // D13: the read side stamps at PLACEMENT time instead of after the message. Items.addItem
                    // runs before the ItemJar constructor asks for the asset, so the correct asset still
                    // decides the jar size and which slots get marked occupied; a post-message stamp would be
                    // too late for both, and could not map message ordinals onto a merged jar list at all.
                    // The three read scopes bracket the three inventory messages that carry items.
                    new PatchSpec(typeof(Patches.WireIntakeBindPatch), "Items.addItem [H]"),
                    new PatchSpec(typeof(Patches.WireIntakeItemAddReadPatch), "PlayerInventory_NetMethods.ReceiveItemAdd_Read [H]"),
                    new PatchSpec(typeof(Patches.WireIntakeInventoryReadPatch), "PlayerInventory_NetMethods.ReceiveInventory_Read [H]"),
                    new PatchSpec(typeof(Patches.WireIntakeStoragingReadPatch), "PlayerInventory_NetMethods.ReceiveStoraging_Read [H]"),

                    // B/B' line (task-4): identity on the two batch inventory channels. A single-item message
                    // can be stamped after the fact, but a batch message arrives as one page-worth of slots in
                    // one call, so the reader has no per-item moment to hang a stamp on and the writer has no
                    // per-item moment to remember an identity. Both directions therefore bracket the whole
                    // message: the write side snapshots the jar order vanilla is about to write and appends one
                    // tail afterwards, the read side walks the same slots and binds by flat entry index.
                    new PatchSpec(typeof(Patches.WireBulkInventoryWritePatch), "SendInventory_Write [B]"),
                    new PatchSpec(typeof(Patches.WireBulkStoragingWritePatch), "SendStoraging_Write [B']"),

                    // Page arming. Resizing a page while the batch body is still arriving runs item callbacks
                    // that place items of their own; those must not consume the body's binding ordinals. This
                    // hook is an OPTIONAL enhancement and is deliberately NOT part of the handshake predicate
                    // sets below: if it fails to mount, batch messages degrade to "carried without identity"
                    // rather than disarming the R6 gate and refusing every player.
                    new PatchSpec(typeof(Patches.WireBulkResizeArmPatch), "Items.resize (page arming) [B]"),
                    // F line (task-2 phase 2): barricade state reaching the wire. The stored state keeps its
                    // full bytes; only the network write boundary projects back to what a vanilla reader can
                    // frame, and only on a dedicated server whose remotes are vanilla installs.
                    new PatchSpec(typeof(Patches.BarricadeManagerSendMultipleWritePatch), "BarricadeManager.SendMultipleBarricades_Write [F]"),
                    new PatchSpec(typeof(Patches.BarricadeManagerReceiveSingleBarricadeWritePatch), "BarricadeManager_NetMethods.ReceiveSingleBarricade_Write [F]"),

                    // D/E batch read side (fix5 §3.1): these two classes carry [HarmonyPatch] and were written
                    // for the read path, but nothing ever registered them. The gate asked for the "batch count
                    // anchor" and the "spawn barricade hooks", so every client/singleplayer session reported
                    // both as missing and the whole extended-carrying path stayed off.
                    new PatchSpec(typeof(Patches.W4ReadSidePatches.BarricadeManagerReceiveMultiplePatch), "#13a ReceiveMultipleBarricades [read]"),
                    new PatchSpec(typeof(Patches.W4ReadSidePatches.BarricadeManagerSpawnBarricadePatch), "#14 spawnBarricade [read]"),

                    // C line (task-2 phase 3): identity on the world item page. A dedicated server sends the
                    // items of a region as one SendItems page; the client turns that page back into Items in
                    // a later frame, far away from the message. Three hooks therefore cooperate: the writer
                    // appends a tail indexed by flat page entry, the reader proves the body it walked and
                    // parks one pending binding per entry, and the spawn call site consumes the binding when
                    // the item is finally constructed. The three cancel hooks drop pending bindings whose
                    // vanilla queue entry can no longer turn into a spawn.
                    new PatchSpec(typeof(Patches.WorldSendItemsWritePatch), "SendItems_Write [C]"),
                    new PatchSpec(typeof(Patches.WorldReceiveItemsPatch), "ReceiveItems [C]"),
                    new PatchSpec(typeof(Patches.WorldSpawnItemPatch), "spawnItem [C]"),
                    new PatchSpec(typeof(Patches.WorldCancelRegionPatch), "CancelInstantiationsInRegion [C]"),
                    new PatchSpec(typeof(Patches.WorldCancelInstancePatch), "CancelInstantiationByInstanceId [C]"),

                    // ---- D/E read side (design §1 / §7.5: the 17 previously unregistered classes) ----
                    new PatchSpec(typeof(Patches.HumanClothesSetShirtPatch), "HumanClothes.set_shirt [#15 slot 0]"),
                    new PatchSpec(typeof(Patches.HumanClothesSetPantsPatch), "HumanClothes.set_pants [#15 slot 1]"),
                    new PatchSpec(typeof(Patches.HumanClothesSetHatPatch), "HumanClothes.set_hat [#15 slot 2]"),
                    new PatchSpec(typeof(Patches.HumanClothesSetBackpackPatch), "HumanClothes.set_backpack [#15 slot 3]"),
                    new PatchSpec(typeof(Patches.HumanClothesSetVestPatch), "HumanClothes.set_vest [#15 slot 4]"),
                    new PatchSpec(typeof(Patches.HumanClothesSetMaskPatch), "HumanClothes.set_mask [#15 slot 5]"),
                    new PatchSpec(typeof(Patches.HumanClothesSetGlassesPatch), "HumanClothes.set_glasses [#15 slot 6]"),
                    new PatchSpec(typeof(Patches.InteractableMannequinReceiveUpdatePatch), "InteractableMannequin.ReceiveUpdate [#11]"),
                    new PatchSpec(typeof(Patches.InteractableStorageReceiveDisplayPatch), "InteractableStorage.ReceiveDisplay [#10]"),
                    new PatchSpec(typeof(Patches.InteractableStorageRefreshDisplayPatch), "InteractableStorage.refreshDisplay [#10c]"),
                    new PatchSpec(typeof(Patches.MannequinReceiveUpdateRequestPatch), "mannequin request hooks [#16 W0c]"),
                    new PatchSpec(typeof(Patches.BarricadeStorageDisplaySendPatch), "BarricadeManager.sendStorageDisplay [W0a]"),
                    new PatchSpec(typeof(Patches.PlayerEquipmentSendSlotPatch), "PlayerEquipment.sendSlot [W0b]"),
                    new PatchSpec(typeof(Patches.PlayerEquipmentReceiveSlotPatch), "PlayerEquipment.ReceiveSlot [#9]"),
                    new PatchSpec(typeof(Patches.PlayerEquipmentReceiveSlotWritePatch), "ReceiveSlot_Write [#8]"),
                    new PatchSpec(typeof(Patches.PlayerEquipmentUpdateSlotPatch), "PlayerEquipment.updateSlot [#9b]"),
                    new PatchSpec(typeof(Patches.PlayerEquipmentServerEquipUseablePatch), "PlayerEquipment.ServerEquip [Equip]"),
                    new PatchSpec(typeof(Patches.PlayerEquipmentBindHotkeyUseablePatch), "PlayerEquipment.bindHotkey [Equip]"),
                    new PatchSpec(typeof(Patches.PlayerDashboardInventoryUIOpenSelectionUseablePatch), "PlayerDashboardInventoryUI.openSelection [Equip]"),
                    new PatchSpec(typeof(Patches.ItemToolCheckUseablePatch), "ItemTool.checkUseable [Equip]"),
                    new PatchSpec(typeof(Patches.CarrierWorldSpawnDeliveryPatch), "spawnBarricade/world spawn [S1-S2]"),
                    new PatchSpec(typeof(Patches.WorldClearNetworkStuffPatch), "ClearNetworkStuff [C]")
                };

                UnboundIdCommandRegistrar.EnsureRegistered();
                try
                {
                    Rc8SourceRuntime.Initialize();
                }
                catch (Exception exception)
                {
                    SafeLogWarning("RC8 source runtime initialization failed: " + exception.Message);
                }
                try
                {
                    if (!Rc8CommandRegistrar.EnsureRegistered())
                    {
                        if (!string.IsNullOrEmpty(Rc8CommandRegistrar.LastFailure))
                        {
                            SafeLogWarning("id command could not be registered in Awake: " + Rc8CommandRegistrar.LastFailure);
                        }
                    }
                }
                catch (Exception exception)
                {
                    SafeLogWarning("RC8 id command registration failed in Awake: " + exception.Message);
                }
                IndexService.MarkDirty("plugin awake");
                UnboundIDSurvivor.ResetWatchdogTimer();
                UnboundIDSurvivor.EnsureInstalled();

                SafeLog("UnboundID ready. Diagnostics directory: " + DiagnosticLog.GetDirectory());
            }
            catch (Exception exception)
            {
                SafeLogError("UnboundID Awake failed (the plugin will stay inert): " + exception);
            }
        }

        private static int ApplyAllRegisteredPatchesCore()
        {
            if (sharedHarmony == null)
            {
                sharedHarmony = new Harmony(HarmonyId);
            }

            if (Instance != null)
            {
                Instance.harmony = sharedHarmony;
            }

            PatchSpec[] specs = registeredPatchSpecs;
            if (specs == null)
            {
                return 0;
            }

            bool handshakeComplete = true;
            bool readHooksMounted = true;
            bool netIntakeMounted = true;
            bool entryCheckMounted = true;
            bool resizeHookMounted = true;
            for (int i = 0; i < specs.Length; i++)
            {
                if (PatchSafelyStatic(sharedHarmony, specs[i].PatchType, specs[i].Label))
                {
                    continue;
                }

                if (IsHandshakePatch(specs[i].PatchType))
                {
                    handshakeComplete = false;
                }

                if (IsHandshakeReadHook(specs[i].PatchType))
                {
                    readHooksMounted = false;
                }
                else if (IsHandshakeIntakeGate(specs[i].PatchType))
                {
                    netIntakeMounted = false;
                }
                else if (IsHandshakeEntryCheck(specs[i].PatchType))
                {
                    entryCheckMounted = false;
                }

                // Optional, and tracked separately from the four handshake layers on purpose: nothing here
                // may disarm the gate. It is reported to the intake service so that a missing hook makes the
                // batch reader treat the message as carrying no identity instead of binding against a page
                // that is being resized underneath it.
                if (IsBulkResizeHook(specs[i].PatchType))
                {
                    resizeHookMounted = false;
                }
            }

            // Design §4.1 / §4.1c: the gate is armed by exactly ONE place - PublishReadiness below. Arming it
            // here as well would let a fault published afterwards fail to take effect, because the second call
            // would re-open a gate the fault had just closed.

            // Design §3.3 / §7.2: the two targets whose types are not public are patched dynamically.
            // Design §19.1: the carrier classifier needs the Unity asset system, which only exists in-game. It is
            // injected here rather than referenced statically so the offline harness never touches that type.
            Net.CarrierBatchBarricade.InstallAssetLookup(
                new System.Func<System.Guid, SDG.Unturned.Asset>(
                    Net.CarrierBatchBarricade.ProductionFindAssetByGuid));

            bool dynamicHooksMounted = Patches.W4ReadSidePatches.PlaceableInstantiationAddPatch
                .TryInstall(sharedHarmony);
            dynamicHooksMounted &= Patches.PimCancellationPatches.TryInstallAll(sharedHarmony);

            // D/E readiness (design §7.7.3): the carrier hooks must be judged by what is actually mounted, and the
            // host role decides which client-only targets are even required (a U3DS server has no updateSlot
            // body to hook). The role is read once here through the existing formatter, so CarrierWireGate itself
            // never references HostRoleProbe or Dedicator.
            bool isDedicatedServer = string.Equals(
                Diagnostics.ReportFormatter.DescribeHost(), "dedicated server", StringComparison.Ordinal);
            string missingCarrierHooks;
            bool carrierHooksReady = Net.CarrierWireGate.EvaluateReadiness(
                isDedicatedServer, HarmonyId, out missingCarrierHooks);
            if (!carrierHooksReady)
            {
                SafeLogWarning("D/E carrier hooks incomplete (" + missingCarrierHooks
                    + "); extended carrying stays off for this session");
            }

            // Design §4.1c: handshakeComplete is folded in here, so a hook-complete but unnegotiated session
            // still reports not-ready. dynamicHooksMounted is part of "ready" because two of the W4 read-side
            // targets can only be mounted dynamically.
            Net.CarrierWireGate.PublishReadiness(
                carrierHooksReady && dynamicHooksMounted, handshakeComplete, missingCarrierHooks);

            // Per-layer facts, for the wording the player sees. A missing read hook and a read hook that is
            // only standing down because the packet gate is missing are different faults with different fixes,
            // so the gate reports which layer is actually absent instead of a single vague refusal.
            Handshake.HandshakeSession.SetMountedHooks(readHooksMounted, netIntakeMounted, entryCheckMounted);

            // Tell the batch reader whether the page-arming hook is actually there. Without it the reader
            // would still parse a body whose page dimensions can change mid-message, and the flat entry
            // numbers would no longer line up with what the writer snapped - a wrong identity, which is worse
            // than a missing one. So the reader refuses the body in that case (EmptyFramesMissingHook).
            Net.WireIdentityIntake.SetResizeHookMounted(resizeHookMounted);
            if (!handshakeComplete)
            {
                SafeLogError("UnboundID handshake patches did not all mount; players will be refused until"
                    + " this is fixed. See the patch failures logged above.");
            }

            if (!b2DegradationWarningLogged)
            {
                b2DegradationWarningLogged = true;
                SafeLogWarning("UI/planner generic context coverage disabled (B2) [KNOWN_DEGRADATION_UI_PLANNER]");
            }

            return CountActivePatchedMethodsCore();
        }

        private static int CountActivePatchedMethodsCore()
        {
            if (sharedHarmony == null)
            {
                return 0;
            }

            int count = 0;
            foreach (System.Reflection.MethodBase method in sharedHarmony.GetPatchedMethods())
            {
                if (method != null)
                {
                    count++;
                }
            }

            return count;
        }

        private static void UnpatchAllPatchesCore()
        {
            if (sharedHarmony != null)
            {
                sharedHarmony.UnpatchSelf();
                sharedHarmony = null;
            }

            if (Instance != null)
            {
                Instance.harmony = null;
            }
        }

        /// <summary>
        /// Applies one patch class. Returns false when it did not mount: most patches are optional extras, but
        /// the handshake group is not, so the caller needs to know rather than read the log afterwards.
        /// </summary>
        private static bool PatchSafelyStatic(Harmony targetHarmony, Type patchType, string label)
        {
            try
            {
                targetHarmony.PatchAll(patchType);
                SafeLog("Patched " + label + ".");
                return true;
            }
            catch (Exception exception)
            {
                SafeLogError("Failed to patch " + label + ": " + exception);
                return false;
            }
        }

        /// <summary>
        /// True for every class that makes up the connection handshake. They are all-or-nothing: a writer
        /// without a reader leaves 100 unknown bytes in front of vanilla's field parsing, a reader without a
        /// writer rejects every peer for a payload that is never sent, and either of the two outer layers
        /// without the layer it vouches for is a gate with a known hole. Failing any of these disarms the
        /// gate, so the layers that did mount refuse instead of admitting everyone.
        /// </summary>
        private static bool IsHandshakePatch(Type patchType)
        {
            return IsHandshakeWriteHook(patchType)
                || IsHandshakeReadHook(patchType)
                || IsHandshakeIntakeGate(patchType)
                || IsHandshakeEntryCheck(patchType);
        }

        private static bool IsHandshakeWriteHook(Type patchType)
        {
            return patchType == typeof(Patches.HandshakeClientSendPatch)
                || patchType == typeof(Patches.HandshakeServerSendPatch);
        }

        /// <summary>
        /// Layer 1: the two hooks that judge the peer's payload on the vanilla read that carries it.
        /// </summary>
        private static bool IsHandshakeReadHook(Type patchType)
        {
            return patchType == typeof(Patches.HandshakeServerReadPatch)
                || patchType == typeof(Patches.HandshakeClientReadPatch);
        }

        /// <summary>
        /// Layer 2: the packet intake. Separate from layer 1 because it is what still works when layer 1 is
        /// gone - the whole point of mounting it on a different method.
        /// </summary>
        private static bool IsHandshakeIntakeGate(Type patchType)
        {
            return patchType == typeof(Patches.HandshakeNetIntakeServerPatch)
                || patchType == typeof(Patches.HandshakeNetIntakeClientPatch);
        }

        /// <summary>
        /// Layer 3: the connection entry checks. They only vouch for layer 2, which is why they are a
        /// different set from the layer-2 class list.
        /// </summary>
        private static bool IsHandshakeEntryCheck(Type patchType)
        {
            return patchType == typeof(Patches.HandshakeServerEntryCheckPatch)
                || patchType == typeof(Patches.HandshakeClientEntryCheckPatch);
        }

        /// <summary>
        /// The optional page-arming hook of the batch read path. Tracked outside the four handshake layers:
        /// its absence degrades identity carrying on batch messages, and must never disarm the gate.
        /// </summary>
        private static bool IsBulkResizeHook(Type patchType)
        {
            return patchType == typeof(Patches.WireBulkResizeArmPatch);
        }

        private static void SubscribeStaticEventsCore()
        {
            try
            {
                Assets.onAssetsRefreshed -= HandleAssetsRefreshed;
                Assets.onAssetsRefreshed += HandleAssetsRefreshed;
                IndexService.Rebuilt -= HandleIndexRebuilt;
                IndexService.Rebuilt += HandleIndexRebuilt;
                SceneManager.sceneLoaded -= HandleSceneLoaded;
                SceneManager.sceneLoaded += HandleSceneLoaded;
                Application.quitting -= HandleApplicationQuitting;
                Application.quitting += HandleApplicationQuitting;
                SafeLog("Subscribed static handlers for SceneManager.sceneLoaded, Assets.onAssetsRefreshed, and IndexService.Rebuilt.");
            }
            catch (Exception exception)
            {
                SafeLogError("Failed to subscribe static lifecycle handlers: " + exception);
            }
        }

        private static void UnsubscribeStaticEventsCore()
        {
            try
            {
                IndexService.Rebuilt -= HandleIndexRebuilt;
                Assets.onAssetsRefreshed -= HandleAssetsRefreshed;
                SceneManager.sceneLoaded -= HandleSceneLoaded;
                Application.quitting -= HandleApplicationQuitting;
            }
            catch (Exception exception)
            {
                SafeLogWarning("UnboundID could not unsubscribe static handlers cleanly: " + exception);
            }
        }

        private static void HandleSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            try
            {
                UnboundIDSurvivor.EnsureInstalled(scene);
            }
            catch (Exception exception)
            {
                SafeLogWarning("UnboundID HandleSceneLoaded failed: " + exception);
            }
        }

        private static void HandleApplicationQuitting()
        {
            Lifecycle.MarkQuitting();
        }

        private static void HandleAssetsRefreshed()
        {
            try
            {
                IndexService.MarkDirty("Assets.onAssetsRefreshed");
                UnboundIDSurvivor.ResetWatchdogTimer();
            }
            catch (Exception exception)
            {
                SafeLogWarning("UnboundID asset refresh handler failed: " + exception);
            }
        }

        private static void HandleIndexRebuilt()
        {
            IdentityIndex index = IndexService.Index;
            if (index == null)
            {
                return;
            }

            // RC8 source-number sync is independent: alias table null/failure must never block it,
            // and its own failure must not break the existing alias sync below.
            try
            {
                Rc8SourceRuntime.SyncFromIndex(index);
            }
            catch (Exception exception)
            {
                SafeLogWarning("RC8 source-number sync on IndexService.Rebuilt failed: " + exception);
            }

            try
            {
                string dataDirectory = DiagnosticLog.GetDirectory();
                AliasLoadStatus loadStatus;
                string loadNote;
                SourceAliasTable table = PlayerInventoryCodecBridge.GetOrLoadSharedAliasTable(
                    dataDirectory,
                    out loadStatus,
                    out loadNote);
                if (table == null)
                {
                    return;
                }

                string aliasFilePath = SourceAliasTable.GetDefaultFilePath(dataDirectory);
                bool saved;
                string saveError;
                int added = table.SyncFromIndexAndSave(index, aliasFilePath, out saved, out saveError);
                if (added > 0)
                {
                    SafeLog(
                        "SourceAliasTable auto-registered " + added + " GUID alias(es) on index #"
                        + IndexService.BuildCount
                        + (saved ? "; persisted to " + aliasFilePath : "; save failed: " + saveError));
                }
            }
            catch (Exception exception)
            {
                SafeLogWarning("SourceAliasTable sync on IndexService.Rebuilt failed: " + exception);
            }
        }

        private void OnApplicationQuit()
        {
            Lifecycle.MarkQuitting();
        }

        private void OnDestroy()
        {
            try
            {
                harmony = null;
                Lifecycle.OnPluginShellDestroyed(
                    CreateLifecycleCallbacks(),
                    delegate
                    {
                        if (Instance == this)
                        {
                            Instance = null;
                        }
                    });
            }
            catch (Exception exception)
            {
                SafeLogWarning("UnboundIDPlugin.OnDestroy failed: " + exception);
            }
        }
    }
}