using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;

using Dalamud.Bindings.ImGui;
using Dalamud.Game.Tooltip.Enums;
using Dalamud.Game.Tooltip.Nodes;
using Dalamud.Game.Tooltip.StyleOptions;
using Dalamud.Game.Tooltip.TooltipArgTypes;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Logging.Internal;
using Dalamud.NativeUi.BaseTypes.Node;
using Dalamud.NativeUi.Nodes;

using FFXIVClientStructs.FFXIV.Component.GUI;

using Xunit;

using EventHandlerInfo = Dalamud.NativeUi.Classes.EventHandlerInfo;

namespace Dalamud.Test.Game.Tooltip;

public class TooltipEntryTests
{
    [Fact]
    public void TextOptionsCanBePreparedBeforeTheFirstGameTick()
    {
        var options = new TextOptions();
        Assert.Equal(Vector4.One, options.TextColor);
        Assert.Equal(new Vector4(0, 0, 0, 1), options.TextOutlineColor);

        options.TextColor = Vector4.Zero;
        options.TextOutlineColor = new Vector4(0.5f);
        Assert.Equal(Vector4.Zero, options.TextColor);
        Assert.Equal(new Vector4(0.5f), options.TextOutlineColor);
    }

    [Theory]
    [InlineData(ImageAlignment.Left, 0)]
    [InlineData(ImageAlignment.Centered, 139)]
    [InlineData(ImageAlignment.Right, 278)]
    public void ImagesUseTheRequestedAlignment(ImageAlignment alignment, float expected)
        => Assert.Equal(expected, CustomTooltipNode.GetImageOffset(alignment, 64));

    [Fact]
    public void FailedCleanupStillReleasesLaterCopiesExactlyOnce()
    {
        var args = new ItemTooltipArgs { AddonPointer = default };
        var first = new Texture(fail: true);
        var second = new Texture();
        args.AddTexture(first, Vector2.One);
        args.AddTexture(second, Vector2.One);

        args.DisposePendingTextures();
        args.DisposePendingTextures();
        Assert.Equal(1, first.Copy!.Disposals);
        Assert.Equal(1, second.Copy!.Disposals);
        Assert.Equal(0, first.Disposals);
        Assert.Equal(0, second.Disposals);

        var late = new Texture();
        Assert.Throws<InvalidOperationException>(() => args.AddTexture(late, Vector2.One));
        Assert.Null(late.Copy);
    }

    [Fact]
    public void TransferredTextureFailureStillRunsImageNodeCleanup()
    {
        // Simulate the managed part of native destruction without allocating a game node.
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var node = (ImGuiImageNode)RuntimeHelpers.GetUninitializedObject(typeof(ImGuiImageNode));
        GC.SuppressFinalize(node);
        var handlers = new Dictionary<AtkEventType, EventHandlerInfo> { [AtkEventType.MouseOver] = new() };
        typeof(NodeBase).GetField("eventHandlers", flags)!.SetValue(node, handlers);
        typeof(NodeBase).GetField("<Log>k__BackingField", flags)!.SetValue(node, ModuleLog.Create<ImGuiImageNode>());
        var loaded = typeof(ImGuiImageNode).GetProperty("LoadedTexture", flags)!;
        var texture = new Texture(fail: true);
        loaded.SetValue(node, texture);
        var dispose = typeof(ImGuiImageNode).GetMethod("Dispose", flags, [typeof(bool)])!.CreateDelegate<Action<bool>>(node);

        dispose(true);
        Assert.Null(loaded.GetValue(node));
        Assert.Empty(handlers);
        dispose(true);
        Assert.Equal(1, texture.Disposals);
    }

    internal sealed class Texture(bool fail = false) : IDalamudTextureWrap
    {
        public ImTextureID Handle => default;

        public int Width => 1;

        public int Height => 1;

        public Texture? Copy { get; private set; }

        public int Disposals { get; private set; }

        public IDalamudTextureWrap CreateWrapSharingLowLevelResource() => this.Copy = new Texture(fail);

        public void Dispose()
        {
            this.Disposals++;
            if (fail)
                throw new InvalidOperationException();
        }
    }
}
