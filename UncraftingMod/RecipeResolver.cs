using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.GameData;
using StardewValley.GameData.Buildings;
using StardewValley.GameData.Machines;
using StardewValley.GameData.Objects;
using StardewValley.ItemTypeDefinitions;
using StardewValley.Objects;
using StardewValley.TokenizableStrings;
using SObject = StardewValley.Object;

namespace UncraftingMod;

public sealed record UncraftingIngredient(
    string QualifiedItemId,
    int CountPerBatch,
    string? FlavoredRoeFishId = null,
    string? PreservedFlavorItemId = null,
    SObject.PreserveType? PreserveType = null,
    Color? InheritedColor = null
);

public sealed record UncraftingRecipe(
    string RecipeName,
    int OutputCountPerBatch,
    IReadOnlyList<UncraftingIngredient> Ingredients,
    bool UsePreservedIdAsPrimaryInput = false,
    bool InheritPreservedFlavorToPrimaryInput = false,
    SObject.PreserveType? RequiredPreserveType = null,
    IReadOnlyDictionary<string, int>? ExtraPreserveModDataToIngredientIndex = null,
    string? SourceName = null,
    bool IsCookingRecipe = false
);

public sealed record ResolvedOutputPreview(Item DisplayItem, int TotalCount);

public sealed class RecipeResolver
{
    private sealed record DropInFlavorTemplate(
        string? ObjectInternalName,
        string? ObjectDisplayName,
        bool CopyColor,
        bool CopyPrice
    );

    private sealed class OutputInputConstraints
    {
        public HashSet<string>? AllowedItemIds { get; set; }
        public HashSet<string> ExcludedItemIds { get; } = new(StringComparer.Ordinal);
        public List<string> RequiredContextTags { get; } = new();
        public List<string> ExcludedContextTags { get; } = new();

        public bool HasPositiveRestriction => AllowedItemIds != null || RequiredContextTags.Count > 0;
    }

    private readonly IMonitor monitor;
    private readonly Dictionary<string, List<UncraftingRecipe>> recipesByOutput = new();
    private readonly Dictionary<string, DropInFlavorTemplate> dropInTemplates = new(StringComparer.Ordinal);

    private bool indexedCooking;
    private bool indexedMachines;
    private bool indexedPreferVanilla;
    private bool indexedCheapestTags;
    private Season indexedSeason;

    private static readonly string[] FallbackTypePrefixes = { "(O)", "(BC)", "(W)", "(T)", "(H)", "(B)", "(F)", "(TR)" };
    private static readonly HashSet<string> WildcardBlacklist = new(StringComparer.OrdinalIgnoreCase)
    {
        "889", // Qi Fruit (1g sell price, quest item)
        "890"  // Qi Bean (quest seed item)
    };

    private const string ExtraPreserveKeyPrefix = "selph.ExtraMachineConfig.ExtraPreserveId.";
    private const string DropInIdPrefix = "DROP_IN_ID_";

    public RecipeResolver(IMonitor monitor)
    {
        this.monitor = monitor;
    }

    public void EnsureUpToDate(bool includeCooking, bool includeMachines, bool preferVanillaWildcards, bool cheapestContextTags)
    {
        if (recipesByOutput.Count == 0
            || indexedCooking != includeCooking
            || indexedMachines != includeMachines
            || indexedPreferVanilla != preferVanillaWildcards
            || indexedCheapestTags != cheapestContextTags
            || indexedSeason != Game1.season)
        {
            RebuildIndex(includeCooking, includeMachines, preferVanillaWildcards, cheapestContextTags);
        }
    }

    public void RebuildIndex(bool includeCooking, bool includeMachines, bool preferVanillaWildcards, bool cheapestContextTags)
    {
        recipesByOutput.Clear();
        dropInTemplates.Clear();
        indexedCooking = includeCooking;
        indexedMachines = includeMachines;
        indexedPreferVanilla = preferVanillaWildcards;
        indexedCheapestTags = cheapestContextTags;
        indexedSeason = Game1.season;

        IndexRecipeDictionary(CraftingRecipe.craftingRecipes, isCooking: false, preferVanillaWildcards);
        if (includeCooking)
            IndexRecipeDictionary(CraftingRecipe.cookingRecipes, isCooking: true, preferVanillaWildcards);

        if (includeMachines)
        {
            List<(string ObjectId, int Price, Item Sample)>? cachedObjectSamples = null;
            IndexMachineRecipes(preferVanillaWildcards, cheapestContextTags, ref cachedObjectSamples);
            IndexBuildingRecipes(preferVanillaWildcards, cheapestContextTags, ref cachedObjectSamples);
        }
    }

