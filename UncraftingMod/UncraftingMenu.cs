using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Menus;

namespace UncraftingMod;

public sealed class UncraftingMenu : IClickableMenu
{
    private enum BatchMode
    {
        Single,
        Ten,
        All
    }

    private const int MenuWidth = 832;
    private const int MenuHeight = 600;
    private const int SlotSize = 64;

    private readonly ModConfig config;
    private readonly RecipeResolver resolver;
    private readonly ITranslationHelper i18n;

    private readonly string titleText;
    private readonly string inputLabelText;
    private readonly string outputsLabelText;
    private readonly string cookingOutputsLabelText;
    private readonly string uncraftButtonText;
    private readonly string noRecipesText;
    private readonly string overflowHeaderText;
    private readonly string wrappedEmptyHint;

    private InventoryMenu playerInventory = null!;
    private Rectangle inputSlotBounds;
    private Rectangle modeButtonBounds;
    private Rectangle uncraftButtonBounds;
    private Rectangle prevRecipeButtonBounds;
    private Rectangle nextRecipeButtonBounds;

    private Item? heldItem;
    private Item? hoveredItem;
    private Item? inputItem;

    private readonly List<UncraftingRecipe> matchingRecipes = new();
    private int selectedRecipeIndex;
    private BatchMode batchMode = BatchMode.Single;
    private List<ResolvedOutputPreview> previewOutputs = new();
    private readonly List<(Rectangle Bounds, ResolvedOutputPreview Output)> previewSlots = new();
    private readonly List<string> cachedOverflowLines = new();

    public UncraftingMenu(ModConfig config, RecipeResolver resolver, ITranslationHelper i18n)
    {
        this.config = config;
        this.resolver = resolver;
        this.i18n = i18n;

        titleText = i18n.Get("menu.title");
        inputLabelText = i18n.Get("menu.input-label");
        outputsLabelText = i18n.Get("menu.outputs-label");
        cookingOutputsLabelText = i18n.Get("menu.outputs-label-cooking");
        uncraftButtonText = i18n.Get("menu.uncraft-button");
        noRecipesText = i18n.Get("menu.no-recipes");
        overflowHeaderText = i18n.Get("menu.overflow-header");
        wrappedEmptyHint = Game1.parseText(i18n.Get("menu.empty-hint"), Game1.smallFont, 450);

        int x = (Game1.uiViewport.Width - MenuWidth) / 2;
        int y = (Game1.uiViewport.Height - MenuHeight) / 2;
        initialize(x, y, MenuWidth, MenuHeight, showUpperRightCloseButton: true);

        SetupLayout();
    }

    private void SetupLayout()
    {
        int invX = xPositionOnScreen + (width - 768) / 2;
        int invY = yPositionOnScreen + height - 224;
        playerInventory = new InventoryMenu(invX, invY, playerInventory: true);

        inputSlotBounds = new Rectangle(xPositionOnScreen + 60, yPositionOnScreen + 128, SlotSize, SlotSize);
        modeButtonBounds = new Rectangle(xPositionOnScreen + 136, yPositionOnScreen + 138, 92, 44);
        uncraftButtonBounds = new Rectangle(xPositionOnScreen + 48, yPositionOnScreen + 252, 164, 52);

        prevRecipeButtonBounds = new Rectangle(xPositionOnScreen + 320, yPositionOnScreen + 296, 44, 44);
        nextRecipeButtonBounds = new Rectangle(xPositionOnScreen + 550, yPositionOnScreen + 296, 44, 44);

        RebuildPreviewSlotBounds();
    }

    public override void gameWindowSizeChanged(Rectangle oldBounds, Rectangle newBounds)
    {
        base.gameWindowSizeChanged(oldBounds, newBounds);
        xPositionOnScreen = (Game1.uiViewport.Width - MenuWidth) / 2;
        yPositionOnScreen = (Game1.uiViewport.Height - MenuHeight) / 2;
        initialize(xPositionOnScreen, yPositionOnScreen, MenuWidth, MenuHeight, showUpperRightCloseButton: true);
        SetupLayout();
    }

    private void RefreshRecipes()
    {
        matchingRecipes.Clear();
        selectedRecipeIndex = 0;

        if (inputItem != null)
            matchingRecipes.AddRange(resolver.GetRecipesForItem(inputItem));

        RefreshPreviewOutputs();
    }

