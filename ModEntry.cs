using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;
using StardewValley.GameData.BigCraftables;
using StardewValley.ItemTypeDefinitions;
using StardewValley.Objects;
using Object = StardewValley.Object;

namespace SmokedFishRack
{
    /// <summary>
    /// Adds a craftable smoked fish rack:
    /// - crafted from wood + fiber, 2 fish slots per rack;
    /// - fish placed today become vanilla smoked fish on the next morning (no coal needed);
    /// - orthogonally adjacent racks form one linked group;
    /// - clicking with fish fills every empty slot in the group, clicking collects all ready smoked fish.
    /// </summary>
    public sealed class ModEntry : Mod
    {
        private const string RackItemId = "z9x9z.SmokedFishRack";
        private const string RackQualifiedId = "(BC)z9x9z.SmokedFishRack";
        private const string RecipeKey = "z9x9z.SmokedFishRack";
        private const string SmokedFishQualifiedId = "(O)SmokedFish";

        private const string Slot0Key = "z9x9z.SmokedFishRack/slot0";
        private const string Slot1Key = "z9x9z.SmokedFishRack/slot1";
        private const int SlotCount = 2;
        private const int FrameWidth = 16;
        private const int FrameHeight = 32;

        // Wood 30 + Fiber 20 -> 1 rack, big craftable, learned by default, display name.
        // Format: ingredients / unused / output / bigCraftable / conditions / displayName.
        private const string RecipeData = "388 30 771 20/Home/z9x9z.SmokedFishRack 1/true/default/熏鱼架";

        private static readonly string[] SlotKeys = { Slot0Key, Slot1Key };
        private static readonly Dictionary<string, Item> BubbleIconCache = new Dictionary<string, Item>();
        private static IMonitor MonitorInstance;

        private Harmony _harmony;

        public override void Entry(IModHelper helper)
        {
            MonitorInstance = this.Monitor;

            helper.Events.Content.AssetRequested += this.OnAssetRequested;
            helper.Events.GameLoop.DayStarted += this.OnDayStarted;
            helper.Events.GameLoop.GameLaunched += this.OnGameLaunched;

            this._harmony = new Harmony(this.ModManifest.UniqueID);
            this.ApplyPatches();
        }

        private void ApplyPatches()
        {
            try
            {
                MethodInfo dropIn = AccessTools.Method(typeof(Object), nameof(Object.performObjectDropInAction), new[] { typeof(Item), typeof(bool), typeof(Farmer), typeof(bool) });
                if (dropIn != null)
                    this._harmony.Patch(dropIn, prefix: new HarmonyMethod(typeof(ModEntry), nameof(PerformObjectDropInPrefix)));
                else
                    this.Monitor.Log("未找到 Object.performObjectDropInAction，熏鱼架无法放入鱼。", LogLevel.Error);

                MethodInfo check = AccessTools.Method(typeof(Object), nameof(Object.checkForAction), new[] { typeof(Farmer), typeof(bool) });
                if (check != null)
                    this._harmony.Patch(check, prefix: new HarmonyMethod(typeof(ModEntry), nameof(CheckForActionPrefix)));
                else
                    this.Monitor.Log("未找到 Object.checkForAction，熏鱼架无法收取熏鱼。", LogLevel.Error);

                MethodInfo remove = AccessTools.Method(typeof(Object), "performRemoveAction", Type.EmptyTypes);
                if (remove != null)
                    this._harmony.Patch(remove, postfix: new HarmonyMethod(typeof(ModEntry), nameof(PerformRemoveActionPostfix)));

                MethodInfo draw = AccessTools.Method(typeof(Object), nameof(Object.draw), new[] { typeof(SpriteBatch), typeof(int), typeof(int), typeof(float) });
                if (draw != null)
                    this._harmony.Patch(draw, prefix: new HarmonyMethod(typeof(ModEntry), nameof(DrawPrefix)));
                else
                    this.Monitor.Log("未找到 Object.draw，熏鱼架将使用默认样式绘制。", LogLevel.Warn);
            }
            catch (Exception ex)
            {
                this.Monitor.Log($"初始化熏鱼架补丁失败：{ex}", LogLevel.Error);
            }
        }

        // ---------------------------------------------------------------------
        // Data assets
        // ---------------------------------------------------------------------

