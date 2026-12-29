using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;

namespace UncraftingMod;

public sealed class ModEntry : Mod
{
    private ModConfig Config = null!;
    private RecipeResolver Resolver = null!;

    public override void Entry(IModHelper helper)
    {
        Config = helper.ReadConfig<ModConfig>();
        Resolver = new RecipeResolver(Monitor);

        helper.Events.GameLoop.GameLaunched += OnGameLaunched;
        helper.Events.GameLoop.SaveLoaded += OnSaveLoaded;
        helper.Events.GameLoop.DayStarted += OnDayStarted;
        helper.Events.Input.ButtonsChanged += OnButtonsChanged;
    }

    private void OnGameLaunched(object? sender, GameLaunchedEventArgs e)
    {
        var configMenu = Helper.ModRegistry.GetApi<IGenericModConfigMenuApi>("spacechase0.GenericModConfigMenu");
        if (configMenu is null)
            return;

        configMenu.Register(
            mod: ModManifest,
            reset: () => Config = new ModConfig(),
            save: () =>
            {
                Helper.WriteConfig(Config);
                if (Context.IsWorldReady)
                    RebuildResolver();
            }
        );

        configMenu.AddKeybindList(
            mod: ModManifest,
            name: () => Helper.Translation.Get("config.open-menu-key.name"),
            tooltip: () => Helper.Translation.Get("config.open-menu-key.tooltip"),
            getValue: () => Config.OpenMenuKey,
            setValue: value => Config.OpenMenuKey = value
        );

        configMenu.AddBoolOption(
            mod: ModManifest,
            name: () => Helper.Translation.Get("config.allow-cooking.name"),
            tooltip: () => Helper.Translation.Get("config.allow-cooking.tooltip"),
            getValue: () => Config.AllowUncraftingCooking,
            setValue: value => Config.AllowUncraftingCooking = value
        );

        configMenu.AddBoolOption(
            mod: ModManifest,
            name: () => Helper.Translation.Get("config.allow-machines.name"),
            tooltip: () => Helper.Translation.Get("config.allow-machines.tooltip"),
            getValue: () => Config.AllowUncraftingMachines,
            setValue: value => Config.AllowUncraftingMachines = value
        );

        configMenu.AddBoolOption(
            mod: ModManifest,
            name: () => Helper.Translation.Get("config.allow-non-empty.name"),
            tooltip: () => Helper.Translation.Get("config.allow-non-empty.tooltip"),
            getValue: () => Config.AllowUncraftingNonEmptyContainers,
            setValue: value => Config.AllowUncraftingNonEmptyContainers = value
        );

        configMenu.AddBoolOption(
            mod: ModManifest,
            name: () => Helper.Translation.Get("config.prefer-vanilla-wildcards.name"),
            tooltip: () => Helper.Translation.Get("config.prefer-vanilla-wildcards.tooltip"),
            getValue: () => Config.PreferVanillaForWildcards,
            setValue: value => Config.PreferVanillaForWildcards = value
        );

        configMenu.AddBoolOption(
            mod: ModManifest,
            name: () => Helper.Translation.Get("config.cheapest-context-tags.name"),
            tooltip: () => Helper.Translation.Get("config.cheapest-context-tags.tooltip"),
            getValue: () => Config.UseCheapestForContextTags,
            setValue: value => Config.UseCheapestForContextTags = value
        );

        configMenu.AddBoolOption(
            mod: ModManifest,
            name: () => Helper.Translation.Get("config.retain-quality.name"),
            tooltip: () => Helper.Translation.Get("config.retain-quality.tooltip"),
            getValue: () => Config.RetainInputQuality,
            setValue: value => Config.RetainInputQuality = value
        );
    }

    private void OnSaveLoaded(object? sender, SaveLoadedEventArgs e)
    {
        RebuildResolver();
    }

    private void OnDayStarted(object? sender, DayStartedEventArgs e)
    {
        EnsureResolverUpToDate();
    }

    private void OnButtonsChanged(object? sender, ButtonsChangedEventArgs e)
    {
        if (!Context.IsWorldReady || !Config.OpenMenuKey.JustPressed())
            return;

        if (Game1.activeClickableMenu is UncraftingMenu menu)
        {
            menu.exitThisMenu();
            return;
        }

        if (!Context.IsPlayerFree)
            return;

        EnsureResolverUpToDate();
        Game1.activeClickableMenu = new UncraftingMenu(Config, Resolver, Helper.Translation);
    }

    private void RebuildResolver()
    {
        Resolver.RebuildIndex(
            Config.AllowUncraftingCooking,
            Config.AllowUncraftingMachines,
            Config.PreferVanillaForWildcards,
            Config.UseCheapestForContextTags
        );
    }

    private void EnsureResolverUpToDate()
    {
        Resolver.EnsureUpToDate(
            Config.AllowUncraftingCooking,
            Config.AllowUncraftingMachines,
            Config.PreferVanillaForWildcards,
            Config.UseCheapestForContextTags
        );
    }
}