    private void RefreshPreviewOutputs()
    {
        previewOutputs.Clear();
        cachedOverflowLines.Clear();

        UncraftingRecipe? recipe = GetSelectedRecipe();
        if (recipe != null)
        {
            int availableBatches = GetAvailableBatches(recipe);
            if (batchMode == BatchMode.Ten && availableBatches < 10)
                batchMode = BatchMode.Single;

            int previewBatches = Math.Max(1, GetBatchCount(recipe));
            previewOutputs = resolver.ResolvePreviewOutputs(recipe, previewBatches, GetOutputQuality());

            foreach (ResolvedOutputPreview entry in previewOutputs)
            {
                int maxStack = Math.Max(1, entry.DisplayItem.maximumStackSize());
                if (entry.TotalCount > maxStack)
                {
                    cachedOverflowLines.Add(i18n.Get("menu.overflow-entry", new
                    {
                        name = entry.DisplayItem.DisplayName,
                        total = entry.TotalCount,
                        amount = entry.TotalCount - maxStack
                    }));
                }
            }
        }
        else
        {
            batchMode = BatchMode.Single;
        }

        RebuildPreviewSlotBounds();
    }

    private int GetOutputQuality()
    {
        if (!config.RetainInputQuality || inputItem == null)
            return 0;

        return inputItem.Quality;
    }

    private int GetAvailableBatches(UncraftingRecipe recipe)
    {
        if (inputItem == null || recipe.OutputCountPerBatch <= 0)
            return 0;

        return inputItem.Stack / recipe.OutputCountPerBatch;
    }

    private int GetBatchCount(UncraftingRecipe recipe)
    {
        int availableBatches = GetAvailableBatches(recipe);
        if (availableBatches <= 0)
            return 0;

        return batchMode switch
        {
            BatchMode.All => availableBatches,
            BatchMode.Ten => availableBatches >= 10 ? 10 : 1,
            _ => 1
        };
    }

    private void RebuildPreviewSlotBounds()
    {
        previewSlots.Clear();

        int startX = xPositionOnScreen + 320;
        int startY = yPositionOnScreen + 116;
        const int columns = 6;
        const int spacing = 72;

        for (int i = 0; i < previewOutputs.Count; i++)
        {
            int col = i % columns;
            int row = i / columns;
            var rect = new Rectangle(startX + col * spacing, startY + row * spacing, SlotSize, SlotSize);
            previewSlots.Add((rect, previewOutputs[i]));
        }
    }

    private UncraftingRecipe? GetSelectedRecipe()
    {
        if (matchingRecipes.Count == 0 || selectedRecipeIndex < 0 || selectedRecipeIndex >= matchingRecipes.Count)
            return null;

        return matchingRecipes[selectedRecipeIndex];
    }

    private bool ShowModeButton(UncraftingRecipe? recipe, bool canUncraft)
    {
        return recipe != null && canUncraft && GetAvailableBatches(recipe) > 1;
    }

    private string GetModeButtonText()
    {
        return batchMode switch
        {
            BatchMode.Ten => i18n.Get("menu.mode.ten"),
            BatchMode.All => i18n.Get("menu.mode.all"),
            _ => i18n.Get("menu.mode.single")
        };
    }

    private bool CanUncraft(out string statusText)
    {
        if (inputItem == null)
        {
            statusText = i18n.Get("status.empty");
            return false;
        }

        UncraftingRecipe? recipe = GetSelectedRecipe();
        if (recipe == null)
        {
            statusText = i18n.Get("status.not-uncraftable");
            return false;
        }

        if (!config.AllowUncraftingNonEmptyContainers && RecipeResolver.HasInternalContents(inputItem))
        {
            statusText = i18n.Get("status.non-empty-container");
            return false;
        }

        if (inputItem.Stack < recipe.OutputCountPerBatch)
        {
            int missing = recipe.OutputCountPerBatch - inputItem.Stack;
            statusText = i18n.Get("status.need-more", new
            {
                missing,
                current = inputItem.Stack,
                required = recipe.OutputCountPerBatch
            });
            return false;
        }

        if (previewOutputs.Count == 0)
        {
            statusText = i18n.Get("status.no-outputs");
            return false;
        }

        statusText = i18n.Get("status.ready");
        return true;
    }