        private void OnAssetRequested(object sender, AssetRequestedEventArgs e)
        {
            if (e.NameWithoutLocale.IsEquivalentTo("Data/BigCraftables"))
            {
                e.Edit(asset =>
                {
                    IDictionary<string, BigCraftableData> data = asset.AsDictionary<string, BigCraftableData>().Data;
                    data[RackItemId] = new BigCraftableData
                    {
                        Name = "Smoked Fish Rack",
                        DisplayName = "熏鱼架",
                        Description = "用木头和纤维搭成的熏鱼架，可以放上两条鱼，第二天清晨熏制成熏鱼（不需要煤炭）。相邻的熏鱼架会连在一起：拿着鱼点击可一次放满所有相连的架子，点击一次即可收取全部熏鱼。",
                        Price = 0,
                        Fragility = 0,
                        CanBePlacedOutdoors = true,
                        CanBePlacedIndoors = true,
                        Texture = this.Helper.ModContent.GetInternalAssetName("assets/rack.png").Name,
                        SpriteIndex = 0,
                        ContextTags = new List<string> { "z9x9z_smoked_fish_rack" }
                    };
                });
            }
            else if (e.NameWithoutLocale.IsEquivalentTo("Data/CraftingRecipes"))
            {
                e.Edit(asset =>
                {
                    IDictionary<string, string> data = asset.AsDictionary<string, string>().Data;
                    data[RecipeKey] = RecipeData;
                });
            }
        }

        private void OnGameLaunched(object sender, GameLaunchedEventArgs e)
        {
            try
            {
                ParsedItemData itemData = ItemRegistry.GetDataOrErrorItem(RackQualifiedId);
                if (itemData.IsErrorItem)
                    this.Monitor.Log("熏鱼架物品数据解析失败（错误物品），请检查安装是否完整。", LogLevel.Warn);
                else
                    this.Monitor.Log($"熏鱼架已加载：{itemData.DisplayName}（{itemData.QualifiedItemId}）", LogLevel.Trace);
            }
            catch (Exception ex)
            {
                this.Monitor.Log($"启动检查失败：{ex.Message}", LogLevel.Trace);
            }
        }

        // ---------------------------------------------------------------------
        // Day transition: raw fish -> smoked fish
        // ---------------------------------------------------------------------

        private void OnDayStarted(object sender, DayStartedEventArgs e)
        {
            try
            {
                if (Game1.locations == null)
                    return;

                int converted = 0;
                foreach (GameLocation location in Game1.locations)
                {
                    if (location?.objects == null)
                        continue;

                    foreach (Object obj in location.objects.Values)
                    {
                        if (!IsRack(obj))
                            continue;

                        for (int i = 0; i < SlotCount; i++)
                        {
                            if (TryGetSlot(obj, i, out RackSlot slot) && !slot.Ready)
                            {
                                SetSlot(obj, i, new RackSlot(slot.FishId, slot.Quality, true));
                                converted++;
                            }
                        }
                    }
                }

                if (converted > 0)
                {
                    this.Monitor.Log($"新的一天：熏鱼架上有 {converted} 条鱼熏制完成。", LogLevel.Trace);
                    try
                    {
                        Item icon = ItemRegistry.Create(SmokedFishQualifiedId, 1, 0);
                        Game1.addHUDMessage(new HUDMessage("熏鱼架上的鱼已熏制完成", 3500f)
                        {
                            messageSubject = icon,
                            number = converted
                        });
                    }
                    catch
                    {
                        // HUD notification is best-effort only.
                    }
                }
            }
            catch (Exception ex)
            {
                this.Monitor.Log($"每日熏鱼结算出错：{ex}", LogLevel.Error);
            }
        }

        // ---------------------------------------------------------------------
        // Slot storage (modData, persisted in saves and synced by SMAPI)
        // ---------------------------------------------------------------------

        private readonly struct RackSlot
        {
            public readonly string FishId;
            public readonly int Quality;
            public readonly bool Ready;

            public RackSlot(string fishId, int quality, bool ready)
            {
                this.FishId = fishId;
                this.Quality = quality;
                this.Ready = ready;
            }

            public bool IsEmpty => string.IsNullOrEmpty(this.FishId);
        }

        private static bool IsRack(Object obj)
        {
            return obj != null && obj.QualifiedItemId == RackQualifiedId;
        }

        private static bool IsSmokeableFish(Item item)
        {
            if (item is not Object fish || fish.bigCraftable.Value)
                return false;
            if (fish.Category != -4)
                return false;
            if (fish.QualifiedItemId == SmokedFishQualifiedId)
                return false;
            if (fish.preserve.Value.HasValue)
                return false;
            return true;
        }

