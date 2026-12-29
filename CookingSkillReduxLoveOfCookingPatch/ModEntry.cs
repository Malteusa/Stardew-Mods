using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;
using SObject = StardewValley.Object;

namespace CookingSkillReduxLoCBulkPatch
{
    public class ModEntry : Mod
    {
        private sealed class BatchContext
        {
            public bool SuppressSingleExp;
            public readonly Dictionary<SObject, int> OriginalStacks = new(ReferenceEqualityComparer.Instance);
            public readonly HashSet<SObject> CompletedItems = new(ReferenceEqualityComparer.Instance);
        }

        [ThreadStatic]
        private static BatchContext _currentBatch;

        private static IMonitor _monitor;

        // Cached reflection members from CookingSkillRedux
        private static FieldInfo _reduxConfigField;
        private static FieldInfo _reduxInstanceField;
        private static PropertyInfo _reduxI18nProp;
        private static PropertyInfo _expFromCookingProp;
        private static PropertyInfo _expFromEdibilityProp;
        private static PropertyInfo _bonusExpLimitProp;
        private static Action<Farmer, int> _addExpDelegate;

        // Cached interface properties from CookingSkillRedux's IPostCookEvent
        private static PropertyInfo _eventPlayerProp;
        private static PropertyInfo _eventRecipeProp;
        private static PropertyInfo _eventCookedItemsProp;

        public override void Entry(IModHelper helper)
        {
            _monitor = this.Monitor;
            helper.Events.GameLoop.GameLaunched += this.OnGameLaunched;
        }

        [EventPriority(EventPriority.High)]
        private void OnGameLaunched(object sender, GameLaunchedEventArgs e)
        {
            if (!this.Helper.ModRegistry.IsLoaded("moonslime.CookingSkill") ||
                !this.Helper.ModRegistry.IsLoaded("blueberry.LoveOfCooking"))
            {
                this.Monitor.Log("Required mods not loaded; skipping patches.", LogLevel.Warn);
                return;
            }

            if (!this.ResolveMembers(
                out MethodInfo locPostCraftMethod,
                out MethodInfo postCookMethod,
                out MethodInfo addExpMethod))
            {
                this.Monitor.Log("Failed to resolve CookingSkillRedux internals; patch not applied.", LogLevel.Error);
                return;
            }

            var harmony = new Harmony(this.ModManifest.UniqueID);

            harmony.Patch(
                original: locPostCraftMethod,
                prefix: new HarmonyMethod(typeof(ModEntry), nameof(LoveOfCookingPostCraft_Prefix)),
                postfix: new HarmonyMethod(typeof(ModEntry), nameof(LoveOfCookingPostCraft_Postfix)),
                finalizer: new HarmonyMethod(typeof(ModEntry), nameof(LoveOfCookingPostCraft_Finalizer))
            );

            harmony.Patch(
                original: postCookMethod,
                postfix: new HarmonyMethod(typeof(ModEntry), nameof(PostCook_Postfix))
            );

            harmony.Patch(
                original: addExpMethod,
                prefix: new HarmonyMethod(typeof(ModEntry), nameof(AddEXP_Prefix))
            );

            this.Monitor.Log("Patched CookingSkillRedux for Love of Cooking bulk cooking EXP.", LogLevel.Info);
        }

        private bool ResolveMembers(
            out MethodInfo locPostCraftMethod,
            out MethodInfo postCookMethod,
            out MethodInfo addExpMethod)
        {
            locPostCraftMethod = null;
            postCookMethod = null;
            addExpMethod = null;

            Type eventsType = AccessTools.TypeByName("CookingSkillRedux.Core.Events");
            Type utilitiesType = AccessTools.TypeByName("CookingSkillRedux.Utilities");
            Type modEntryType = AccessTools.TypeByName("CookingSkillRedux.ModEntry");
            Type configType = AccessTools.TypeByName("CookingSkillRedux.Config");

            if (eventsType is null || utilitiesType is null || modEntryType is null || configType is null)
                return false;

            locPostCraftMethod = AccessTools.Method(eventsType, "LoveOfCookingPostCraftEvent");
            postCookMethod = AccessTools.Method(eventsType, "PostCook");
            addExpMethod = AccessTools.Method(utilitiesType, "AddEXP", new[] { typeof(Farmer), typeof(int) });

            if (locPostCraftMethod is null || postCookMethod is null || addExpMethod is null)
                return false;

            ParameterInfo[] parameters = locPostCraftMethod.GetParameters();
            if (parameters.Length != 1)
                return false;

            Type eventInterfaceType = parameters[0].ParameterType;
            _eventPlayerProp = GetInterfaceProperty(eventInterfaceType, "Player");
            _eventRecipeProp = GetInterfaceProperty(eventInterfaceType, "Recipe");
            _eventCookedItemsProp = GetInterfaceProperty(eventInterfaceType, "CookedItems");

            if (_eventPlayerProp is null || _eventRecipeProp is null || _eventCookedItemsProp is null)
                return false;

            _addExpDelegate = (Action<Farmer, int>)Delegate.CreateDelegate(typeof(Action<Farmer, int>), addExpMethod);

            _reduxConfigField = AccessTools.Field(modEntryType, "Config");
            _reduxInstanceField = AccessTools.Field(modEntryType, "Instance");
            _reduxI18nProp = AccessTools.Property(modEntryType, "I18n");

            _expFromCookingProp = AccessTools.Property(configType, "ExperienceFromCooking");
            _expFromEdibilityProp = AccessTools.Property(configType, "ExperienceFromEdibility");
            _bonusExpLimitProp = AccessTools.Property(configType, "BonusExpLimit");

            return _reduxConfigField is not null
                && _reduxInstanceField is not null
                && _reduxI18nProp is not null
                && _expFromCookingProp is not null
                && _expFromEdibilityProp is not null
                && _bonusExpLimitProp is not null;
        }

