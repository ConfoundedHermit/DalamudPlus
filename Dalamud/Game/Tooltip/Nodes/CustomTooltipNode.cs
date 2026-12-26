using System.Collections.Generic;
using System.Numerics;

using Dalamud.Game.Tooltip.Entries;
using Dalamud.Game.Tooltip.Enums;
using Dalamud.NativeUi.BaseTypes.Node;
using Dalamud.NativeUi.Classes;
using Dalamud.NativeUi.Enums;
using Dalamud.NativeUi.Nodes;
using Dalamud.NativeUi.Nodes.Layout;

using FFXIVClientStructs.FFXIV.Component.GUI;

using Lumina.Text.ReadOnly;

using ClientStructs = FFXIVClientStructs.FFXIV.Component.GUI;

namespace Dalamud.Game.Tooltip.Nodes;

/// <summary>
/// Custom node representing a plugins added tooltip information.
/// </summary>
internal class CustomTooltipNode : ResNode
{
    private const float TooltipInnerMaxWidth = 342.0f;
    private const float SourceLabelHeight = 20.0f;

    private readonly WindowBackgroundTextureNode backgroundTextureNode;
    private readonly TextNode pluginSourceNode;
    private readonly VerticalListNode contentsNode;

    /// <summary>
    /// Initializes a new instance of the <see cref="CustomTooltipNode"/> class.
    /// </summary>
    public CustomTooltipNode()
    {
        this.backgroundTextureNode = new WindowBackgroundTextureNode(false, "ui/uld/WindowF_Bg")
        {
            PartsRenderType = 3,
            NodeFlags = NodeFlags.AnchorTop | NodeFlags.AnchorLeft |
                        NodeFlags.Visible | NodeFlags.Enabled | NodeFlags.Fill | NodeFlags.EmitsEvents,
        };
        this.backgroundTextureNode.AttachNode(this);

        this.contentsNode = new VerticalListNode
        {
            Alignment = VerticalListAlignment.None,
            Width = TooltipInnerMaxWidth,
            Position = new Vector2(16.0f, 9.0f),
            FirstItemSpacing = SourceLabelHeight,
            FitContents = true,
            ClipListContents = true,
        };
        this.contentsNode.AttachNode(this);

        this.pluginSourceNode = new TextNode
        {
            Size = new Vector2(TooltipInnerMaxWidth, SourceLabelHeight),
            Position = new Vector2(16.0f, 9.0f),
            AlignmentType = ClientStructs.AlignmentType.Right,
            FontSize = 10,
            String = "SourcePluginNotSet",
            TextColor = NativeThemeColorHelper.GetColor(3),
        };
        this.pluginSourceNode.AttachNode(this);
    }

    /// <summary>
    /// Gets or sets the string used to display the plugin source.
    /// </summary>
    public ReadOnlySeString SourcePluginName
    {
        get => this.pluginSourceNode.String;
        set => this.pluginSourceNode.String = value;
    }

    /// <inheritdoc/>
    protected override bool BatchObjectListUpdates => true;

    /// <summary>
    /// Adds the tooltip entries and sizes the panel to the completed layout.
    /// </summary>
    /// <param name="entries">Tooltip entries in display order.</param>
    public void AddEntries(IEnumerable<TooltipEntry> entries)
    {
        this.contentsNode.AddNode(CreateEntryNodes(entries));
        this.Size = new Vector2(TooltipInnerMaxWidth + 34.0f, this.contentsNode.Height + 18.0f);
    }

    /// <summary>Gets the horizontal offset for an image within the tooltip.</summary>
    /// <param name="alignment">The requested alignment.</param>
    /// <param name="width">The displayed image width.</param>
    /// <returns>The image's left edge in the content area.</returns>
    internal static float GetImageOffset(ImageAlignment alignment, float width)
        => alignment switch
        {
            ImageAlignment.Right => TooltipInnerMaxWidth - width,
            ImageAlignment.Centered => (TooltipInnerMaxWidth - width) / 2.0f,
            _ => 0.0f,
        };

    /// <inheritdoc/>
    protected override void OnSizeChanged()
    {
        base.OnSizeChanged();
        this.backgroundTextureNode.Size = this.Size;
    }

    private static IEnumerable<NodeBase> CreateEntryNodes(IEnumerable<TooltipEntry> entries)
    {
        // Let the list take ownership of each node before creating the next one.
        foreach (var entry in entries)
        {
            switch (entry)
            {
                case StringTooltipEntry { String: var text, Options: { } textOptions }:
                    var newTextNode = new TextNode
                    {
                        Width = TooltipInnerMaxWidth,
                        TextColor = textOptions.TextColor,
                        TextOutlineColor = textOptions.TextOutlineColor,
                        AlignmentType = (ClientStructs.AlignmentType)textOptions.TextAlignment,
                        FontType = (ClientStructs.FontType)textOptions.FontType,
                        TextFlags = (ClientStructs.TextFlags)textOptions.TextFlags,
                        FontSize = textOptions.TextSize,
                        LineSpacing = textOptions.LineSpacing,
                        CharSpacing = textOptions.CharacterSpacing,
                        String = text,
                    };

                    newTextNode.Height = newTextNode.GetTextDrawSize().Y;
                    yield return newTextNode;
                    break;

                case ImageTooltipEntry { ImagePath: var path, Options: { } imageOptions, Size: var size }:
                    yield return new ImGuiImageNode
                    {
                        Size = size,
                        X = GetImageOffset(imageOptions.Alignment, size.X),
                        FitTexture = true,
                        Color = imageOptions.Color,
                        TexturePath = path,
                    };
                    break;

                case IconTooltipEntry { IconId: var iconId, Options: { } iconOptions, Size: var size }:
                    yield return new IconImageNode
                    {
                        IconId = iconId,
                        FitTexture = true,
                        Size = size,
                        X = GetImageOffset(iconOptions.Alignment, size.X),
                        Color = iconOptions.Color,
                    };
                    break;

                case TextureTooltipEntry { Texture: { } texture, Options: { } textureOptions, Size: var size } pending:
                    var newTextureNode = new ImGuiImageNode
                    {
                        Size = size,
                        X = GetImageOffset(textureOptions.Alignment, size.X),
                        FitTexture = true,
                        Color = textureOptions.Color,
                    };

                    try
                    {
                        newTextureNode.LoadTexture(texture);
                        pending.Texture = null;
                        yield return newTextureNode;
                        newTextureNode = null;
                    }
                    finally
                    {
                        // An exception during load or attachment leaves the node outside the list's ownership.
                        newTextureNode?.Dispose();
                    }

                    break;
            }
        }
    }
}