        private static bool TryGetSlot(Object rack, int index, out RackSlot slot)
        {
            slot = default;
            if (rack?.modData == null)
                return false;
            if (!rack.modData.TryGetValue(SlotKeys[index], out string raw) || string.IsNullOrEmpty(raw))
                return false;

            string[] parts = raw.Split('|');
            if (parts.Length < 3 || string.IsNullOrEmpty(parts[0]))
                return false;
            if (!int.TryParse(parts[1], out int quality))
                quality = 0;
            slot = new RackSlot(parts[0], Math.Clamp(quality, 0, 4), parts[2] == "1");
            return true;
        }

        private static void SetSlot(Object rack, int index, RackSlot slot)
        {
            if (rack?.modData == null)
                return;
            if (slot.IsEmpty)
                rack.modData.Remove(SlotKeys[index]);
            else
                rack.modData[SlotKeys[index]] = $"{slot.FishId}|{slot.Quality}|{(slot.Ready ? 1 : 0)}";
        }

        // ---------------------------------------------------------------------
        // Connected group helpers (4-direction adjacent racks of the same type)
        // ---------------------------------------------------------------------

        private static List<Object> GetConnectedRacks(Object origin)
        {
            List<Object> group = new List<Object>();
            if (!IsRack(origin))
                return group;

            GameLocation location = origin.Location ?? Game1.currentLocation;
            if (location?.objects == null)
            {
                group.Add(origin);
                return group;
            }

            HashSet<Vector2> visited = new HashSet<Vector2>();
            Queue<Vector2> queue = new Queue<Vector2>();
            Vector2 start = origin.TileLocation;
            queue.Enqueue(start);
            visited.Add(start);

            while (queue.Count > 0)
            {
                Vector2 pos = queue.Dequeue();
                if (!location.objects.TryGetValue(pos, out Object obj) || !IsRack(obj))
                    continue;

                group.Add(obj);
                Enqueue(pos + new Vector2(1f, 0f));
                Enqueue(pos + new Vector2(-1f, 0f));
                Enqueue(pos + new Vector2(0f, 1f));
                Enqueue(pos + new Vector2(0f, -1f));
            }

            if (group.Count == 0)
                group.Add(origin);

            group.Sort((a, b) =>
            {
                int byY = a.TileLocation.Y.CompareTo(b.TileLocation.Y);
                return byY != 0 ? byY : a.TileLocation.X.CompareTo(b.TileLocation.X);
            });
            return group;

            void Enqueue(Vector2 tile)
            {
                if (visited.Add(tile))
                    queue.Enqueue(tile);
            }
        }

        private static bool HasAdjacentRack(Object rack)
        {
            GameLocation location = rack?.Location;
            if (location?.objects == null)
                return false;

            Vector2 pos = rack.TileLocation;
            return IsRackAt(location, pos + new Vector2(1f, 0f))
                || IsRackAt(location, pos + new Vector2(-1f, 0f))
                || IsRackAt(location, pos + new Vector2(0f, 1f))
                || IsRackAt(location, pos + new Vector2(0f, -1f));
        }

        private static bool IsRackAt(GameLocation location, Vector2 tile)
        {
            return location.objects.TryGetValue(tile, out Object obj) && IsRack(obj);
        }

        private static bool HasAnyReadyInGroup(Object rack)
        {
            foreach (Object r in GetConnectedRacks(rack))
            {
                for (int i = 0; i < SlotCount; i++)
                {
                    if (TryGetSlot(r, i, out RackSlot slot) && slot.Ready)
                        return true;
                }
            }
            return false;
        }

        // ---------------------------------------------------------------------
        // Placing fish: performObjectDropInAction prefix
        // ---------------------------------------------------------------------

        private static bool PerformObjectDropInPrefix(Object __instance, Item dropInItem, bool probe, Farmer who, bool returnFalseIfItemConsumed, ref bool __result)
        {
            if (!IsRack(__instance))
                return true;

            try
            {
                if (probe)
                {
                    __result = CanPlaceFish(__instance, dropInItem);
                    return false;
                }

                if (who == null || dropInItem == null || !IsSmokeableFish(dropInItem))
                {
                    __result = false;
                    return false;
                }

                int placed = PlaceFishIntoGroup(__instance, dropInItem, who);
                if (placed > 0)
                {
                    // We consumed the items ourselves; mirror vanilla semantics so GameLocation
                    // does not call reduceActiveItemByOne again.
                    Object.ConsumeInventoryItem(who, dropInItem, placed);
                    __result = !returnFalseIfItemConsumed;
                }
                else
                {
                    __result = false;
                }
                return false;
            }
            catch (Exception ex)
            {
                MonitorInstance?.Log($"熏鱼架放鱼出错：{ex}", LogLevel.Error);
                __result = false;
                return false;
            }
        }