    public override void receiveLeftClick(int x, int y, bool playSound = true)
    {
        base.receiveLeftClick(x, y, playSound);
        if (Game1.activeClickableMenu != this)
            return;

        if (inputSlotBounds.Contains(x, y))
        {
            HandleInputSlotLeftClick();
            return;
        }

        UncraftingRecipe? recipe = GetSelectedRecipe();
        bool canUncraft = CanUncraft(out _);

        if (ShowModeButton(recipe, canUncraft) && modeButtonBounds.Contains(x, y))
        {
            int availableBatches = recipe != null ? GetAvailableBatches(recipe) : 0;

            batchMode = batchMode switch
            {
                BatchMode.Single when availableBatches >= 10 => BatchMode.Ten,
                BatchMode.Single => BatchMode.All,
                BatchMode.Ten => BatchMode.All,
                _ => BatchMode.Single
            };

            RefreshPreviewOutputs();
            Game1.playSound("smallSelect");
            return;
        }

        if (matchingRecipes.Count > 1)
        {
            if (prevRecipeButtonBounds.Contains(x, y))
            {
                selectedRecipeIndex = (selectedRecipeIndex - 1 + matchingRecipes.Count) % matchingRecipes.Count;
                RefreshPreviewOutputs();
                Game1.playSound("smallSelect");
                return;
            }

            if (nextRecipeButtonBounds.Contains(x, y))
            {
                selectedRecipeIndex = (selectedRecipeIndex + 1) % matchingRecipes.Count;
                RefreshPreviewOutputs();
                Game1.playSound("smallSelect");
                return;
            }
        }

        if (uncraftButtonBounds.Contains(x, y) && canUncraft)
        {
            PerformUncraft();
            return;
        }

        heldItem = playerInventory.leftClick(x, y, heldItem, playSound);
    }

    public override void receiveRightClick(int x, int y, bool playSound = true)
    {
        if (inputSlotBounds.Contains(x, y))
        {
            HandleInputSlotRightClick();
            return;
        }

        heldItem = playerInventory.rightClick(x, y, heldItem, playSound);
    }

    private void HandleInputSlotLeftClick()
    {
        if (heldItem != null && inputItem == null)
        {
            inputItem = heldItem;
            heldItem = null;
            RefreshRecipes();
            Game1.playSound("stoneStep");
        }
        else if (heldItem != null && inputItem != null)
        {
            if (inputItem.canStackWith(heldItem))
            {
                int space = inputItem.maximumStackSize() - inputItem.Stack;
                int toMove = Math.Min(space, heldItem.Stack);
                if (toMove > 0)
                {
                    inputItem.Stack += toMove;
                    heldItem.Stack -= toMove;
                    if (heldItem.Stack <= 0)
                        heldItem = null;
                    RefreshPreviewOutputs();
                    Game1.playSound("stoneStep");
                }
            }
            else
            {
                (inputItem, heldItem) = (heldItem, inputItem);
                RefreshRecipes();
                Game1.playSound("stoneStep");
            }
        }
        else if (heldItem == null && inputItem != null)
        {
            heldItem = inputItem;
            inputItem = null;
            RefreshRecipes();
            Game1.playSound("dwop");
        }
    }

    private void HandleInputSlotRightClick()
    {
        if (heldItem != null)
        {
            if (inputItem == null)
            {
                inputItem = heldItem.getOne();
                inputItem.Stack = 1;
                heldItem.Stack -= 1;
                if (heldItem.Stack <= 0)
                    heldItem = null;
                RefreshRecipes();
                Game1.playSound("stoneStep");
            }
            else if (inputItem.canStackWith(heldItem) && inputItem.Stack < inputItem.maximumStackSize())
            {
                inputItem.Stack += 1;
                heldItem.Stack -= 1;
                if (heldItem.Stack <= 0)
                    heldItem = null;
                RefreshPreviewOutputs();
                Game1.playSound("stoneStep");
            }
        }
        else if (inputItem != null)
        {
            int take = Math.Max(1, inputItem.Stack / 2);
            heldItem = inputItem.getOne();
            heldItem.Stack = take;
            inputItem.Stack -= take;
            if (inputItem.Stack <= 0)
            {
                inputItem = null;
                RefreshRecipes();
            }
            else
            {
                RefreshPreviewOutputs();
            }
            Game1.playSound("dwop");
        }
    }

    private void PerformUncraft()
    {
        UncraftingRecipe? recipe = GetSelectedRecipe();
        if (recipe == null || inputItem == null)
            return;

        int batches = GetBatchCount(recipe);
        if (batches <= 0)
            return;

        List<Item> outputs = resolver.ResolveOutputs(recipe, batches, GetOutputQuality());
        if (outputs.Count == 0)
            return;

        inputItem.Stack -= batches * recipe.OutputCountPerBatch;
        if (inputItem.Stack <= 0)
        {
            inputItem = null;
            RefreshRecipes();
        }
        else
        {
            RefreshPreviewOutputs();
        }

        foreach (Item output in outputs)
            GiveOrDropItem(output);

        Game1.playSound("coin");
    }