        private static PropertyInfo GetInterfaceProperty(Type interfaceType, string name)
        {
            PropertyInfo prop = interfaceType.GetProperty(name);
            if (prop is not null)
                return prop;

            foreach (Type baseInterface in interfaceType.GetInterfaces())
            {
                prop = baseInterface.GetProperty(name);
                if (prop is not null)
                    return prop;
            }

            return null;
        }

        private static void LoveOfCookingPostCraft_Prefix(object __0)
        {
            if (__0 is null)
                return;

            var player = _eventPlayerProp.GetValue(__0) as Farmer;
            var cookedItems = _eventCookedItemsProp.GetValue(__0) as IEnumerable<SObject>;
            if (player is null || cookedItems is null)
            {
                _monitor.Log("LoveOfCookingPostCraft_Prefix: Player or CookedItems was null.", LogLevel.Warn);
                return;
            }

            var batch = new BatchContext { SuppressSingleExp = true };
            foreach (SObject item in cookedItems)
            {
                if (item is not null)
                    batch.OriginalStacks[item] = item.Stack;
            }

            _currentBatch = batch;
        }

        private static void PostCook_Postfix(Item __result)
        {
            if (_currentBatch is null)
                return;

            if (__result is SObject obj)
                _currentBatch.CompletedItems.Add(obj);
        }

        private static bool AddEXP_Prefix()
        {
            // Suppress Redux's 1x AddEXP call inside PostCook during an LoC batch;
            // full batch EXP will be awarded in LoveOfCookingPostCraft_Postfix.
            return _currentBatch is not { SuppressSingleExp: true };
        }

        private static void LoveOfCookingPostCraft_Postfix(object __0)
        {
            BatchContext batch = _currentBatch;
            if (batch is null || __0 is null)
                return;

            // Allow Utilities.AddEXP calls below to execute normally
            batch.SuppressSingleExp = false;

            var who = _eventPlayerProp.GetValue(__0) as Farmer;
            var recipe = _eventRecipeProp.GetValue(__0) as CraftingRecipe;
            var cookedItems = _eventCookedItemsProp.GetValue(__0) as IEnumerable<SObject>;
            if (who is null || recipe is null || cookedItems is null)
            {
                _monitor.Log("LoveOfCookingPostCraft_Postfix: Event data was null.", LogLevel.Warn);
                return;
            }

            object config = _reduxConfigField.GetValue(null);
            if (config is null)
            {
                _monitor.Log("LoveOfCookingPostCraft_Postfix: CookingSkillRedux.ModEntry.Config was null.", LogLevel.Warn);
                return;
            }

            int expFromCooking = (int)_expFromCookingProp.GetValue(config);
            float expFromEdibility = (float)_expFromEdibilityProp.GetValue(config);
            int bonusExpLimit = (int)_bonusExpLimitProp.GetValue(config);

            object reduxInstance = _reduxInstanceField.GetValue(null);
            var i18n = reduxInstance is not null ? _reduxI18nProp.GetValue(reduxInstance) as ITranslationHelper : null;

            int perCraft = Math.Max(1, recipe.numberProducedPerCraft);
            int totalCraftsProcessed = 0;

            foreach (SObject obj in cookedItems)
            {
                if (obj is null ||
                    !batch.CompletedItems.Contains(obj) ||
                    !batch.OriginalStacks.TryGetValue(obj, out int originalStack))
                {
                    continue;
                }

                int craftCount = Math.Max(1, originalStack / perCraft);
                who.recipesCooked.TryGetValue(obj.ItemId, out int baseCookedCount);
                float bonusExp = obj.Edibility * expFromEdibility;

                for (int i = 0; i < craftCount; i++)
                {
                    int cookedCount = baseCookedCount + totalCraftsProcessed;

                    float exp = expFromCooking;
                    if (cookedCount <= bonusExpLimit)
                    {
                        exp += bonusExp;
                    }
                    else
                    {
                        float min = Math.Max(1, cookedCount - bonusExpLimit);
                        exp += bonusExp / min;
                    }

                    // PostCook already shows the message if baseCookedCount == bonusExpLimit - 1;
                    // only show it here if the player crosses the threshold mid-batch.
                    if (cookedCount == bonusExpLimit - 1 && cookedCount > baseCookedCount && i18n is not null)
                    {
                        Game1.showGlobalMessage(i18n.Get("moonslime.Cooking.no_more_bonus_exp"));
                    }

                    _addExpDelegate(who, (int)Math.Floor(exp));
                    totalCraftsProcessed++;
                }
            }

            _monitor.Log($"Granted Redux cooking EXP for {totalCraftsProcessed} bulk-cooked crafts of '{recipe.name}'.", LogLevel.Trace);
        }

        private static Exception LoveOfCookingPostCraft_Finalizer(Exception __exception)
        {
            _currentBatch = null;
            return __exception;
        }
    }
}