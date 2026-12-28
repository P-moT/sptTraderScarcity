// TraderScarcity - Copyright (C) 2026 P_moT
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using EFT.Hideout;
using EFT.InventoryLogic;
using EFT.UI;
using EFT.UI.DragAndDrop;
using HarmonyLib;
using Il2CppInterop.Runtime;
using SPTushonka.Reflection.Patching;
using UnityEngine;

namespace TraderScarcity.Client;

// Usable Crafting replaces the production list with a grid of item tiles plus a details pane.
// Its tiles are built from the merged list's anchor recipe, so without this they'd always show the first output and
// miss producing / ready highlights for the other options. It's a soft dependency, so everything here goes through
// reflection and is only switched on when it's installed.
// Written against Usable Crafting 1.4.1 (SPT 5.0): https://gitlab.com/DeadLauncher/spt-usable-crafting
internal static class UsableCraftingCompat
{
    private const string PluginGuid = "com.deadlauncher.usablecrafting";
    private const string BadgeName = "TraderScarcityBadge";

    private static Type _gridType;
    private static Type _tileFactoryType;
    private static Type _tileType;
    private static MethodInfo _tileFactoryShow;

    public static bool Available => _gridType != null;

    public static void Enable()
    {
        if (!IL2CPPChainloader.Instance.Plugins.TryGetValue(PluginGuid, out PluginInfo plugin) || plugin.Instance == null)
        {
            return;
        }
        Assembly assembly = plugin.Instance.GetType().Assembly;
        Type gridType = assembly.GetType("UsableCrafting.Client.Views.GridProduceView");
        _tileFactoryType = assembly.GetType("UsableCrafting.Client.Views.SimpleHideoutItemViewFactory");
        _tileType = assembly.GetType("UsableCrafting.Client.Views.SimpleHideoutItemView");
        _tileFactoryShow = _tileFactoryType == null ? null : AccessTools.DeclaredMethod(_tileFactoryType, "Show");
        if (gridType == null || _tileType == null || _tileFactoryShow == null)
        {
            Plugin.Log.LogWarning($"Usable Crafting {plugin.Metadata.Version} isn't laid out as expected, so its tiles won't be tinted, badged or follow the picked recipe option");
            return;
        }
        _gridType = gridType;
        Plugin.Log.LogInfo("UsableCrafting found - Loading compat layer");
        Plugin.Enable(new TileShowsSelectedSiblingPatch(), "Usable Crafting's tiles always show a recipe's first option");
        Plugin.Enable(new RestoreSelectionPatch(), "Usable Crafting may forget the selected recipe");
        Plugin.Enable(new FavoriteLookupPatch(), "starring a recipe may not update its Usable Crafting tile");
        Plugin.Enable(new TileTintPatch(), "Usable Crafting's tiles aren't tinted");
        Plugin.Enable(new TileMarkerCleanupPatch(), "Usable Crafting's tiles may keep an old badge");
    }

    // After the details pane switches option, rebuild that recipe's tile so it shows the new output.
    public static void RefreshTile(ProduceView detailsView)
    {
        if (!Available || detailsView == null || detailsView.Scheme == null)
        {
            return;
        }
        try
        {
            // The details pane sits directly under the grid. A vanilla card has no grid above it
            object grid = detailsView.transform.parent?.GetComponent(Il2CppType.From(_gridType));
            if (grid == null)
            {
                return;
            }
            Traverse gridFields = Traverse.Create(grid);
            object factory = gridFields.Property("SelectedView").GetValue();
            if (factory == null)
            {
                return;
            }
            Traverse factoryFields = Traverse.Create(factory);
            if (!CraftGroups.SameGroup(factoryFields.Field("scheme").GetValue() as ProductionScheme, detailsView.Scheme))
            {
                return;
            }
            gridFields.Field("SelectedScheme").SetValue(detailsView.Scheme); // Remembered for the next visit
            Traverse tileField = factoryFields.Field("View");
            if (!(tileField.GetValue() is ItemView oldTile))
            {
                return; // Tiles load a few at a time. This one isn't built yet, and picks the right option when it is
            }
            // Swap only the tile: the factory's own Close would also hide its cell in the grid
            RemoveBadge(oldTile);
            oldTile.Kill();
            tileField.SetValue(null);
            _tileFactoryShow.Invoke(factory, [true]); // true: drawn as the selected tile
        }
        catch (Exception ex)
        {
            Plugin.Log.LogError($"Failed to refresh Usable Crafting tile: {ex}");
        }
    }