        private static bool CanPlaceFish(Object rack, Item dropInItem)
        {
            if (!IsSmokeableFish(dropInItem) || dropInItem.Stack <= 0)
                return false;

            foreach (Object r in GetConnectedRacks(rack))
            {
                for (int i = 0; i < SlotCount; i++)
                {
                    if (!TryGetSlot(r, i, out _))
                        return true;
                }
            }
            return false;
        }

        /// <summary>Fill empty slots across the connected group, one fish per slot.</summary>
        private static int PlaceFishIntoGroup(Object rack, Item fishStack, Farmer who)
        {
            int remaining = fishStack.Stack;
            if (remaining <= 0)
                return 0;

            string fishId = fishStack.QualifiedItemId;
            int quality = Math.Clamp(fishStack.Quality, 0, 4);
            int placed = 0;

            foreach (Object r in GetConnectedRacks(rack))
            {
                if (remaining <= 0)
                    break;

                for (int i = 0; i < SlotCount && remaining > 0; i++)
                {
                    if (TryGetSlot(r, i, out _))
                        continue;

                    SetSlot(r, i, new RackSlot(fishId, quality, false));
                    remaining--;
                    placed++;
                }
            }

            if (placed > 0)
            {
                Game1.playSound("dwop");
                if (rack.Location != null)
                {
                    // Small puff at the clicked rack for feedback.
                    Vector2 pixel = rack.TileLocation * 64f + new Vector2(32f, 32f);
                    Utility.addSmokePuff(rack.Location, pixel + new Vector2(0f, -36f), 350);
                }
            }
            return placed;
        }

        // ---------------------------------------------------------------------
        // Collecting / clicking: checkForAction prefix
        // ---------------------------------------------------------------------

        private static bool CheckForActionPrefix(Object __instance, Farmer who, bool justCheckingForActivity, ref bool __result)
        {
            if (!IsRack(__instance))
                return true;

            try
            {
                if (justCheckingForActivity)
                {
                    __result = HasAnyReadyInGroup(__instance);
                    return false;
                }

                if (who == null)
                {
                    __result = false;
                    return false;
                }

                __result = CollectReadyFish(__instance, who);
                return false;
            }
            catch (Exception ex)
            {
                MonitorInstance?.Log($"熏鱼架交互出错：{ex}", LogLevel.Error);
                __result = false;
                return false;
            }
        }

        private static bool CollectReadyFish(Object rack, Farmer who)
        {
            bool handled = false;
            bool anyFailed = false;

            foreach (Object r in GetConnectedRacks(rack))
            {
                for (int i = 0; i < SlotCount; i++)
                {
                    if (!TryGetSlot(r, i, out RackSlot slot) || !slot.Ready)
                        continue;

                    handled = true;
                    Item smoked = CreateSmokedFish(r, slot.FishId, slot.Quality, who);
                    if (smoked == null)
                    {
                        anyFailed = true;
                        continue;
                    }

                    if (who.addItemToInventoryBool(smoked))
                    {
                        SetSlot(r, i, default);
                    }
                    else
                    {
                        anyFailed = true;
                    }
                }
            }

            if (handled && !anyFailed)
                Game1.playSound("coin");

            if (anyFailed)
            {
                Game1.showRedMessage("背包已满，无法收取全部熏鱼。");
                if (!handled)
                    return false;
            }

            return handled;
        }

