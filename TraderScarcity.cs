// TraderScarcity - Copyright (C) 2026 P_moT
// SPDX-License-Identifier: GPL-3.0-only

using System.Reflection;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Reflection.Patching;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Helpers.Items;
using SPTarkov.Server.Core.Helpers.Traders;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Services.Commerce;
using SPTarkov.Server.Web;

namespace TraderScarcity;

public record ModMetadata : IModMetadata, IModBlazorMetadata
{
    public string ModGuid { get; init; } = "com.pmot.traderscarcity";
    public string Name { get; init; } = "TraderScarcity";
    public string Author { get; init; } = "P_moT";
    public List<string>? Contributors { get; init; }
    public SemanticVersioning.Version Version { get; init; } = new("1.0.0");
    public SemanticVersioning.Range SptVersion { get; init; } = new("~5.0.0");


    public List<string>? Incompatibilities { get; init; }
    public Dictionary<string, SemanticVersioning.Range>? ModDependencies { get; init; }
    public string? Url { get; init; }
    public string License { get; init; } = "GPL-3.0-only";
    public bool HasPrepatcher { get; init; } = false;
    public string? WWWRootUrl { get; init; }
    public string? HomePage { get; init; } = "/traderscarcity";
    public string? HomePageDescription { get; init; } = "Tune trader stock scarcity and edit the multi-option crafting recipes.";
}

// Runs at the end of trader registration so traders added by other mods are found and rolled too. Mods register theirs at
// TraderRegistration + a small offset (Painter uses + 2), so this waits until just before the next stage.
[Injectable(TypePriority = OnLoadOrder.Routers - 1)]
public class TraderScarcityLoader(
    ISptLogger<TraderScarcityLoader> logger,
    TradersTable tradersTable,
    TemplateTable templateTable,
    ItemHelper itemHelper,
    ModHelper modHelper,
    FenceService fenceService,
    ItemCatalog itemCatalog) : IOnLoad
{
    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        string modFolder = modHelper.GetAbsolutePathToModFolder(Assembly.GetExecutingAssembly());
        AssortScarcity.Config = ScarcityConfig.Load(modFolder, logger);
        AddModdedTraders(modFolder);

        ResetExpiredTraderPatch.Logger = logger;
        ResetExpiredTraderPatch.TemplateTable = templateTable;
        ResetExpiredTraderPatch.ItemHelper = itemHelper;

        new ResetExpiredTraderPatch().Enable();

        // Initial roll - restocks are re-rolled by the patch
        Dictionary<MongoId, Trader> traders = tradersTable;
        foreach (var trader in traders.Values)
        {
            AssortScarcity.Apply(trader, templateTable.Items, logger, itemHelper);
        }

        // Enabled even with Fence turned off, so it can be turned on from the SIC page without a restart - ApplyFence does nothing while it's off
        FencePatches.Logger = logger;
        FencePatches.TemplateTable = templateTable;

        new GenerateFenceAssortsPatch().Enable();
        new PerformPartialRefreshPatch().Enable();

        // In case Fence's stock was already generated before this ran - offers are only ever rolled once, so this can't double up
        FencePatches.Roll(fenceService);

        logger.Success("[TraderScarcity] Loaded");

        return Task.CompletedTask;
    }

    // Lists the traders other mods have added, and writes any new ones into config.json (on), so each can be turned off on its own
    private void AddModdedTraders(string modFolder)
    {
        Dictionary<MongoId, Trader> traders = tradersTable;
        ScarcityConfig.InstalledModdedTraders = traders.Values
            .Where(trader => trader?.Base is not null && AssortScarcity.IsModded(trader.Base.Id))
            .Select(trader => (Id: trader.Base.Id.ToString(), Name: string.IsNullOrWhiteSpace(trader.Base.Nickname) ? trader.Base.Id.ToString() : trader.Base.Nickname.Trim()))
            .OrderBy(trader => trader.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Not written while config.json couldn't be read - that would replace the user's file with defaults
        if (ScarcityConfig.LoadError != null)
        {
            return;
        }
        ScarcityConfig config = AssortScarcity.Config.Clone();
        if (!config.AddNewModdedTraders(id => !MongoId.IsValidMongoId(id) || AssortScarcity.IsModded(id)))
        {
            return;
        }
        try
        {
            ScarcityConfig.Save(modFolder, config, itemCatalog.NameOf);
            logger.Info($"[TraderScarcity] Updated the modded traders in config.json: {string.Join(", ", ScarcityConfig.InstalledModdedTraders.Select(trader => trader.Name))}");
        }
        catch (Exception ex)
        {
            logger.Warning($"[TraderScarcity] Could not add modded traders to config.json: {ex.Message}");
        }
        finally
        {
            // Item names were looked up for the comments - forget them, so items added by mods that load later still show up on the SIC page
            itemCatalog.Reset();
        }
    }
}