    private static void GiveOrDropItem(Item item)
    {
        Item? remainder = Game1.player.addItemToInventory(item);
        if (remainder != null)
            Game1.createItemDebris(remainder, Game1.player.getStandingPosition(), Game1.player.FacingDirection, Game1.player.currentLocation);
    }

    public override void performHoverAction(int x, int y)
    {
        base.performHoverAction(x, y);

        hoveredItem = playerInventory.hover(x, y, heldItem);

        if (inputSlotBounds.Contains(x, y) && inputItem != null)
            hoveredItem = inputItem;

        foreach ((Rectangle bounds, ResolvedOutputPreview output) in previewSlots)
        {
            if (bounds.Contains(x, y))
            {
                hoveredItem = output.DisplayItem;
                break;
            }
        }
    }

    protected override void cleanupBeforeExit()
    {
        if (heldItem != null)
        {
            GiveOrDropItem(heldItem);
            heldItem = null;
        }

        if (inputItem != null)
        {
            GiveOrDropItem(inputItem);
            inputItem = null;
        }

        base.cleanupBeforeExit();
    }

    public override void draw(SpriteBatch b)
    {
        b.Draw(Game1.fadeToBlackRect, Game1.graphics.GraphicsDevice.Viewport.Bounds, Color.Black * 0.75f);

        drawTextureBox(b, Game1.menuTexture, new Rectangle(0, 256, 60, 60), xPositionOnScreen, yPositionOnScreen, width, height, Color.White);

        Utility.drawTextWithShadow(b, titleText, Game1.dialogueFont, new Vector2(xPositionOnScreen + 36, yPositionOnScreen + 24), Game1.textColor);

        // Input section
        Utility.drawTextWithShadow(b, inputLabelText, Game1.smallFont, new Vector2(inputSlotBounds.X + 4, inputSlotBounds.Y - 34), Game1.textColor);
        b.Draw(Game1.menuTexture, inputSlotBounds, new Rectangle(128, 128, 64, 64), Color.White);
        inputItem?.drawInMenu(b, new Vector2(inputSlotBounds.X, inputSlotBounds.Y), 1f);

        UncraftingRecipe? selectedRecipe = GetSelectedRecipe();
        bool canUncraft = CanUncraft(out string statusText);

        // Mode toggle button beside Input (1x / 10x / All)
        if (ShowModeButton(selectedRecipe, canUncraft))
            DrawTextButton(b, modeButtonBounds, GetModeButtonText(), Color.White, Game1.textColor);

        // Status text
        Color statusColor = canUncraft ? Color.DarkGreen : Color.DarkRed;
        Utility.drawTextWithShadow(b, statusText, Game1.smallFont, new Vector2(xPositionOnScreen + 48, inputSlotBounds.Bottom + 14), statusColor);

        // Uncraft button
        Color buttonTint = canUncraft ? Color.White : Color.Gray * 0.65f;
        Color buttonTextColor = canUncraft ? Game1.textColor : Color.Gray;
        DrawTextButton(b, uncraftButtonBounds, uncraftButtonText, buttonTint, buttonTextColor);

        // Outputs preview section
        if (inputItem == null)
        {
            Utility.drawTextWithShadow(b, wrappedEmptyHint, Game1.smallFont, new Vector2(xPositionOnScreen + 320, yPositionOnScreen + 138), Game1.textColor * 0.85f);
        }
        else if (previewSlots.Count == 0)
        {
            Utility.drawTextWithShadow(b, noRecipesText, Game1.smallFont, new Vector2(xPositionOnScreen + 320, yPositionOnScreen + 138), Color.DarkRed);
        }
        else
        {
            string label = selectedRecipe?.IsCookingRecipe == true ? cookingOutputsLabelText : outputsLabelText;
            Utility.drawTextWithShadow(b, label, Game1.smallFont, new Vector2(xPositionOnScreen + 320, yPositionOnScreen + 82), Game1.textColor);

            if (!string.IsNullOrWhiteSpace(selectedRecipe?.SourceName))
            {
                const float sourceScale = 0.8f;
                Vector2 sourceSize = Game1.smallFont.MeasureString(selectedRecipe.SourceName) * sourceScale;
                float sourceX = xPositionOnScreen + width - 44 - sourceSize.X;
                float sourceY = yPositionOnScreen + 50;
                Utility.drawTextWithShadow(b, selectedRecipe.SourceName, Game1.smallFont, new Vector2(sourceX, sourceY), Game1.textColor * 0.8f, sourceScale);
            }

            foreach ((Rectangle bounds, ResolvedOutputPreview output) in previewSlots)
            {
                b.Draw(Game1.menuTexture, bounds, new Rectangle(128, 128, 64, 64), Color.White);
                output.DisplayItem.drawInMenu(b, new Vector2(bounds.X, bounds.Y), 1f);
            }

            DrawOverflowSection(b);
        }

        // Multiple-recipe switcher
        if (matchingRecipes.Count > 1)
        {
            DrawTextButton(b, prevRecipeButtonBounds, "@", Color.White, Game1.textColor);
            DrawTextButton(b, nextRecipeButtonBounds, ">", Color.White, Game1.textColor);

            string recipeLabel = i18n.Get("menu.recipe-counter", new
            {
                current = selectedRecipeIndex + 1,
                total = matchingRecipes.Count
            });
            Vector2 labelSize = Game1.smallFont.MeasureString(recipeLabel);
            float centerX = prevRecipeButtonBounds.Right + (nextRecipeButtonBounds.Left - prevRecipeButtonBounds.Right - labelSize.X) / 2f;
            float centerY = prevRecipeButtonBounds.Y + (prevRecipeButtonBounds.Height - labelSize.Y) / 2f;
            Utility.drawTextWithShadow(b, recipeLabel, Game1.smallFont, new Vector2(centerX, centerY), Game1.textColor);
        }

        playerInventory.draw(b);
        base.draw(b);

        heldItem?.drawInMenu(b, new Vector2(Game1.getOldMouseX() + 8, Game1.getOldMouseY() + 8), 1f);

        if (hoveredItem != null && heldItem == null)
            drawToolTip(b, hoveredItem.getDescription(), hoveredItem.DisplayName, hoveredItem);

        drawMouse(b);
    }