    private void IndexRecipeDictionary(Dictionary<string, string> rawRecipes, bool isCooking, bool preferVanillaWildcards)
    {
        foreach (string recipeName in rawRecipes.Keys)
        {
            try
            {
                var recipe = new CraftingRecipe(recipeName, isCooking);
                if (recipe.itemToProduce.Count == 0 || recipe.numberProducedPerCraft <= 0 || recipe.recipeList.Count == 0)
                    continue;

                var ingredients = new List<UncraftingIngredient>();
                foreach ((string ingredientKey, int count) in recipe.recipeList)
                {
                    if (count <= 0)
                        continue;

                    string? resolvedId = ResolveIngredientId(ingredientKey, preferVanillaWildcards);
                    if (resolvedId == null)
                    {
                        monitor.Log($"Could not resolve ingredient '{ingredientKey}' for recipe '{recipe.name}'.", LogLevel.Warn);
                        continue;
                    }

                    ingredients.Add(new UncraftingIngredient(resolvedId, count));
                }

                if (ingredients.Count == 0)
                    continue;

                var uncraftingRecipe = new UncraftingRecipe(
                    recipe.name,
                    recipe.numberProducedPerCraft,
                    ingredients,
                    IsCookingRecipe: isCooking
                );

                foreach (string rawOutputId in recipe.itemToProduce)
                {
                    string qualifiedId = QualifyOutputId(rawOutputId, recipe.bigCraftable);
                    if (ItemRegistry.GetData(qualifiedId) == null)
                        continue;

                    AddRecipe(qualifiedId, uncraftingRecipe);
                }
            }
            catch (Exception ex)
            {
                monitor.Log($"Skipped invalid recipe '{recipeName}': {ex.Message}", LogLevel.Warn);
            }
        }
    }

    private void IndexMachineRecipes(
        bool preferVanillaWildcards,
        bool cheapestContextTags,
        ref List<(string ObjectId, int Price, Item Sample)>? cachedObjectSamples)
    {
        Dictionary<string, MachineData> machineDataMap;
        try
        {
            machineDataMap = Game1.content.Load<Dictionary<string, MachineData>>("Data/Machines");
        }
        catch (Exception ex)
        {
            monitor.Log($"Failed to load Data/Machines: {ex.Message}", LogLevel.Warn);
            return;
        }

        foreach ((string machineId, MachineData machineData) in machineDataMap)
        {
            if (machineData.OutputRules == null || machineData.OutputRules.Count == 0)
                continue;

            string? machineName = ItemRegistry.GetData(machineId)?.DisplayName;

            List<UncraftingIngredient>? additionalIngredients = ResolveAdditionalMachineIngredients(machineData.AdditionalConsumedItems, preferVanillaWildcards);
            if (additionalIngredients == null)
                continue;

            foreach (MachineOutputRule rule in machineData.OutputRules)
            {
                if (rule.Triggers == null || rule.OutputItem == null || rule.OutputItem.Count == 0)
                    continue;

                var claimedExplicitTriggers = new HashSet<MachineOutputTriggerRule>();

                foreach (MachineItemOutput output in rule.OutputItem)
                {
                    if (!string.IsNullOrWhiteSpace(output.OutputMethod))
                        continue;
                    if (output.RandomItemId != null && output.RandomItemId.Count > 0)
                        continue;
                    if (string.IsNullOrWhiteSpace(output.ItemId))
                        continue;
                    if (HasRandomCondition(output.Condition))
                        continue;
                    if (output.CustomData?.ContainsKey("selph.ExtraMachineConfig.RequiredCountMax") == true)
                        continue;

                    int outputCount = output.MinStack > 0 ? output.MinStack : 1;
                    if (output.MaxStack > outputCount)
                        continue;

                    string? qualifiedOutputId;
                    SObject.PreserveType? requiredPreserveType = null;
                    bool isFlavoredDropInQuery = TryParseFlavoredItemDropInQuery(
                        output.ItemId,
                        out string? flavoredBaseId,
                        out SObject.PreserveType? parsedPreserveType
                    );

                    if (isFlavoredDropInQuery)
                    {
                        qualifiedOutputId = flavoredBaseId;
                        requiredPreserveType = parsedPreserveType;
                    }
                    else
                    {
                        qualifiedOutputId = ResolveStaticItemId(output.ItemId);
                    }

                    if (qualifiedOutputId == null)
                        continue;

                    List<(int FuelNumber, UncraftingIngredient Ingredient)>? emcIngredients = ResolveEmcAdditionalIngredients(
                        output,
                        preferVanillaWildcards,
                        cheapestContextTags,
                        ref cachedObjectSamples
                    );
                    if (emcIngredients == null)
                        continue;

                    bool usePreservedInput = isFlavoredDropInQuery
                        || string.Equals(output.PreserveId, "DROP_IN", StringComparison.OrdinalIgnoreCase);

                    bool inheritPreservedFlavor =
                        string.Equals(output.PreserveId, "DROP_IN_PRESERVE", StringComparison.OrdinalIgnoreCase)
                        || output.CustomData?.ContainsKey("selph.ExtraMachineConfig.InheritPreserveId") == true;

                    if ((usePreservedInput || inheritPreservedFlavor) && !isFlavoredDropInQuery && !dropInTemplates.ContainsKey(qualifiedOutputId))
                    {
                        dropInTemplates[qualifiedOutputId] = new DropInFlavorTemplate(
                            output.ObjectInternalName,
                            output.ObjectDisplayName,
                            output.CopyColor,
                            output.CopyPrice
                        );
                    }

                    OutputInputConstraints constraints = ParseOutputInputConstraints(output.Condition);

                    foreach (MachineOutputTriggerRule trigger in rule.Triggers)
                    {
                        if ((trigger.Trigger & MachineOutputTrigger.ItemPlacedInMachine) == 0)
                            continue;

                        if (rule.UseFirstValidOutput && claimedExplicitTriggers.Contains(trigger))
                            continue;

                        string? inputId = ResolveTriggerInputForOutput(
                            trigger,
                            constraints,
                            preferVanillaWildcards,
                            cheapestContextTags,
                            ref cachedObjectSamples
                        );

                        if (inputId == null)
                            continue;

                        if (rule.UseFirstValidOutput
                            && constraints.HasPositiveRestriction
                            && !string.IsNullOrWhiteSpace(trigger.RequiredItemId))
                        {
                            claimedExplicitTriggers.Add(trigger);
                        }

                        int inputCount = trigger.RequiredCount > 0 ? trigger.RequiredCount : 1;

                        var combinedIngredients = new List<UncraftingIngredient>
                        {
                            new(inputId, inputCount)
                        };
                        MergeIngredients(combinedIngredients, additionalIngredients);

                        var fuelNumberToIngredientIndex = new Dictionary<int, int>();
                        foreach ((int fuelNumber, UncraftingIngredient emcIngredient) in emcIngredients)
                        {
                            int idx = MergeIngredientAndGetIndex(combinedIngredients, emcIngredient);
                            fuelNumberToIngredientIndex[fuelNumber] = idx;
                        }

                        Dictionary<string, int>? extraPreserveMap = BuildExtraPreserveMap(
                            output.ModData,
                            fuelNumberToIngredientIndex,
                            usePreservedInput
                        );

                        var uncraftingRecipe = new UncraftingRecipe(
                            $"{machineId}:{rule.Id ?? qualifiedOutputId}",
                            outputCount,
                            combinedIngredients,
                            UsePreservedIdAsPrimaryInput: usePreservedInput,
                            InheritPreservedFlavorToPrimaryInput: inheritPreservedFlavor,
                            RequiredPreserveType: requiredPreserveType,
                            ExtraPreserveModDataToIngredientIndex: extraPreserveMap,
                            SourceName: machineName
                        );
                        AddRecipe(qualifiedOutputId, uncraftingRecipe);
                    }
                }
            }
        }
    }