        /// <summary>
        /// Convert a stored raw fish into the vanilla smoked fish item using the same object type definition
        /// method as the vanilla Fish Smoker's FLAVORED_ITEM output (same color, price x2, quality, preserve fields).
        /// </summary>
        private static Item CreateSmokedFish(Object rack, string fishQualifiedId, int quality, Farmer who)
        {
            try
            {
                if (string.IsNullOrEmpty(fishQualifiedId) || !ItemRegistry.Exists(fishQualifiedId))
                    return null;

                Item raw = ItemRegistry.Create(fishQualifiedId, 1, Math.Clamp(quality, 0, 4));
                if (raw is not Object rawFish || rawFish.Category != -4)
                    return null;

                Object smoked = ItemRegistry.GetObjectTypeDefinition().CreateFlavoredItem(Object.PreserveType.SmokedFish, rawFish);
                if (smoked != null)
                    return smoked;

                // Defensive fallback if the vanilla flavored-item factory returns null.
                Object fallback = new Object("SmokedFish", 1, isRecipe: false, price: -1, quality: Math.Clamp(quality, 0, 4));
                fallback.preserve.Value = Object.PreserveType.SmokedFish;
                fallback.preservedParentSheetIndex.Value = rawFish.ItemId;
                return fallback;
            }
            catch (Exception ex)
            {
                MonitorInstance?.Log($"熏制鱼物品生成失败：{ex.Message}", LogLevel.Trace);
                return null;
            }
        }

        // ---------------------------------------------------------------------
        // Picking up / removing the rack: drop stored fish too
        // ---------------------------------------------------------------------

        private static void PerformRemoveActionPostfix(Object __instance)
        {
            if (!IsRack(__instance))
                return;

            try
            {
                bool hasAny = false;
                for (int i = 0; i < SlotCount; i++)
                {
                    if (TryGetSlot(__instance, i, out _))
                    {
                        hasAny = true;
                        break;
                    }
                }
                if (!hasAny)
                    return;

                GameLocation location = __instance.Location ?? Game1.currentLocation;
                Vector2 center = __instance.TileLocation * 64f + new Vector2(32f, 32f);

                for (int i = 0; i < SlotCount; i++)
                {
                    if (!TryGetSlot(__instance, i, out RackSlot slot))
                        continue;

                    Item drop = slot.Ready
                        ? CreateSmokedFish(__instance, slot.FishId, slot.Quality, Game1.player)
                        : ItemRegistry.Create(slot.FishId, 1, slot.Quality);

                    if (drop != null)
                    {
                        if (location != null)
                            Game1.createItemDebris(drop, center, -1, location);
                        else
                            Game1.createItemDebris(drop, center, -1);
                    }
                    SetSlot(__instance, i, default);
                }
            }
            catch (Exception ex)
            {
                MonitorInstance?.Log($"熏鱼架移除时掉落内容出错：{ex.Message}", LogLevel.Trace);
            }
        }

        // ---------------------------------------------------------------------
        // Drawing: standalone / connected frames + fish icons + ready bubble
        // ---------------------------------------------------------------------