    private void DrawOverflowSection(SpriteBatch b)
    {
        if (cachedOverflowLines.Count == 0)
            return;

        const float overflowScale = 0.75f;
        int lineHeight = Math.Max(14, (int)Math.Ceiling(Game1.smallFont.LineSpacing * overflowScale));
        int previewRows = Math.Max(1, (previewSlots.Count + 5) / 6);
        int overflowY = yPositionOnScreen + 116 + previewRows * 72 + 2;
        int bottomLimit = matchingRecipes.Count > 1
            ? prevRecipeButtonBounds.Top - 4
            : playerInventory.yPositionOnScreen - 28;

        int maxTotalLines = Math.Max(0, (bottomLimit - overflowY) / lineHeight);
        if (maxTotalLines < 2)
            return;

        Utility.drawTextWithShadow(
            b,
            overflowHeaderText,
            Game1.smallFont,
            new Vector2(xPositionOnScreen + 320, overflowY),
            Color.DarkRed,
            overflowScale
        );

        int currentY = overflowY + lineHeight;
        int maxItemLines = maxTotalLines - 1;
        for (int i = 0; i < cachedOverflowLines.Count && i < maxItemLines; i++)
        {
            string lineText = cachedOverflowLines[i];
            if (i == maxItemLines - 1 && cachedOverflowLines.Count > maxItemLines)
                lineText = i18n.Get("menu.overflow-more", new { count = cachedOverflowLines.Count - i });

            Utility.drawTextWithShadow(
                b,
                lineText,
                Game1.smallFont,
                new Vector2(xPositionOnScreen + 328, currentY),
                Color.DarkRed,
                overflowScale
            );
            currentY += lineHeight;
        }
    }

    private static void DrawTextButton(SpriteBatch b, Rectangle bounds, string text, Color boxTint, Color textColor)
    {
        drawTextureBox(b, Game1.menuTexture, new Rectangle(0, 256, 60, 60), bounds.X, bounds.Y, bounds.Width, bounds.Height, boxTint);
        Vector2 size = Game1.smallFont.MeasureString(text);
        Utility.drawTextWithShadow(
            b,
            text,
            Game1.smallFont,
            new Vector2(bounds.X + (bounds.Width - size.X) / 2f, bounds.Y + (bounds.Height - size.Y) / 2f),
            textColor
        );
    }
}