    private static bool HasRandomCondition(string? condition)
    {
        if (string.IsNullOrWhiteSpace(condition))
            return false;

        string[] clauses = condition.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string clause in clauses)
        {
            string trimmed = clause.TrimStart('!', ' ');
            if (trimmed.StartsWith("RANDOM ", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "RANDOM", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryParseFlavoredItemDropInQuery(
        string itemId,
        out string? baseQualifiedItemId,
        out SObject.PreserveType? preserveType)
    {
        baseQualifiedItemId = null;
        preserveType = null;

        string[] tokens = itemId.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 3)
            return false;
        if (!string.Equals(tokens[0], "FLAVORED_ITEM", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.Equals(tokens[2], "DROP_IN_ID", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!Enum.TryParse(tokens[1], ignoreCase: true, out SObject.PreserveType parsedType))
            return false;

        string? baseId = parsedType switch
        {
            SObject.PreserveType.Wine => "(O)348",
            SObject.PreserveType.Juice => "(O)350",
            SObject.PreserveType.Jelly => "(O)344",
            SObject.PreserveType.Pickle => "(O)342",
            SObject.PreserveType.Honey => "(O)340",
            SObject.PreserveType.Roe => "(O)812",
            SObject.PreserveType.AgedRoe => "(O)447",
            SObject.PreserveType.DriedFruit => "(O)DriedFruit",
            SObject.PreserveType.DriedMushroom => "(O)DriedMushrooms",
            SObject.PreserveType.SmokedFish => "(O)SmokedFish",
            SObject.PreserveType.Bait => "(O)SpecificBait",
            _ => null
        };

        if (baseId == null || ItemRegistry.GetData(baseId) == null)
            return false;

        baseQualifiedItemId = baseId;
        preserveType = parsedType;
        return true;
    }

    private static Dictionary<string, int>? BuildExtraPreserveMap(
        Dictionary<string, string>? outputModData,
        Dictionary<int, int> fuelNumberToIngredientIndex,
        bool usePreservedInput)
    {
        if (outputModData == null || outputModData.Count == 0 || fuelNumberToIngredientIndex.Count == 0)
            return null;

        Dictionary<string, int>? map = null;
        foreach ((string key, string value) in outputModData)
        {
            if (!key.StartsWith(ExtraPreserveKeyPrefix, StringComparison.Ordinal))
                continue;
            if (!value.StartsWith(DropInIdPrefix, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!int.TryParse(value[DropInIdPrefix.Length..], out int fuelNumber))
                continue;
            if (!fuelNumberToIngredientIndex.TryGetValue(fuelNumber, out int ingredientIndex))
                continue;
            if (usePreservedInput && ingredientIndex == 0)
                continue;

            map ??= new Dictionary<string, int>(StringComparer.Ordinal);
            map[key] = ingredientIndex;
        }

        return map;
    }

    private static OutputInputConstraints ParseOutputInputConstraints(string? condition)
    {
        var constraints = new OutputInputConstraints();
        if (string.IsNullOrWhiteSpace(condition))
            return constraints;

        string[] clauses = condition.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string clause in clauses)
        {
            if (clause.Contains('"'))
                continue;

            string[] tokens = clause.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 3 || !string.Equals(tokens[1], "Input", StringComparison.OrdinalIgnoreCase))
                continue;

            bool isNegated = tokens[0].StartsWith('!');
            string queryName = isNegated ? tokens[0][1..] : tokens[0];

            if (string.Equals(queryName, "ITEM_ID", StringComparison.OrdinalIgnoreCase))
            {
                if (!isNegated)
                    constraints.AllowedItemIds ??= new HashSet<string>(StringComparer.Ordinal);

                for (int i = 2; i < tokens.Length; i++)
                {
                    string? resolved = ResolveStaticItemId(tokens[i]);
                    if (resolved == null)
                        continue;

                    if (isNegated)
                        constraints.ExcludedItemIds.Add(resolved);
                    else
                        constraints.AllowedItemIds!.Add(resolved);
                }
            }
            else if (string.Equals(queryName, "ITEM_CONTEXT_TAG", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 2; i < tokens.Length; i++)
                {
                    if (isNegated)
                        constraints.ExcludedContextTags.Add(tokens[i]);
                    else
                        constraints.RequiredContextTags.Add(tokens[i]);
                }
            }
        }

        return constraints;
    }

    private static string? ResolveTriggerInputForOutput(
        MachineOutputTriggerRule trigger,
        OutputInputConstraints constraints,
        bool preferVanillaWildcards,
        bool cheapestContextTags,
        ref List<(string ObjectId, int Price, Item Sample)>? cachedObjectSamples)
    {
        if (!string.IsNullOrWhiteSpace(trigger.RequiredItemId))
        {
            string? inputId = ResolveStaticItemId(trigger.RequiredItemId);
            if (inputId == null)
                return null;

            if (constraints.AllowedItemIds != null && !constraints.AllowedItemIds.Contains(inputId))
                return null;

            if (constraints.ExcludedItemIds.Contains(inputId))
                return null;

            if (constraints.RequiredContextTags.Count > 0 || constraints.ExcludedContextTags.Count > 0)
            {
                Item? sample = ItemRegistry.Create(inputId, 1, quality: 0, allowNull: true);
                if (sample == null)
                    return null;

                if (constraints.RequiredContextTags.Any(tag => !sample.HasContextTag(tag)))
                    return null;

                if (constraints.ExcludedContextTags.Any(tag => sample.HasContextTag(tag)))
                    return null;
            }

            return inputId;
        }

        if (trigger.RequiredTags != null && trigger.RequiredTags.Count > 0)
        {
            var allTags = new List<string>(trigger.RequiredTags);
            allTags.AddRange(constraints.RequiredContextTags);
            foreach (string excludedTag in constraints.ExcludedContextTags)
                allTags.Add($"!{excludedTag}");

            if (constraints.AllowedItemIds != null)
            {
                foreach (string allowedId in constraints.AllowedItemIds)
                {
                    if (constraints.ExcludedItemIds.Contains(allowedId))
                        continue;

                    Item? sample = ItemRegistry.Create(allowedId, 1, quality: 0, allowNull: true);
                    if (sample != null && allTags.All(tag => sample.HasContextTag(tag)))
                        return allowedId;
                }

                return null;
            }

            return ResolveTaggedItem(
                allTags,
                preferVanillaWildcards,
                cheapestContextTags,
                ref cachedObjectSamples,
                constraints.ExcludedItemIds
            );
        }

        return null;
    }

    private void IndexBuildingRecipes(
        bool preferVanillaWildcards,
        bool cheapestContextTags,
        ref List<(string ObjectId, int Price, Item Sample)>? cachedObjectSamples)
    {
        Dictionary<string, BuildingData> buildingDataMap;
        try
        {
            buildingDataMap = Game1.content.Load<Dictionary<string, BuildingData>>("Data/Buildings");
        }
        catch (Exception ex)
        {
            monitor.Log($"Failed to load Data/Buildings: {ex.Message}", LogLevel.Warn);
            return;
        }

        foreach ((string buildingId, BuildingData buildingData) in buildingDataMap)
        {
            if (buildingData.ItemConversions == null || buildingData.ItemConversions.Count == 0)
                continue;

            string? parsedName = TokenParser.ParseText(buildingData.Name);
            string buildingName = !string.IsNullOrWhiteSpace(parsedName) ? parsedName : buildingId;

            foreach (BuildingItemConversion conversion in buildingData.ItemConversions)
            {
                if (conversion.RequiredTags == null || conversion.RequiredTags.Count == 0)
                    continue;
                if (conversion.ProducedItems == null || conversion.ProducedItems.Count == 0)
                    continue;

                GenericSpawnItemDataWithCondition output = conversion.ProducedItems[0];
                if (output.RandomItemId != null && output.RandomItemId.Count > 0)
                    continue;
                if (string.IsNullOrWhiteSpace(output.ItemId))
                    continue;

                int outputCount = output.MinStack > 0 ? output.MinStack : 1;
                if (output.MaxStack > outputCount)
                    continue;

                string? qualifiedOutputId = ResolveStaticItemId(output.ItemId);
                if (qualifiedOutputId == null)
                    continue;

                string? inputId = ResolveTaggedItem(conversion.RequiredTags, preferVanillaWildcards, cheapestContextTags, ref cachedObjectSamples);
                if (inputId == null)
                    continue;

                int inputCount = conversion.RequiredCount > 0 ? conversion.RequiredCount : 1;

                var uncraftingRecipe = new UncraftingRecipe(
                    $"Building:{buildingId}:{qualifiedOutputId}",
                    outputCount,
                    new[] { new UncraftingIngredient(inputId, inputCount) },
                    SourceName: buildingName
                );
                AddRecipe(qualifiedOutputId, uncraftingRecipe);
            }
        }
    }

    private static List<UncraftingIngredient>? ResolveAdditionalMachineIngredients(
        List<MachineItemAdditionalConsumedItems>? additionalItems,
        bool preferVanillaWildcards)
    {
        var resolved = new List<UncraftingIngredient>();
        if (additionalItems == null || additionalItems.Count == 0)
            return resolved;

        foreach (MachineItemAdditionalConsumedItems extra in additionalItems)
        {
            if (string.IsNullOrWhiteSpace(extra.ItemId))
                return null;

            string? extraId = ResolveIngredientId(extra.ItemId, preferVanillaWildcards);
            if (extraId == null)
                return null;

            int count = extra.RequiredCount > 0 ? extra.RequiredCount : 1;
            resolved.Add(new UncraftingIngredient(extraId, count));
        }

        return resolved;
    }

    private static List<(int FuelNumber, UncraftingIngredient Ingredient)>? ResolveEmcAdditionalIngredients(
        MachineItemOutput output,
        bool preferVanillaWildcards,
        bool cheapestContextTags,
        ref List<(string ObjectId, int Price, Item Sample)>? cachedObjectSamples)
    {
        var resolved = new List<(int FuelNumber, UncraftingIngredient Ingredient)>();
        if (output.CustomData == null || output.CustomData.Count == 0)
            return resolved;

        for (int index = 1; ; index++)
        {
            string idKey = $"selph.ExtraMachineConfig.RequirementId.{index}";
            string tagsKey = $"selph.ExtraMachineConfig.RequirementTags.{index}";
            string countKey = $"selph.ExtraMachineConfig.RequirementCount.{index}";

            output.CustomData.TryGetValue(idKey, out string? reqId);
            output.CustomData.TryGetValue(tagsKey, out string? reqTagsRaw);

            if (string.IsNullOrWhiteSpace(reqId) && string.IsNullOrWhiteSpace(reqTagsRaw))
                break;

            string? resolvedId = null;
            if (!string.IsNullOrWhiteSpace(reqId))
            {
                resolvedId = ResolveIngredientId(reqId.Trim(), preferVanillaWildcards);
            }
            else if (!string.IsNullOrWhiteSpace(reqTagsRaw))
            {
                string[] tags = reqTagsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (tags.Length > 0)
                    resolvedId = ResolveTaggedItem(tags, preferVanillaWildcards, cheapestContextTags, ref cachedObjectSamples);
            }

            if (resolvedId == null)
                return null;

            int reqCount = 1;
            if (output.CustomData.TryGetValue(countKey, out string? countRaw)
                && int.TryParse(countRaw, out int parsedCount)
                && parsedCount > 0)
            {
                reqCount = parsedCount;
            }

            resolved.Add((index, new UncraftingIngredient(resolvedId, reqCount)));
        }

        return resolved;
    }

    private static void MergeIngredients(List<UncraftingIngredient> target, IEnumerable<UncraftingIngredient> extras)
    {
        foreach (UncraftingIngredient extra in extras)
            MergeIngredientAndGetIndex(target, extra);
    }

    private static int MergeIngredientAndGetIndex(List<UncraftingIngredient> target, UncraftingIngredient extra)
    {
        int existingIndex = target.FindIndex(i =>
            i.QualifiedItemId == extra.QualifiedItemId
            && i.FlavoredRoeFishId == extra.FlavoredRoeFishId
            && i.PreservedFlavorItemId == extra.PreservedFlavorItemId
            && i.PreserveType == extra.PreserveType
            && i.InheritedColor == extra.InheritedColor);

        if (existingIndex >= 0)
        {
            UncraftingIngredient existing = target[existingIndex];
            target[existingIndex] = existing with { CountPerBatch = existing.CountPerBatch + extra.CountPerBatch };
            return existingIndex;
        }

        target.Add(extra);
        return target.Count - 1;
    }

    private void AddRecipe(string qualifiedOutputId, UncraftingRecipe recipe)
    {
        if (!recipesByOutput.TryGetValue(qualifiedOutputId, out List<UncraftingRecipe>? list))
        {
            list = new List<UncraftingRecipe>();
            recipesByOutput[qualifiedOutputId] = list;
        }

        AddUniqueRecipe(list, recipe, comparePreserveType: true);
    }

    private static void AddUniqueRecipe(List<UncraftingRecipe> list, UncraftingRecipe recipe, bool comparePreserveType = false)
    {
        bool duplicateExists = list.Any(existing =>
            existing.OutputCountPerBatch == recipe.OutputCountPerBatch
            && (!comparePreserveType || existing.RequiredPreserveType == recipe.RequiredPreserveType)
            && existing.Ingredients.Count == recipe.Ingredients.Count
            && existing.Ingredients.SequenceEqual(recipe.Ingredients));

        if (!duplicateExists)
            list.Add(recipe);
    }

    public IReadOnlyList<UncraftingRecipe> GetRecipesForItem(Item item)
    {
        var results = new List<UncraftingRecipe>();

        if (indexedMachines && TryBuildFlavoredMachineRecipe(item) is UncraftingRecipe flavoredRecipe)
            AddUniqueRecipe(results, flavoredRecipe);

        if (recipesByOutput.TryGetValue(item.QualifiedItemId, out List<UncraftingRecipe>? recipes))
        {
            SObject? inputObj = item as SObject;
            string? preservedId = inputObj != null && !string.IsNullOrWhiteSpace(inputObj.preservedParentSheetIndex.Value)
                ? ResolveStaticItemId(inputObj.preservedParentSheetIndex.Value)
                : null;
            SObject.PreserveType? preserveType = inputObj?.preserve.Value;
            Color? inputColor = item is ColoredObject colored ? colored.color.Value : null;

            foreach (UncraftingRecipe recipe in recipes)
            {
                if (recipe.Ingredients.Count == 0)
                    continue;

                if (recipe.RequiredPreserveType.HasValue)
                {
                    if (preserveType != recipe.RequiredPreserveType.Value || preservedId == null)
                        continue;
                }

                var workingIngredients = recipe.Ingredients.ToList();
                bool modified = false;

                if (recipe.UsePreservedIdAsPrimaryInput && preservedId != null)
                {
                    workingIngredients[0] = new UncraftingIngredient(preservedId, workingIngredients[0].CountPerBatch);
                    modified = true;
                }
                else if (recipe.InheritPreservedFlavorToPrimaryInput && preservedId != null)
                {
                    workingIngredients[0] = workingIngredients[0] with
                    {
                        PreservedFlavorItemId = preservedId,
                        PreserveType = preserveType,
                        InheritedColor = inputColor
                    };
                    modified = true;
                }

                if (recipe.ExtraPreserveModDataToIngredientIndex != null)
                {
                    foreach ((string modDataKey, int ingredientIndex) in recipe.ExtraPreserveModDataToIngredientIndex)
                    {
                        if (ingredientIndex < 0 || ingredientIndex >= workingIngredients.Count)
                            continue;
                        if (!item.modData.TryGetValue(modDataKey, out string? extraRawId) || string.IsNullOrWhiteSpace(extraRawId))
                            continue;

                        string? resolvedExtraId = ResolveStaticItemId(extraRawId.Trim());
                        if (resolvedExtraId == null)
                            continue;

                        workingIngredients[ingredientIndex] = new UncraftingIngredient(
                            resolvedExtraId,
                            workingIngredients[ingredientIndex].CountPerBatch
                        );
                        modified = true;
                    }
                }

                if (modified)
                {
                    var merged = new List<UncraftingIngredient>(workingIngredients.Count);
                    MergeIngredients(merged, workingIngredients);
                    AddUniqueRecipe(results, recipe with { Ingredients = merged });
                }
                else
                {
                    AddUniqueRecipe(results, recipe);
                }
            }
        }

        return results;
    }

    private static UncraftingRecipe? TryBuildFlavoredMachineRecipe(Item item)
    {
        if (item is not SObject obj || obj.preserve.Value is not SObject.PreserveType preserveType)
            return null;

        if (string.IsNullOrWhiteSpace(obj.preservedParentSheetIndex.Value))
            return null;

        string? sourceId = ResolveStaticItemId(obj.preservedParentSheetIndex.Value);
        if (sourceId == null)
            return null;

        return preserveType switch
        {
            SObject.PreserveType.Wine
            or SObject.PreserveType.Juice => new UncraftingRecipe(
                $"Flavored:{preserveType}:{sourceId}",
                1,
                new[] { new UncraftingIngredient(sourceId, 1) },
                SourceName: ItemRegistry.GetData("(BC)12")?.DisplayName
            ),

            SObject.PreserveType.Jelly
            or SObject.PreserveType.Pickle => new UncraftingRecipe(
                $"Flavored:{preserveType}:{sourceId}",
                1,
                new[] { new UncraftingIngredient(sourceId, 1) },
                SourceName: ItemRegistry.GetData("(BC)15")?.DisplayName
            ),

            SObject.PreserveType.DriedFruit
            or SObject.PreserveType.DriedMushroom => new UncraftingRecipe(
                $"Flavored:{preserveType}:{sourceId}",
                1,
                new[] { new UncraftingIngredient(sourceId, 5) },
                SourceName: ItemRegistry.GetData("(BC)Dehydrator")?.DisplayName
            ),

            SObject.PreserveType.SmokedFish => new UncraftingRecipe(
                $"Flavored:{preserveType}:{sourceId}",
                1,
                new[]
                {
                    new UncraftingIngredient(sourceId, 1),
                    new UncraftingIngredient("(O)382", 1)
                },
                SourceName: ItemRegistry.GetData("(BC)FishSmoker")?.DisplayName
            ),

            SObject.PreserveType.AgedRoe => new UncraftingRecipe(
                $"Flavored:{preserveType}:{sourceId}",
                1,
                new[] { new UncraftingIngredient("(O)812", 1, FlavoredRoeFishId: sourceId) },
                SourceName: ItemRegistry.GetData("(BC)15")?.DisplayName
            ),

            _ => null
        };
    }

    public List<ResolvedOutputPreview> ResolvePreviewOutputs(UncraftingRecipe recipe, int batches = 1, int outputQuality = 0)
    {
        var results = new List<ResolvedOutputPreview>();
        if (batches <= 0)
            return results;

        foreach (UncraftingIngredient ingredient in recipe.Ingredients)
        {
            long totalLong = (long)ingredient.CountPerBatch * batches;
            int totalCount = (int)Math.Min(totalLong, int.MaxValue);

            Item? displayItem = CreateIngredientItem(ingredient, totalCount, outputQuality);
            if (displayItem != null)
                results.Add(new ResolvedOutputPreview(displayItem, totalCount));
        }

        return results;
    }

    public List<Item> ResolveOutputs(UncraftingRecipe recipe, int batches = 1, int outputQuality = 0)
    {
        var results = new List<Item>();
        if (batches <= 0)
            return results;

        foreach (UncraftingIngredient ingredient in recipe.Ingredients)
        {
            Item? sample = CreateIngredientItem(ingredient, 1, outputQuality);
            if (sample == null)
                continue;

            int maxStack = Math.Max(1, sample.maximumStackSize());
            long remaining = (long)ingredient.CountPerBatch * batches;
            while (remaining > 0)
            {
                int stackSize = (int)Math.Min(remaining, maxStack);
                Item? chunk = CreateIngredientItem(ingredient, stackSize, outputQuality);
                if (chunk == null)
                    break;

                results.Add(chunk);
                remaining -= stackSize;
            }
        }

        return results;
    }

    private Item? CreateIngredientItem(UncraftingIngredient ingredient, int stackSize, int requestedQuality)
    {
        if (!string.IsNullOrWhiteSpace(ingredient.FlavoredRoeFishId))
        {
            if (ItemRegistry.Create(ingredient.FlavoredRoeFishId, 1, quality: 0, allowNull: true) is SObject fishObj)
            {
                SObject roe = ItemRegistry.GetObjectTypeDefinition().CreateFlavoredRoe(fishObj);
                roe.Stack = stackSize;
                roe.Quality = CanApplyQuality(roe) ? requestedQuality : 0;
                return roe;
            }
        }

        if (!string.IsNullOrWhiteSpace(ingredient.PreservedFlavorItemId))
        {
            ParsedItemData? baseData = ItemRegistry.GetData(ingredient.QualifiedItemId);
            ParsedItemData? preservedData = ItemRegistry.GetData(ingredient.PreservedFlavorItemId);

            if (baseData != null && preservedData != null)
            {
                DropInFlavorTemplate? template = dropInTemplates.GetValueOrDefault(ingredient.QualifiedItemId);

                Item? created = ingredient.InheritedColor.HasValue
                    && (template?.CopyColor ?? true)
                    && ingredient.QualifiedItemId.StartsWith("(O)", StringComparison.Ordinal)
                    ? new ColoredObject(baseData.ItemId, stackSize, ingredient.InheritedColor.Value)
                    : ItemRegistry.Create(ingredient.QualifiedItemId, stackSize, quality: 0, allowNull: true);

                if (created is SObject sObj)
                {
                    sObj.preservedParentSheetIndex.Value = preservedData.ItemId;
                    if (ingredient.PreserveType.HasValue)
                        sObj.preserve.Value = ingredient.PreserveType.Value;

                    string internalTemplate = !string.IsNullOrWhiteSpace(template?.ObjectInternalName)
                        ? template.ObjectInternalName
                        : $"{preservedData.InternalName} {baseData.InternalName}";
                    sObj.Name = internalTemplate
                        .Replace("{0}", preservedData.InternalName, StringComparison.Ordinal)
                        .Replace("PRESERVE_ID", preservedData.ItemId, StringComparison.Ordinal);

                    string rawDisplay = !string.IsNullOrWhiteSpace(template?.ObjectDisplayName)
                        ? template.ObjectDisplayName
                        : baseData.DisplayName;
                    const string placeholder = "__UNCRAFT_PRESERVED__";
                    string tokenizedDisplay = rawDisplay
                        .Replace("%PRESERVED_DISPLAY_NAME", placeholder, StringComparison.Ordinal)
                        .Replace("{0}", placeholder, StringComparison.Ordinal);
                    string parsedDisplay = TokenParser.ParseText(tokenizedDisplay);
                    sObj.displayNameFormat = parsedDisplay.Replace(placeholder, preservedData.DisplayName, StringComparison.Ordinal);

                    if (template?.CopyPrice == true
                        && ItemRegistry.Create(ingredient.PreservedFlavorItemId, 1, quality: 0, allowNull: true) is SObject preservedSample)
                    {
                        sObj.Price = Math.Max(0, preservedSample.Price);
                    }

                    sObj.Quality = CanApplyQuality(sObj) ? requestedQuality : 0;
                    return sObj;
                }
            }
        }

        Item? item = ItemRegistry.Create(ingredient.QualifiedItemId, stackSize, quality: 0, allowNull: true);
        if (item != null)
            item.Quality = CanApplyQuality(item) ? requestedQuality : 0;

        return item;
    }

    private static bool CanApplyQuality(Item item)
    {
        if (item is not SObject obj || obj.bigCraftable.Value)
            return false;

        return obj.Category is not (SObject.metalResources or SObject.buildingResources or SObject.CraftingCategory or SObject.SeedsCategory);
    }

    public static bool HasInternalContents(Item item)
    {
        if (item is Chest chest && chest.Items.Any(i => i != null))
            return true;

        if (item is StorageFurniture furniture && furniture.heldItems.Any(i => i != null))
            return true;

        if (item is Tool tool && tool.attachments.Any(i => i != null))
            return true;

        if (item is SObject obj && obj.heldObject.Value != null)
            return true;

        return false;
    }

    private static string QualifyOutputId(string rawId, bool isBigCraftable)
    {
        if (rawId.StartsWith('('))
            return rawId;

        return isBigCraftable ? $"(BC){rawId}" : $"(O){rawId}";
    }

    private static string? ResolveIngredientId(string ingredientKey, bool preferVanillaWildcards)
    {
        if (int.TryParse(ingredientKey, out int numericId) && numericId < 0)
            return FindItemForCategory(numericId, preferVanillaWildcards);

        return ResolveStaticItemId(ingredientKey);
    }

    private static string? ResolveStaticItemId(string itemId)
    {
        if (itemId.StartsWith('('))
            return ItemRegistry.GetData(itemId) != null ? itemId : null;

        foreach (string prefix in FallbackTypePrefixes)
        {
            string candidate = prefix + itemId;
            if (ItemRegistry.GetData(candidate) != null)
                return candidate;
        }

        return null;
    }

    private static string? ResolveTaggedItem(
        IReadOnlyList<string> requiredTags,
        bool preferVanillaWildcards,
        bool cheapestContextTags,
        ref List<(string ObjectId, int Price, Item Sample)>? cachedObjectSamples,
        HashSet<string>? excludedQualifiedIds = null)
    {
        if (cachedObjectSamples == null)
        {
            cachedObjectSamples = new List<(string ObjectId, int Price, Item Sample)>(Game1.objectData.Count);
            foreach ((string objectId, ObjectData data) in Game1.objectData)
            {
                if (WildcardBlacklist.Contains(objectId))
                    continue;

                Item? sample = ItemRegistry.Create($"(O){objectId}", 1, quality: 0, allowNull: true);
                if (sample != null)
                    cachedObjectSamples.Add((objectId, data.Price, sample));
            }
        }

        IEnumerable<(string ObjectId, int Price, Item Sample)> matches = cachedObjectSamples
            .Where(entry =>
                (excludedQualifiedIds == null || !excludedQualifiedIds.Contains(entry.Sample.QualifiedItemId))
                && requiredTags.All(tag => entry.Sample.HasContextTag(tag)));

        if (preferVanillaWildcards)
        {
            var vanillaMatches = matches.Where(entry => IsVanillaObjectId(entry.ObjectId)).ToList();
            if (vanillaMatches.Count > 0)
                matches = vanillaMatches;
        }

        if (cheapestContextTags)
        {
            var pricedMatch = matches
                .Where(entry => entry.Price > 0)
                .OrderBy(entry => entry.Price)
                .ThenBy(entry => entry.ObjectId, StringComparer.Ordinal)
                .FirstOrDefault();

            if (pricedMatch.Sample != null)
                return pricedMatch.Sample.QualifiedItemId;

            var anyCheapest = matches
                .Where(entry => entry.Price >= 0)
                .OrderBy(entry => entry.Price)
                .ThenBy(entry => entry.ObjectId, StringComparer.Ordinal)
                .FirstOrDefault();

            return anyCheapest.Sample?.QualifiedItemId;
        }

        return matches.FirstOrDefault().Sample?.QualifiedItemId;
    }

    private static string? FindItemForCategory(int categoryId, bool preferVanillaWildcards)
    {
        if (categoryId == -777)
        {
            return Game1.season switch
            {
                Season.Spring => "(O)495",
                Season.Summer => "(O)496",
                Season.Fall => "(O)497",
                Season.Winter => "(O)498",
                _ => "(O)495"
            };
        }

        IEnumerable<KeyValuePair<string, ObjectData>> matches = Game1.objectData
            .Where(kvp => kvp.Value.Category == categoryId && !WildcardBlacklist.Contains(kvp.Key));

        if (preferVanillaWildcards)
        {
            var vanillaMatches = matches.Where(kvp => IsVanillaObjectId(kvp.Key)).ToList();
            if (vanillaMatches.Count > 0)
                matches = vanillaMatches;
        }

        var pricedMatch = matches
            .Where(kvp => kvp.Value.Price > 0)
            .OrderBy(kvp => kvp.Value.Price)
            .ThenBy(kvp => kvp.Key, StringComparer.Ordinal)
            .FirstOrDefault();

        if (!string.IsNullOrEmpty(pricedMatch.Key))
            return $"(O){pricedMatch.Key}";

        var anyMatch = matches
            .Where(kvp => kvp.Value.Price >= 0)
            .OrderBy(kvp => kvp.Value.Price)
            .ThenBy(kvp => kvp.Key, StringComparer.Ordinal)
            .FirstOrDefault();

        return !string.IsNullOrEmpty(anyMatch.Key) ? $"(O){anyMatch.Key}" : null;
    }

    private static bool IsVanillaObjectId(string objectId)
    {
        return int.TryParse(objectId, out _);
    }
}