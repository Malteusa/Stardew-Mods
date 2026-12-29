using StardewModdingAPI.Utilities;

namespace UncraftingMod;

public sealed class ModConfig
{
    public KeybindList OpenMenuKey { get; set; } = KeybindList.Parse("U");

    public bool AllowUncraftingCooking { get; set; } = true;

    public bool AllowUncraftingMachines { get; set; } = true;

    public bool AllowUncraftingNonEmptyContainers { get; set; } = false;

    public bool PreferVanillaForWildcards { get; set; } = true;

    public bool UseCheapestForContextTags { get; set; } = false;

    public bool RetainInputQuality { get; set; } = false;
}