    // Build each tile from the sibling that matters - so its icon, count and producing / ready highlights are for the
    // option actually being crafted or picked, not the first one. ___ parameters are the tile factory's own fields.
    public class TileShowsSelectedSiblingPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() => _tileFactoryShow;

        [PatchPrefix]
        public static void Prefix(ref ProductionScheme ___scheme, ItemsProducerBase ___producer)
        {
            try
            {
                ___scheme = CraftGroups.Effective(___scheme, ___producer);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"Failed to pick recipe option for Usable Crafting tile: {ex}");
            }
        }

        [PatchPostfix]
        public static void Postfix(ItemView ___View, ItemsProducerBase ___producer)
        {
            try
            {
                if (___View != null)
                {
                    ApplyBadge(___View, ___producer);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"Failed to mark Usable Crafting tile: {ex}");
            }
        }
    }

    // The tile's recipe, if it belongs to a multi-option recipe.
    private static bool TryGetGroup(ItemView tile, out GroupRef groupRef)
    {
        groupRef = null;
        return Traverse.Create(tile).Property("Scheme").GetValue() is ProductionScheme scheme && CraftGroups.TryGet(scheme._id, out groupRef);
    }

    // "3>5" in the tile's bottom-left corner - 3 input options, 5 outputs. The rest of the tile is Usable Crafting's.
    private static void ApplyBadge(ItemView tile, ItemsProducerBase producer)
    {
        RemoveBadge(tile);
        if (!Plugin.TileBadge.Value || !TryGetGroup(tile, out GroupRef groupRef))
        {
            return;
        }
        List<Sibling> siblings = CraftGroups.Siblings(groupRef.Group, producer);
        int inputs = siblings.Select(s => s.Ref.Input).Distinct().Count();
        int outputs = siblings.Select(s => s.Ref.Output).Distinct().Count();
        if (inputs * outputs <= 1)
        {
            return;
        }

        RectTransform rect = GroupPicker.Rect(BadgeName, tile.transform);
        GameObject badge = rect.gameObject;
        badge.AddComponent<UnityEngine.UI.LayoutElement>().ignoreLayout = true;
        UnityEngine.UI.Image background = badge.AddComponent<UnityEngine.UI.Image>();
        background.color = new Color(0f, 0f, 0f, 0.75f);
        background.raycastTarget = false; // Clicks still select the tile
        UnityEngine.UI.HorizontalLayoutGroup row = badge.AddComponent<UnityEngine.UI.HorizontalLayoutGroup>();
        row.padding = new RectOffset(3, 3, 0, 0);
        row.childControlWidth = true;
        row.childControlHeight = true;
        UnityEngine.UI.ContentSizeFitter fitter = badge.AddComponent<UnityEngine.UI.ContentSizeFitter>();
        fitter.horizontalFit = UnityEngine.UI.ContentSizeFitter.FitMode.PreferredSize;
        fitter.verticalFit = UnityEngine.UI.ContentSizeFitter.FitMode.PreferredSize;
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.zero;
        rect.pivot = Vector2.zero;
        rect.anchoredPosition = new Vector2(2f, 2f);

        TMPro.TextMeshProUGUI text = GroupPicker.Rect("Text", rect).gameObject.AddComponent<TMPro.TextMeshProUGUI>();
        TMPro.TextMeshProUGUI existing = tile.GetComponentsInChildren<TMPro.TextMeshProUGUI>(true).FirstOrDefault(t => t != text);
        if (existing != null)
        {
            text.font = existing.font;
        }
        text.text = $"{inputs}>{outputs}";
        text.fontSize = 11;
        Color accent = TintFor(groupRef);
        text.color = new Color(Mathf.Lerp(accent.r, 1f, 0.5f), Mathf.Lerp(accent.g, 1f, 0.5f), Mathf.Lerp(accent.b, 1f, 0.5f), 1f);
        text.textWrappingMode = TMPro.TextWrappingModes.NoWrap;
        text.raycastTarget = false;
    }

    // The recipe's own colour from recipes.jsonc, else the configured tint. A colour without opacity digits borrows the
    // configured tint's opacity, so it stays a background wash rather than covering the item icon.
    private static Color TintFor(GroupRef groupRef)
    {
        Color fallback = Plugin.TileTintColor.Value;
        if (string.IsNullOrEmpty(groupRef?.Color) || !ColorUtility.TryParseHtmlString(groupRef.Color, out Color color))
        {
            return fallback;
        }
        if (groupRef.Color.TrimStart('#').Length == 6)
        {
            color.a = fallback.a;
        }
        return color;
    }

    // Tiles come from a shared pool - take the badge off before one is handed to another recipe
    private static void RemoveBadge(ItemView tile)
    {
        Transform badge = tile != null ? tile.transform.Find(BadgeName) : null;
        if (badge != null)
        {
            UnityEngine.Object.Destroy(badge.gameObject);
        }
    }

    // Usable Crafting resets the tile background on every update (ready recipes turn its "finished" colour).
    // Tint multi-option recipes whenever it left the normal colour in place.
    public class TileTintPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() => AccessTools.DeclaredMethod(_tileType, "UpdateInfo");

        [PatchPostfix]
        public static void Postfix(ItemView __instance)
        {
            if (__instance == null || !Plugin.TileTint.Value || !TryGetGroup(__instance, out GroupRef groupRef))
            {
                return;
            }
            if (__instance.BackgroundColor == __instance.OriginalBackgroundColor)
            {
                __instance.BackgroundColor = TintFor(groupRef);
                __instance.UpdateColor();
            }
        }
    }

    public class TileMarkerCleanupPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() => AccessTools.DeclaredMethod(_tileFactoryType, "Close");

        [PatchPrefix]
        public static void Prefix(ItemView ___View)
        {
            RemoveBadge(___View);
        }
    }

    // The grid remembers its selected recipe between visits and reselects it by comparing against the list - which
    // only holds anchors. If a sibling was selected, point it at its group's anchor so the selection comes back.
    public class RestoreSelectionPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() => AccessTools.DeclaredMethod(_gridType, "Show");

        [PatchPrefix]
        public static void Prefix(IEnumerable<ProductionScheme> items, object state)
        {
            if (items == null || state == null)
            {
                return;
            }
            Traverse selectedField = Traverse.Create(state).Field("SelectedScheme");
            if (!(selectedField.GetValue() is ProductionScheme selected))
            {
                return;
            }
            List<ProductionScheme> shown = items.ToList();
            if (shown.All(item => item._id != selected._id))
            {
                ProductionScheme anchor = shown.FirstOrDefault(item => CraftGroups.SameGroup(item, selected));
                if (anchor != null)
                {
                    selectedField.SetValue(anchor);
                }
            }
        }
    }

    // Starring a recipe in the details pane looks its tile up by recipe - a sibling isn't a key, the anchor is.
    public class FavoriteLookupPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() => AccessTools.DeclaredMethod(_gridType, "OnFavoriteUpdateHandler");

        [PatchPrefix]
        public static void Prefix(ref ProductionScheme scheme, Dictionary<Item, ProductionScheme> ___ItemsToSchemes)
        {
            if (scheme == null || !CraftGroups.TryGet(scheme._id, out _))
            {
                return;
            }
            ProductionScheme current = scheme;
            scheme = ___ItemsToSchemes.Values.FirstOrDefault(shown => CraftGroups.SameGroup(shown, current)) ?? scheme;
        }
    }
}
