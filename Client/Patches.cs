// TraderScarcity - Copyright (C) 2026 P_moT
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using EFT;
using EFT.Hideout;
using EFT.InventoryLogic;
using EFT.UI;
using HarmonyLib;
using SPTushonka.Reflection.Il2Cpp;
using SPTushonka.Reflection.Patching;

namespace TraderScarcity.Client;

// Every production list (vanilla list and UsableCrafting's grid) is built from GetSortedSchemes.
// Keep one scheme per group - its "anchor" - at the position of its best ranked sibling (ready / producing first).
// The anchor is the lowest (input, output) sibling, so it stays the same between calls and views keyed by it stay valid.
public class MergeSiblingsPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(typeof(ProductionPanel), nameof(ProductionPanel.GetSortedSchemes));
    }

    [PatchPostfix]
    public static void Postfix(ref Il2CppSystem.Collections.Generic.IEnumerable<ProductionScheme> __result)
    {
        if (__result == null)
        {
            return;
        }
        try
        {
            // The game's result re-sorts every time it's read, so hand back a finished list either way
            List<ProductionScheme> merged = Merge(__result.ToManagedList());
            __result = merged.ToIl2CppList().Cast<Il2CppSystem.Collections.Generic.IEnumerable<ProductionScheme>>();
        }
        catch (Exception ex)
        {
            Plugin.Log.LogError($"Failed to merge recipe options: {ex}");
        }
    }

    private static List<ProductionScheme> Merge(List<ProductionScheme> sorted)
    {
        Dictionary<string, (ProductionScheme Scheme, GroupRef Ref)> anchors = new Dictionary<string, (ProductionScheme, GroupRef)>();
        foreach (ProductionScheme scheme in sorted)
        {
            if (CraftGroups.TryGet(scheme._id, out GroupRef groupRef)
                && (!anchors.TryGetValue(groupRef.Group, out var anchor) || (groupRef.Input, groupRef.Output).CompareTo((anchor.Ref.Input, anchor.Ref.Output)) < 0))
            {
                anchors[groupRef.Group] = (scheme, groupRef);
            }
        }
        if (anchors.Count == 0)
        {
            return sorted;
        }
        List<ProductionScheme> merged = new List<ProductionScheme>(sorted.Count);
        HashSet<string> emitted = new HashSet<string>();
        foreach (ProductionScheme scheme in sorted)
        {
            if (!CraftGroups.TryGet(scheme._id, out GroupRef groupRef))
            {
                merged.Add(scheme);
            }
            else if (emitted.Add(groupRef.Group))
            {
                merged.Add(anchors[groupRef.Group].Scheme);
            }
        }
        return merged;
    }
}

// When a card is shown for a group, show the sibling that matters instead: one that is producing or has items ready,
// else the player's last pick. Covers vanilla cards and UsableCrafting's details view - both go through this Show.
public class ShowSelectedSiblingPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        // The full overload, the only one with availableFavorites
        return typeof(ProduceView).GetMethods()
            .Single(method => method.Name == nameof(ProduceView.Show) && method.GetParameters().Any(parameter => parameter.Name == "availableFavorites"));
    }

    [PatchPrefix]
    public static void Prefix(ProduceView __instance, ItemUiContext itemUiContext, InventoryController inventoryController, ref ProductionScheme scheme,
        ItemsProducerBase producer, Il2CppSystem.Action<string> onStartProducing, Il2CppSystem.Action<string> getProducedItems, bool availableFavorites)
    {
        try
        {
            if (scheme == null || !CraftGroups.TryGet(scheme._id, out GroupRef groupRef))
            {
                GroupPicker.Detach(__instance);
                return;
            }
            List<Sibling> siblings = CraftGroups.Siblings(groupRef.Group, producer);
            if (siblings.Count <= 1)
            {
                GroupPicker.Detach(__instance);
                return;
            }
            scheme = CraftGroups.Effective(scheme, producer);
            GroupPicker.Attach(__instance, new ShowArgs(itemUiContext, inventoryController, producer, onStartProducing, getProducedItems, availableFavorites), groupRef.Group);
        }
        catch (Exception ex)
        {
            Plugin.Log.LogError($"Failed to pick recipe option: {ex}");
        }
    }

    [PatchPostfix]
    public static void Postfix(ProduceView __instance)
    {
        GroupPicker.Refresh(__instance);
    }
}

// Lock / unlock the pickers as production starts, finishes and is collected.
public class RefreshPickerPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(typeof(ProduceView), nameof(ProduceView.UpdateView));
    }

    [PatchPostfix]
    public static void Postfix(ProduceView __instance)
    {
        GroupPicker.Refresh(__instance);
    }
}

// Favourites are stored per recipe, and each option of a multi-option recipe is its own recipe - so switching options
// dropped the star. Treat the whole group as one: favourite if any option is, sorted by its best placed option.
// This is the lookup under both FavoriteScheme and FavoriteIndex, which the game's compiler copied into their callers.
public class GroupFavoriteIndexPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(typeof(FavoriteSchemesStorage), nameof(FavoriteSchemesStorage.TryGetFavoriteIndex));
    }

    [PatchPostfix]
    public static void Postfix(string schemeId, ref int index, ref bool __result)
    {
        try
        {
            if (!(CraftGroups.GroupIds(schemeId) is List<string> ids))
            {
                return;
            }
            Il2CppSystem.Collections.Generic.List<string> favorites = FavoriteSchemesStorage._favoriteCrafts;
            for (int i = 0; favorites != null && i < favorites.Count; i++)
            {
                if (ids.Contains(favorites[i]))
                {
                    index = i;
                    __result = true;
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.LogError($"Failed to look up a favourite recipe: {ex}");
        }
    }
}

// Un-starring removes the option on screen, but the stored one may be another option of the recipe - remove them all.
// Starring needs nothing: storing one option is enough for the lookup above.
public class GroupFavoriteSetPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.PropertySetter(typeof(BaseHideoutScheme), nameof(BaseHideoutScheme.FavoriteScheme));
    }

    [PatchPostfix]
    public static void Postfix(BaseHideoutScheme __instance, bool value)
    {
        try
        {
            if (value || !(CraftGroups.GroupIds(__instance._id) is List<string> ids))
            {
                return;
            }
            foreach (string id in ids)
            {
                if (FavoriteSchemesStorage._favoriteCrafts.Contains(id))
                {
                    FavoriteSchemesStorage.DeleteFavoriteScheme(id);
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.LogError($"Failed to un-star a multi-option recipe: {ex}");
        }
    }
}

// The panel only refreshes cards whose recipe uses a changed item - checked against the anchor, which may not be the
// sibling on screen. Always refresh multi-option cards instead, so have/need counts stay right.
public class ItemChangedPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod()
    {
        return AccessTools.Method(typeof(ProductionPanel), nameof(ProductionPanel.RequiresAnyOf));
    }

    [PatchPostfix]
    public static void Postfix(BaseHideoutScheme scheme, ref bool __result)
    {
        if (!__result && scheme != null)
        {
            __result = CraftGroups.TryGet(scheme._id, out _);
        }
    }
}
