// TraderScarcity - Copyright (C) 2026 P_moT
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Globalization;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using SPTushonka.Reflection.Patching;
using UnityEngine;

namespace TraderScarcity.Client;

public enum PickerLayout
{
    Edges,
    Corner,
}

// Client half of multi-option crafting.
// The server expands each multi-option recipe into sibling recipes (one per input x output). This plugin folds the
// siblings back into one card and adds input/output pickers to it. Pure UI - every craft is a real server recipe.
[BepInPlugin("com.pmot.traderscarcity", "TraderScarcity Crafting", "1.0.2")]
[BepInDependency("com.sptushonka.core", "~5.0.0")]
[BepInDependency("com.deadlauncher.usablecrafting", BepInDependency.DependencyFlags.SoftDependency)]
public class Plugin : BasePlugin
{
    internal static new ManualLogSource Log;
    internal static ConfigEntry<PickerLayout> PickerLayout;
    internal static ConfigEntry<Vector2> PickerEdgeInset;
    internal static ConfigEntry<TextAnchor> PickerCorner;
    internal static ConfigEntry<Vector2> PickerOffset;
    internal static ConfigEntry<int> PickerFontSize;
    internal static ConfigEntry<bool> TileBadge;
    internal static ConfigEntry<bool> TileTint;
    internal static ConfigEntry<Color> TileTintColor;

    public override void Load()
    {
        Log = base.Log;
        AddConfigConverters();
        PickerLayout = Config.Bind("Picker", "Layout", Client.PickerLayout.Edges,
            "Edges: input picker at the left edge of the crafting window, output picker at the right edge, level with their recipe. Corner: both together in one corner of the card");
        PickerEdgeInset = Config.Bind("Picker", "EdgeInset", new Vector2(8f, 0f), "Edges layout - x: distance in from the window's left/right edge, y: up (+) or down (-) from the recipe's middle, in pixels");
        PickerCorner = Config.Bind("Picker", "Corner", TextAnchor.UpperRight, "Corner layout - which corner of the recipe card the pickers sit in");
        PickerOffset = Config.Bind("Picker", "Offset", new Vector2(-6f, -4f), "Corner layout - offset from that corner, in pixels");
        PickerFontSize = Config.Bind("Picker", "FontSize", 13, new ConfigDescription("Picker text size", new AcceptableValueRange<int>(8, 30)));
        TileBadge = Config.Bind("Usable Crafting", "Badge", true, "Mark multi-option recipe tiles with an \"inputs>outputs\" badge, e.g. 3>5. Applies when the station is next opened");
        TileTint = Config.Bind("Usable Crafting", "Tint", true, "Give multi-option recipe tiles their own background colour. Applies when the station is next opened");
        TileTintColor = Config.Bind("Usable Crafting", "TintColor", new Color(0.2f, 0.62f, 0.72f, 0.35f), "Background colour for multi-option recipe tiles");
        PickerLayout.SettingChanged += (_, _) => GroupPicker.RefreshAllLayouts();
        PickerEdgeInset.SettingChanged += (_, _) => GroupPicker.RefreshAllLayouts();
        PickerCorner.SettingChanged += (_, _) => GroupPicker.RefreshAllLayouts();
        PickerOffset.SettingChanged += (_, _) => GroupPicker.RefreshAllLayouts();
        PickerFontSize.SettingChanged += (_, _) => GroupPicker.RefreshAllLayouts();

        // First, so its log line sits right under BepInEx's "Loading [TraderScarcity Crafting]".
        // Usable Crafting loads before us (soft dependency), so its types are already there
        UsableCraftingCompat.Enable();

        // Merging hides every option but one, so it's only safe once the pickers that reach the others are in
        if (Enable(new ShowSelectedSiblingPatch(), "recipe options stay on separate cards")
            && Enable(new RefreshPickerPatch(), "recipe options stay on separate cards"))
        {
            Enable(new MergeSiblingsPatch(), "recipe options stay on separate cards");
        }
        Enable(new ItemChangedPatch(), "have/need counts on multi-option recipes may be out of date until the station is reopened");
        Enable(new GroupFavoriteIndexPatch(), "favourites apply to one option of a recipe instead of all of them");
        Enable(new GroupFavoriteSetPatch(), "un-starring a multi-option recipe may need the option that was starred");
    }

    // One at a time, so a method a game update moved costs its own feature and not the rest
    internal static bool Enable(ModulePatch patch, string otherwise)
    {
        try
        {
            patch.Enable();
            return true;
        }
        catch (Exception ex)
        {
            Log.LogError($"{patch.GetType().Name} failed, so {otherwise}: {ex}");
            return false;
        }
    }

    // BepInEx 6 can't save Unity's own types to the .cfg by itself. Another plugin may have added these already
    private static void AddConfigConverters()
    {
        if (!TomlTypeConverter.CanConvert(typeof(Color)))
        {
            TomlTypeConverter.AddConverter(typeof(Color), new TypeConverter
            {
                ConvertToString = (value, _) => ColorUtility.ToHtmlStringRGBA((Color)value),
                ConvertToObject = (text, _) => ColorUtility.TryParseHtmlString("#" + text.Trim().TrimStart('#'), out Color color)
                    ? color
                    : throw new FormatException($"\"{text}\" isn't a colour, expected RRGGBBAA"),
            });
        }
        if (!TomlTypeConverter.CanConvert(typeof(Vector2)))
        {
            TomlTypeConverter.AddConverter(typeof(Vector2), new TypeConverter
            {
                ConvertToString = (value, _) => string.Create(CultureInfo.InvariantCulture, $"{((Vector2)value).x}, {((Vector2)value).y}"),
                ConvertToObject = (text, _) =>
                {
                    string[] parts = text.Split(',');
                    return parts.Length == 2
                        ? new Vector2(float.Parse(parts[0], CultureInfo.InvariantCulture), float.Parse(parts[1], CultureInfo.InvariantCulture))
                        : throw new FormatException($"\"{text}\" isn't a pair of numbers, expected x, y");
                },
            });
        }
    }
}