// Runs right after the database is loaded and before mods that tune every recipe (SVM's craft time multiplier is
// Preload + 5), so multi-recipes get the same treatment as vanilla ones
[Injectable(TypePriority = OnLoadOrder.Preload + 4)]
public class ScarcityCraftingLoader(
    ISptLogger<ScarcityCraftingLoader> logger,
    HideoutTable hideoutTable,
    TemplateTable templateTable,
    ItemHelper itemHelper,
    ModHelper modHelper) : IOnLoad
{
    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        // Runs before TraderScarcityLoader, so load config.json here - Load is shared, it's only read once
        string modFolder = modHelper.GetAbsolutePathToModFolder(Assembly.GetExecutingAssembly());
        ScarcityConfig config = ScarcityConfig.Load(modFolder, logger);
        if (!config.EnableRecipes)
        {
            return Task.CompletedTask;
        }
        try
        {
            var crafting = CraftingConfig.Load(modFolder, logger);
            hideoutTable.Production.Recipes ??= [];
            MultiRecipes.Apply(crafting, hideoutTable.Production.Recipes, templateTable.Items, logger, itemHelper, config.LogRolls);
        }
        catch (Exception ex)
        {
            logger.Error($"[TraderScarcity] Failed to add recipes: {ex.Message}");
        }
        return Task.CompletedTask;
    }
}

public class ResetExpiredTraderPatch : AbstractPatch
{
    internal static ISptLogger<TraderScarcityLoader> Logger = null!;
    internal static TemplateTable TemplateTable = null!;
    internal static ItemHelper ItemHelper = null!;

    protected override MethodBase GetTargetMethod()
    {
        return typeof(TraderAssortHelper).GetMethod(nameof(TraderAssortHelper.ResetExpiredTrader))!;
    }

    // Postfix, because ResetExpiredTrader replaces trader.Assort.Items with a pristine copy - anything done before that is lost
    [PatchPostfix]
    public static void Postfix(Trader trader)
    {
        try
        {
            AssortScarcity.Apply(trader, TemplateTable.Items, Logger, ItemHelper);
        }
        catch (Exception ex)
        {
            Logger.Error($"[TraderScarcity] Failed to re-roll assort for trader {trader?.Base?.Nickname}: {ex.Message}");
        }
    }
}

// Fence's stock lives in FenceService's cache, built by GenerateFenceAssorts and topped up by PerformPartialRefresh.
// Both patches are always enabled, and do nothing while Fence is turned off in Traders.
internal static class FencePatches
{
    internal static ISptLogger<TraderScarcityLoader> Logger = null!;
    internal static TemplateTable TemplateTable = null!;

    internal static void Roll(FenceService fenceService)
    {
        try
        {
            AssortScarcity.ApplyFence(fenceService.GetMainFenceAssort(), fenceService.GetDiscountFenceAssort(), TemplateTable.Items, Logger);
        }
        catch (Exception ex)
        {
            Logger.Error($"[TraderScarcity] Failed to roll Fence's stock: {ex.Message}");
        }
    }
}

public class GenerateFenceAssortsPatch : AbstractPatch
{
    protected override MethodBase GetTargetMethod()
    {
        return typeof(FenceService).GetMethod(nameof(FenceService.GenerateFenceAssorts))!;
    }

    [PatchPostfix]
    public static void Postfix(FenceService __instance)
    {
        FencePatches.Roll(__instance);
    }
}

public class PerformPartialRefreshPatch : AbstractPatch
{
    protected override MethodBase GetTargetMethod()
    {
        return typeof(FenceService).GetMethod(nameof(FenceService.PerformPartialRefresh))!;
    }

    [PatchPostfix]
    public static void Postfix(FenceService __instance)
    {
        FencePatches.Roll(__instance);
    }
}
