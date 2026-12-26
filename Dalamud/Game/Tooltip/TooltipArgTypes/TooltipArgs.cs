using System.Collections.Generic;
using System.Numerics;

using Dalamud.Game.Tooltip.Classes;
using Dalamud.Game.Tooltip.Entries;
using Dalamud.Game.Tooltip.Nodes;
using Dalamud.Game.Tooltip.StyleOptions;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Logging.Internal;

using Lumina.Text.ReadOnly;

namespace Dalamud.Game.Tooltip.TooltipArgTypes;

/// <summary>
/// Base class for ITooltip Tooltip Types.
/// </summary>
public abstract class TooltipArgs
{
    private static readonly ModuleLog Log = ModuleLog.Create<TooltipArgs>();

    private List<TooltipEntry>? tooltipEntries = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="TooltipArgs"/> class.
    /// </summary>
    internal TooltipArgs()
    {
    }

    /// <summary>
    /// Gets the type of these args.
    /// </summary>
    public abstract TooltipType Type { get; }

    /// <summary>
    /// Gets or sets the name of the plugin generating this entry.
    /// </summary>
    internal ReadOnlySeString SourcePluginName { get; set; } = string.Empty;

    /// <summary>
    /// Gets the entries while the callback is active.
    /// </summary>
    private List<TooltipEntry> TooltipEntries
        => this.tooltipEntries ?? throw new InvalidOperationException("The tooltip callback has finished.");

    /// <summary>
    /// Adds a line of text to the tooltip.
    /// </summary>
    /// <param name="text">Text to add.</param>
    /// <param name="options">Text styling options to use.</param>
    public void AddText(ReadOnlySeString text, TextOptions? options = null)
        => this.TooltipEntries.Add(new StringTooltipEntry
        {
            String = text,
            Options = options ?? new TextOptions(),
        });

    /// <summary>
    /// Adds an image to the tooltip.
    /// </summary>
    /// <param name="imagePath">
    /// Path to the image you want to show,
    /// if it's not rooted, will load from the game,
    /// if rooted will load from file system.
    /// </param>
    /// <remarks>
    /// When providing path don't include theme specifier 'img#/', nor '_hr1', these will be resolved automatically.
    /// </remarks>
    /// <remarks>
    /// When providing image size, maximum width is 342px. The loaded texture will be fitted to the image node.
    /// </remarks>
    /// <param name="imageSize">Sets the image size used to display.</param>
    /// <param name="options">Image styling options to use.</param>
    public void AddImage(string imagePath, Vector2 imageSize, ImageOptions? options = null)
        => this.TooltipEntries.Add(new ImageTooltipEntry
        {
            ImagePath = imagePath,
            Options = options ?? new ImageOptions(),
            Size = imageSize,
        });

    /// <summary>
    /// Adds a texture to the tooltip.
    /// </summary>
    /// <param name="texture">
    /// An already loaded texture to show as part of the tooltip.
    /// This texture will be copied internally.
    /// </param>
    /// <remarks>
    /// When providing texture size, maximum width is 342px. The loaded texture will be fitted to the texture node.
    /// </remarks>
    /// <param name="textureSize">Sets the texture size used to display.</param>
    /// <param name="options">Texture styling options to use.</param>
    public void AddTexture(IDalamudTextureWrap texture, Vector2 textureSize, ImageOptions? options = null)
        => this.TooltipEntries.Add(new TextureTooltipEntry
        {
            Texture = texture.CreateWrapSharingLowLevelResource(),
            Options = options ?? new ImageOptions(),
            Size = textureSize,
        });

    /// <summary>
    /// Adds an image to the tooltip.
    /// </summary>
    /// <param name="iconId">IconId to show.</param>
    /// <remarks>
    /// When providing image size, maximum width is 342px. The loaded texture will be fitted to the image node.
    /// </remarks>
    /// <param name="imageSize">Sets the image size used to display.</param>
    /// <param name="options">Image styling options to use.</param>
    public void AddIconImage(uint iconId, Vector2 imageSize, ImageOptions? options = null)
        => this.TooltipEntries.Add(new IconTooltipEntry
        {
            IconId = iconId,
            Options = options ?? new ImageOptions(),
            Size = imageSize,
        });

    /// <summary>
    /// Builds the actual tooltip node for this entry, with size computed and everything.
    /// </summary>
    /// <returns>Null if this args object doesn't want its own node. Otherwise, a constructed node.</returns>
    internal CustomTooltipNode? BuildTooltipNode()
    {
        if (this.TooltipEntries.Count is 0)
        {
            return null;
        }

        var tooltipNode = new CustomTooltipNode();

        try
        {
            tooltipNode.SourcePluginName = this.SourcePluginName;
            tooltipNode.AddEntries(this.TooltipEntries);
            this.tooltipEntries = null;
        }
        catch
        {
            tooltipNode.Dispose();
            throw;
        }

        return tooltipNode;
    }

    /// <summary>
    /// Releases copied textures that a failed callback or partial build left without a node.
    /// </summary>
    internal void DisposePendingTextures()
    {
        if (this.tooltipEntries is not { } entries)
            return;

        // Close admission before calling plugin-provided Dispose implementations.
        this.tooltipEntries = null;
        foreach (var entry in entries)
        {
            if (entry is not TextureTooltipEntry { Texture: { } texture })
                continue;

            try
            {
                texture.Dispose();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Could not dispose an unused tooltip texture.");
            }
        }
    }
}