        private static bool DrawPrefix(Object __instance, SpriteBatch spriteBatch, int x, int y, float alpha)
        {
            if (!IsRack(__instance))
                return true;

            try
            {
                ParsedItemData data = ItemRegistry.GetDataOrErrorItem(RackQualifiedId);
                Texture2D texture = data.GetTexture();
                if (texture == null)
                    return true;

                bool connected = HasAdjacentRack(__instance);
                Rectangle source = new Rectangle(0, connected ? FrameHeight : 0, FrameWidth, FrameHeight);

                Vector2 scale = __instance.getScale() * 4f;
                Vector2 local = Game1.GlobalToLocal(Game1.viewport, new Vector2(x * 64f, y * 64f - 64f));
                int shakeX = __instance.shakeTimer > 0 ? Game1.random.Next(-1, 2) : 0;
                int shakeY = __instance.shakeTimer > 0 ? Game1.random.Next(-1, 2) : 0;
                Rectangle dest = new Rectangle(
                    (int)(local.X - scale.X / 2f) + shakeX,
                    (int)(local.Y - scale.Y / 2f) + shakeY,
                    (int)(64f + scale.X),
                    (int)(128f + scale.Y / 2f)
                );
                float depth = Math.Max(0f, (float)((y + 1) * 64 - 24) / 10000f) + (float)x * 1e-05f;

                spriteBatch.Draw(texture, dest, source, Color.White * alpha, 0f, Vector2.Zero, SpriteEffects.None, depth);

                // Fish icons on the two shelves (raw fish while smoking, smoked fish when ready).
                float centerX = dest.X + dest.Width / 2f;
                for (int i = 0; i < SlotCount; i++)
                {
                    if (!TryGetSlot(__instance, i, out RackSlot slot))
                        continue;

                    string iconId = slot.Ready ? SmokedFishQualifiedId : slot.FishId;
                    ParsedItemData iconData = ItemRegistry.GetDataOrErrorItem(iconId);
                    if (iconData == null || iconData.IsErrorItem)
                        continue;
                    Texture2D iconTexture = iconData.GetTexture();
                    if (iconTexture == null)
                        continue;

                    float offsetY = i == 0 ? 50f : 86f;
                    Vector2 iconPos = new Vector2(centerX, dest.Y + offsetY);
                    spriteBatch.Draw(iconTexture, iconPos, iconData.GetSourceRect(), Color.White * alpha, 0f, new Vector2(8f, 8f), 1.5f, SpriteEffects.None, depth + 1e-05f);
                }

                // Ready bubble: one per connected group, lifted above the tall (2-tile) rack so it
                // does not cover the rack or its fish icons, using the vanilla machine bubble sprite.
                if (!Game1.eventUp)
                {
                    List<Object> group = GetConnectedRacks(__instance);
                    if (group.Count > 0 && ReferenceEquals(group[0], __instance))
                    {
                        bool groupReady = false;
                        string bubbleFishId = null;
                        int bubbleQuality = 0;
                        int minX = int.MaxValue, maxX = int.MinValue, minY = int.MaxValue;
                        foreach (Object member in group)
                        {
                            Vector2 tile = member.TileLocation;
                            minX = Math.Min(minX, (int)tile.X);
                            maxX = Math.Max(maxX, (int)tile.X);
                            minY = Math.Min(minY, (int)tile.Y);
                            for (int i = 0; i < SlotCount; i++)
                            {
                                if (TryGetSlot(member, i, out RackSlot slot) && slot.Ready)
                                {
                                    groupReady = true;
                                    if (bubbleFishId == null)
                                    {
                                        bubbleFishId = slot.FishId;
                                        bubbleQuality = slot.Quality;
                                    }
                                }
                            }
                        }

                        if (groupReady)
                        {
                            float bubbleDepth = ((minY + 1) * 64f) / 10000f + ((minX + maxX) / 2f) / 50000f + 0.002f;
                            float bob = 4f * (float)Math.Round(Math.Sin(Game1.currentGameTime.TotalGameTime.TotalMilliseconds / 250.0), 2);
                            float groupCenterX = (minX + maxX + 1) * 32f;
                            float bubbleTopY = minY * 64f - 176f + bob;
                            Vector2 bubblePos = new Vector2(groupCenterX - 40f, bubbleTopY);
                            spriteBatch.Draw(Game1.mouseCursors, Game1.GlobalToLocal(Game1.viewport, bubblePos), new Rectangle(141, 465, 20, 24), Color.White * (0.75f * alpha), 0f, Vector2.Zero, 4f, SpriteEffects.None, bubbleDepth);

                            // Draw the first ready smoked fish inside the bubble, like vanilla machines show
                            // their held product. The icon is centered in the bubble at 64x64.
                            if (bubbleFishId != null)
                            {
                                string iconKey = $"{bubbleFishId}|{bubbleQuality}";
                                if (!BubbleIconCache.TryGetValue(iconKey, out Item displayItem))
                                {
                                    displayItem = CreateSmokedFish(__instance, bubbleFishId, bubbleQuality, Game1.player);
                                    BubbleIconCache[iconKey] = displayItem;
                                }

                                if (displayItem is ColoredObject colored)
                                {
                                    colored.drawInMenu(spriteBatch, Game1.GlobalToLocal(Game1.viewport, new Vector2(groupCenterX - 32f, bubbleTopY + 8f)), 1f, 0.75f * alpha, bubbleDepth + 1e-05f);
                                }
                                else if (displayItem != null)
                                {
                                    ParsedItemData iconData = ItemRegistry.GetDataOrErrorItem(displayItem.QualifiedItemId);
                                    spriteBatch.Draw(iconData.GetTexture(), Game1.GlobalToLocal(Game1.viewport, new Vector2(groupCenterX, bubbleTopY + 40f)), iconData.GetSourceRect(), Color.White * (0.75f * alpha), 0f, new Vector2(8f, 8f), 4f, SpriteEffects.None, bubbleDepth + 1e-05f);
                                }
                            }
                        }
                    }
                }

                return false;
            }
            catch (Exception ex)
            {
                MonitorInstance?.Log($"绘制熏鱼架失败，回退默认样式：{ex.Message}", LogLevel.Trace);
                return true;
            }
        }
    }
}
