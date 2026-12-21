using System;
using System.Collections;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Bindings.ImGui;
using Dalamud.Configuration.Internal;
using Dalamud.Interface.ImGuiBackend;
using Dalamud.Interface.ImGuiBackend.Helpers.D3D11;
using Dalamud.Interface.ImGuiNotification.Internal;
using Dalamud.Interface.ImGuiSeStringRenderer;
using Dalamud.Interface.ImGuiSeStringRenderer.Internal;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Internal.Windows;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.Internal;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Textures.TextureWraps.Internal;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Internal.Types.Manifest;
using Dalamud.Storage.Assets;
using Dalamud.Utility;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [Theory]
    [InlineData(0, 0, false, true, false)]
    [InlineData(1, 2, true, false, true)]
    [InlineData(16, 16, true, true, false)]
    [InlineData(1, 2, false, true, true)]
    public void OffscreenDrawRestoresGameBindingsBeforeMainDrawAndNativePresent(
        int viewportCount, int scissorCount, bool withUav, bool useRanges, bool skipMain)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var offscreen = new OffscreenFixture(target.Backend);
            using var route = new GameRouteFixture(target);
            using var pipeline = target.BindPipelineState(viewportCount, scissorCount);
            pipeline.BindOutputs(bindTarget: true, bindUav: withUav);
            using var constants = new OffscreenConstants(offscreen, useRanges);
            var draws = 0;
            var builds = 0;
            Exception? buildError = null;
            DrawCallback onDraw = (_, _) => draws++;

            void AssertRestored()
            {
                pipeline.AssertRestored(withUav);
                constants.AssertRestored();
            }

            // The game detour logs UI exceptions and still calls the original. Preserve assertion details.
            target.Backend.BuildUi += () => buildError = Record.Exception(() =>
            {
                var viewport = ImGui.GetMainViewport();
                var list = ImGui.GetForegroundDrawList(viewport);
                offscreen.Texture.Draw(list, viewport.Pos, Vector2.One);
                AssertRestored();
                offscreen.AssertPixels();
                AddCallback(NativeAddress(list), Marshal.GetFunctionPointerForDelegate(onDraw), 1);
                builds++;
            });
            var before = route.Manager.RunBeforeImGuiRender(() =>
            {
                Assert.Equal(1, builds);
                AssertRestored();
                if (skipMain)
                    Assert.Equal(1, route.Resize());
            });
            route.BeforeNative += AssertRestored;
            route.Present();
            GC.KeepAlive(onDraw);
            Assert.Null(buildError);
            Assert.True(before.IsCompletedSuccessfully, before.Exception?.ToString());
            Assert.Equal(skipMain ? 0 : 1, draws);
            Assert.Equal(1, route.NativeCalls);
        });
    }

    [Fact]
    public void TextureManagerWaitsForOffscreenRendererBeforeFirstSeStringTexture()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            using var offscreen = new OffscreenFixture(fixture);
            fixture.Backend.Step();
            using var pending = new SceneService<DrawListTextureWrap.Renderer>();
            Assert.Contains(typeof(DrawListTextureWrap.Renderer), Service<TextureManager>.GetDependencyServices(false));
            Assert.False(Service<DrawListTextureWrap.Renderer>.GetAsync().IsCompleted);

            // Stand in for the game's color sheet and asset cache. A replacement entity draws a known
            // image without consulting the game's icon atlas, through the real one-shot SeString path.
            var strings = (SeStringRenderer)RuntimeHelpers.GetUninitializedObject(typeof(SeStringRenderer));
            SetField(strings, "colorStackSetMainThread", new SeStringColorStackSet(new uint[1, 9]));
            SetField(strings, "fragmentsMainThread", new List<TextFragment>());
            SetField(offscreen.Textures, "seStringRenderer", strings);
            PointerWriter(typeof(TextureManager), "device")(offscreen.Textures, offscreen.Device);
            var assets = (DalamudAssetManager)RuntimeHelpers.GetUninitializedObject(typeof(DalamudAssetManager));
            var slots = new Task<IDalamudTextureWrap>?[(int)DalamudAsset.Empty4X4 + 1];
            slots[(int)DalamudAsset.Empty4X4] = Task.FromResult(offscreen.Image);
            SetField(assets, "textureWraps", slots);
            using var cache = new SceneService<DalamudAssetManager>(assets);
            ImGui.GetIO().FontDefault = ImGui.GetFont();
            var args = new SeStringDrawParams
            {
                Font = ImGui.GetFont(),
                FontSize = 16,
                ScreenOffset = Vector2.Zero,
                GetEntity = (scoped in SeStringDrawState _, int _) => new(1, new Vector2(16), DrawImage),
            };

            Service<DrawListTextureWrap.Renderer>.Provide(offscreen.Renderer);
            using var texture = offscreen.Textures.CreateTextureFromSeString("X"u8, args);
            Assert.Equal(new Vector2(16), texture.Size);
            Assert.Equal(0x800000ffu, offscreen.ReadPixel(8, 8, texture));

            void DrawImage(scoped in SeStringDrawState state, int index, Vector2 offset) =>
                state.Draw(offscreen.Image.Handle, offset, new Vector2(16), Vector2.Zero, Vector2.One);
        });
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void NotificationFallbacksDrawOnlyReadyIconsInPriorityOrder(bool iconAvailable, bool logoAvailable)
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            using var cache = new AssetFixture();
            using var assets = new SceneService<DalamudAssetManager>(cache.Manager);
            using var notifications = new SceneService<NotificationManager>(
                (NotificationManager)RuntimeHelpers.GetUninitializedObject(typeof(NotificationManager)));

            // A pending plugin image keeps the real fallback path independent of downloads.
            var plugin = (LocalPlugin)RuntimeHelpers.GetUninitializedObject(typeof(LocalPlugin));
            SetField(plugin, "manifest", new LocalPluginManifest());
            var images = (PluginImageCache)RuntimeHelpers.GetUninitializedObject(typeof(PluginImageCache));
            var mapType = typeof(PluginImageCache).GetField("pluginIconMap", PrivateInstance)!.FieldType;
            var map = (IDictionary)Activator.CreateInstance(mapType)!;
            map[plugin.EffectiveWorkingPluginId.ToString()] = null;
            SetField(images, "pluginIconMap", map);
            using var imageCache = new SceneService<PluginImageCache>(images);
            var notification = new ActiveNotification(new(), plugin);
            var drawIcon = typeof(ActiveNotification).GetMethod("DrawIcon", PrivateInstance)!
                .CreateDelegate<Action<Vector2, Vector2>>(notification);
            var widths = new List<float>();
            fixture.Backend.BuildUi += () =>
            {
                ImGui.SetNextWindowViewport(ImGui.GetMainViewport().ID);
                ImGui.SetNextWindowSize(new Vector2(100, 80));
                ImGui.Begin("Notification icons", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoSavedSettings);
                ImGui.Dummy(Vector2.One);
                drawIcon(new Vector2(8), new Vector2(32));
                widths.Add(ImGui.GetItemRectSize().X);
                ImGui.End();
            };

            var icon = new TaskCompletionSource<IDalamudTextureWrap>();
            var logo = new TaskCompletionSource<IDalamudTextureWrap>();
            cache.Wraps[(int)DalamudAsset.DefaultIcon] = icon.Task;
            cache.Wraps[(int)DalamudAsset.LogoSmall] = logo.Task;
            using var timeout = new CancellationTokenSource(Limit);
            using var unblock = timeout.Token.Register(() =>
            {
                icon.TrySetCanceled();
                logo.TrySetCanceled();
            });
            try
            {
                fixture.Backend.Step();
                fixture.Backend.Step();
                if (logoAvailable)
                    logo.SetResult(new LoadedTextureWrap(8));
                else
                    logo.SetException(new FormatException());
                fixture.Backend.Step();
                if (iconAvailable)
                    icon.SetResult(new LoadedTextureWrap(16));
                else
                    icon.SetException(new FormatException());
                fixture.Backend.Step();
                fixture.Backend.Step();
                Assert.False(timeout.IsCancellationRequested);
            }
            finally
            {
                timeout.Cancel();
            }

            // With no image the one-pixel dummy stays the last item.
            var fallback = logoAvailable ? 8f : 1f;
            var preferred = iconAvailable ? 16f : fallback;
            Assert.Equal([1f, 1f, fallback, preferred, preferred], widths);
            Assert.Same(icon.Task, cache.Wraps[(int)DalamudAsset.DefaultIcon]);
            Assert.Same(logo.Task, cache.Wraps[(int)DalamudAsset.LogoSmall]);
        });
    }

    [Fact]
    public void OffscreenDrawRequiresAReadyRendererOnTheOwningContext()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            using var offscreen = new OffscreenFixture(fixture);
            fixture.Backend.Step();
            using var pipeline = fixture.BindPipelineState(1, 2);

            using (new SceneService<DrawListTextureWrap.Renderer>())
            {
                // Unblock a regression that waits for the renderer so the owner can still unwind.
                using var timeout = new CancellationTokenSource(Limit);
                using var unblock = timeout.Token.Register(() => Service<DrawListTextureWrap.Renderer>.Provide(offscreen.Renderer));
                offscreen.Texture.Draw(default(ImDrawDataPtr));
                Assert.Equal(0x8000ff00u, offscreen.ReadPixel(20, 20));
                offscreen.Draw();
                Assert.False(timeout.IsCancellationRequested);
                Assert.Equal(0x8000ff00u, offscreen.ReadPixel(20, 20));
                pipeline.AssertRestored();
            }

            // A deferred context belongs to the same device but cannot share the immediate context's backup.
            var write = PointerWriter(typeof(DrawListTextureWrap.Renderer), "deviceContext");
            var original = ReadComPointer(offscreen.Renderer, "deviceContext");
            Marshal.ThrowExceptionForHR(ComMethod<CreateDeferredContext>(offscreen.Device, 27)(offscreen.Device, 0, out var deferred));
            try
            {
                write(offscreen.Renderer, deferred);
                Assert.Throws<InvalidOperationException>(offscreen.Draw);
                Assert.Equal(0x8000ff00u, offscreen.ReadPixel(20, 20));
                pipeline.AssertRestored();
            }
            finally
            {
                write(offscreen.Renderer, original);
                Marshal.Release(deferred);
            }

            offscreen.Draw();
            pipeline.AssertRestored();
            offscreen.AssertPixels();
        });
    }

    [Fact]
    public void StandaloneOffscreenDrawAndWindowPrintExposeStraightAlphaAndClearOldPixels()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            using var offscreen = new OffscreenFixture(fixture);
            fixture.Backend.Step();
            using var pipeline = fixture.BindPipelineState(1, 2);

            offscreen.Draw();
            pipeline.AssertRestored();
            offscreen.AssertPixels();
            offscreen.Texture.ClearColor = new Vector4(0.25f, 0.5f, 0.75f, 0.25f);
            offscreen.Texture.Draw(default(ImDrawData));
            pipeline.AssertRestored();
            Assert.Equal(0x40bf8040u, offscreen.ReadPixel(20, 20));
            Assert.Equal(0x40bf8040u, offscreen.ReadPixel(45, 45));
            Assert.False(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);

            // Print a known image. A hidden secondary window's background can itself be transparent.
            offscreen.Texture.ClearColor = Vector4.Zero;
            fixture.Backend.BuildUi += () =>
            {
                offscreen.PrintWindow();
                pipeline.AssertRestored();
            };
            fixture.Backend.Step();
            Assert.Equal(new Vector2(120, 80), offscreen.Texture.Size);
            Assert.Equal(0x800000ffu, offscreen.ReadPixel(20, 20));
            Assert.Equal(0u, offscreen.ReadPixel(60, 60));
            pipeline.AssertRestored();
        });
    }

    [Theory]
    [InlineData(true, DXGI.DXGI_ERROR_DEVICE_REMOVED)]
    [InlineData(false, DXGI.DXGI_ERROR_INVALID_CALL)]
    [InlineData(false, E.E_FAIL)]
    public void CaughtOffscreenFailureStopsOnlyConfirmedLoss(bool duringBuild, int reason)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var offscreen = new OffscreenFixture(target.Backend);
            using var route = new GameRouteFixture(target);
            using var device = new BackendConstructionTests.NativeComObject(40);
            using var pipeline = target.BindPipelineState();
            device.SetCallback(39, new GetDeviceRemovedReasonCallback(_ => reason));
            var setBackend = PointerWriter(target.Backend.GetType(), "device");
            var setRenderer = PointerWriter(offscreen.Renderer.GetType(), "device");
            var setGraphics = PointerWriter(offscreen.Graphics.GetType(), "device");
            Exception? error = null;
            var calls = 0;
            DrawCallback callback = (_, _) =>
            {
                if (++calls == 1 && !duringBuild)
                    Draw();
            };
            target.Backend.BuildUi += () =>
            {
                if (duringBuild)
                    Draw();
                var list = NativeAddress(ImGui.GetForegroundDrawList(ImGui.GetMainViewport()));
                AddCallback(list, Marshal.GetFunctionPointerForDelegate(callback), 1);
                AddCallback(list, Marshal.GetFunctionPointerForDelegate(callback), 2);
            };
            var after = route.Manager.RunAfterImGuiRender(() => target.Backend.IsDeviceLost);
            route.Present();
            GC.KeepAlive(callback);
            Assert.Equal(reason, error?.HResult);
            var lost = reason != E.E_FAIL;
            Assert.Equal(lost, target.Backend.IsDeviceLost);
            Assert.Equal(lost ? duringBuild ? 0 : 1 : 2, calls);
            Assert.True(after.IsCompletedSuccessfully);
            Assert.Equal(lost, after.Result);
            Assert.Equal(1, route.NativeCalls);
            pipeline.AssertRestored();

            void Draw()
            {
                // The plugin catches the offscreen check's exception before returning to Dalamud.
                setBackend(target.Backend, device.Address);
                setRenderer(offscreen.Renderer, device.Address);
                setGraphics(offscreen.Graphics, device.Address);
                try
                {
                    error = Record.Exception(duringBuild ? () => offscreen.Texture.Draw(default(ImDrawData)) : offscreen.Draw);
                }
                finally
                {
                    setGraphics(offscreen.Graphics, target.Device);
                    setRenderer(offscreen.Renderer, target.Device);
                    setBackend(target.Backend, target.Device);
                }
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetainedOffscreenTextureRejectsDrawClearAndResizeAfterSuspension(bool moved)
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            using var offscreen = new OffscreenFixture(fixture);
            fixture.Backend.Step();
            offscreen.Draw();
            offscreen.AssertPixels();
            if (moved)
                SetField(fixture.Backend, "targetIncompatible", true);
            else
                fixture.Backend.ReportDeviceFailure(DXGI.DXGI_ERROR_DEVICE_REMOVED);

            Assert.Throws<InvalidOperationException>(offscreen.Draw);
            Assert.Throws<InvalidOperationException>(() => offscreen.Texture.Draw(default(ImDrawData)));
            Assert.Throws<InvalidOperationException>(() => offscreen.Texture.Size = new Vector2(128, 128));
            offscreen.AssertPixels();
            Assert.False(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
        });
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateDeferredContext(nint device, uint flags, out nint context);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GetOffscreenResource(nint view, out nint resource);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void CopyTexel(nint context, nint destination, uint index, uint x, uint y, uint z, nint source, uint sourceIndex, in D3D11_BOX box);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int MapTexel(nint context, nint resource, uint index, D3D11_MAP type, uint flags, out D3D11_MAPPED_SUBRESOURCE mapped);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void UnmapTexel(nint context, nint resource, uint index);

    private static uint ReadRgbaPixel(nint device, nint context, nint texture, int x, int y) =>
        (uint)ReadRgbaPixels(device, context, texture, x, y, 1, 1)[0];

    private static int[] ReadRgbaPixels(nint device, nint context, nint texture, int x, int y, int width, int height)
    {
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
            SampleDesc = new(1, 0),
            Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
        };
        Marshal.ThrowExceptionForHR(ComMethod<PipelineState.CreateTextureCallback>(device, 5)(device, ref desc, 0, out var staging));
        try
        {
            var box = new D3D11_BOX { left = (uint)x, top = (uint)y, right = (uint)(x + width), bottom = (uint)(y + height), back = 1 };
            ComMethod<CopyTexel>(context, 46)(context, staging, 0, 0, 0, 0, texture, 0, box);
            Marshal.ThrowExceptionForHR(ComMethod<MapTexel>(context, 14)(context, staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, out var mapped));
            try
            {
                var pixels = new int[width * height];
                var data = Unsafe.As<D3D11_MAPPED_SUBRESOURCE, nint>(ref mapped);
                for (var row = 0; row < height; row++)
                    Marshal.Copy(data + (row * (int)mapped.RowPitch), pixels, row * width, width);
                return pixels;
            }
            finally
            {
                ComMethod<UnmapTexel>(context, 15)(context, staging, 0);
            }
        }
        finally
        {
            Marshal.Release(staging);
        }
    }

    private sealed class OffscreenFixture : IDisposable
    {
        private readonly Dx11Win32Backend backend;
        private readonly IDalamudTextureWrap image;
        private readonly SceneService<DrawListTextureWrap.Renderer> service;

        public OffscreenFixture(BackendFixture fixture)
            : this(fixture.Backend)
        {
        }

        public OffscreenFixture(Dx11Win32Backend backend)
        {
            this.backend = backend;
            this.Device = ReadComPointer(backend.Renderer, "device");
            this.Context = ReadComPointer(backend.Renderer, "context");
            this.image = backend.Renderer.CreateTexture2D([255, 0, 0, 128], RawImageSpecification.Rgba32(1, 1), false, false, false);
            var scene = (InterfaceManager)RuntimeHelpers.GetUninitializedObject(typeof(InterfaceManager));
            GC.SuppressFinalize(scene);
            SetField(scene, "backend", backend);
            var manager = this.Textures = (TextureManager)RuntimeHelpers.GetUninitializedObject(typeof(TextureManager));
            GC.SuppressFinalize(manager);
            SetField(manager, "interfaceManager", scene);
            SetField(manager, "dalamudConfiguration", new DalamudConfiguration { UseTexturePluginTracking = false });
            var device = this.Device;
            Marshal.AddRef(device);
            this.Texture = new DrawListTextureWrap(Unsafe.As<nint, ComPtr<ID3D11Device>>(ref device), manager, this.image, null, "offscreen")
            {
                Size = new Vector2(160, 100),
                ClearColor = new Vector4(0, 1, 0, 0.5f),
            };
            this.Graphics = (D3D11GraphicsContext)typeof(DrawListTextureWrap).GetField("graphics", PrivateInstance)!.GetValue(this.Texture)!;
            this.Renderer = new DrawListTextureWrap.Renderer(this.Device);
            this.service = new(this.Renderer);
            backend.BuildUi += this.AddImage;
        }

        public DrawListTextureWrap Texture { get; }

        public TextureManager Textures { get; }

        public IDalamudTextureWrap Image => this.image;

        public DrawListTextureWrap.Renderer Renderer { get; }

        public D3D11GraphicsContext Graphics { get; }

        public nint Device { get; }

        public nint Context { get; }

        public void Draw() => this.Texture.Draw(ImGui.GetDrawData());

        public void PrintWindow()
        {
            var viewport = ImGui.GetMainViewport();
            ImGui.SetNextWindowViewport(viewport.ID);
            ImGui.SetNextWindowPos(viewport.Pos + new Vector2(4), ImGuiCond.Always);
            ImGui.SetNextWindowSize(new Vector2(120, 80), ImGuiCond.Always);
            ImGui.Begin("Offscreen print", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoSavedSettings);
            var origin = ImGui.GetWindowPos();
            ImGui.GetWindowDrawList().AddImage(this.image.Handle, origin + new Vector2(10), origin + new Vector2(40));
            ImGui.End();
            this.Texture.ResizeAndDrawWindow("Offscreen print".AsSpan(), Vector2.One);
        }

        public void AssertPixels()
        {
            // Half-transparent red over half-transparent green has 3/4 alpha and a 2:1 straight RGB mix.
            Assert.Equal(0xc00055aau, this.ReadPixel(20, 20));
            Assert.Equal(0x8000ff00u, this.ReadPixel(45, 45));
        }

        public uint ReadPixel(int x, int y, IDalamudTextureWrap? output = null)
        {
            // Read the resource the plugin can sample, independently of the wrap's private targets.
            var view = (nint)(output ?? this.Texture).Handle.Handle;
            ComMethod<GetOffscreenResource>(view, 7)(view, out var texture);
            try
            {
                return ReadRgbaPixel(this.Device, this.Context, texture, x, y);
            }
            finally
            {
                Marshal.Release(texture);
            }
        }

        public void Dispose()
        {
            this.backend.BuildUi -= this.AddImage;
            this.service.Dispose();
            this.Renderer.DisposeServiceAsync().GetAwaiter().GetResult();
            this.Texture.RealDispose();
            ((IDeferredDisposable)this.image).RealDispose();
        }

        private void AddImage()
        {
            var viewport = ImGui.GetMainViewport();
            ImGui.GetForegroundDrawList(viewport).AddImage(this.image.Handle, viewport.Pos + new Vector2(10), viewport.Pos + new Vector2(40));
        }
    }

    private sealed class OffscreenConstants : IDisposable
    {
        private static readonly int[] Setters = [7, 62, 66, 22, 16, 71];
        private readonly OffscreenFixture offscreen;
        private readonly bool useRanges;
        private readonly nint ranges;
        private readonly nint buffer;

        public OffscreenConstants(OffscreenFixture offscreen, bool useRanges)
        {
            this.offscreen = offscreen;
            this.useRanges = useRanges;
            this.ranges = ReadComPointer(offscreen.Graphics, "rangeContext");
            Assert.NotEqual(nint.Zero, this.ranges);
            var desc = new D3D11_BUFFER_DESC { ByteWidth = 4096, BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER };
            Marshal.ThrowExceptionForHR(ComMethod<CreateConstantBuffer>(offscreen.Device, 3)(offscreen.Device, ref desc, 0, out this.buffer));
            for (var i = 0; i < Setters.Length; i++)
            {
                if (useRanges)
                    ComMethod<SetConstantBufferRange>(this.ranges, 119 + i)(this.ranges, 0, 1, this.buffer, (uint)(i + 1) * 16, (uint)(6 - i) * 16);
                else
                    ComMethod<SetConstantBuffer>(offscreen.Context, Setters[i])(offscreen.Context, 0, 1, this.buffer);
            }

            this.AssertRestored();
            if (!useRanges)
                PointerWriter(typeof(D3D11GraphicsContext), "rangeContext")(offscreen.Graphics, 0);
        }

        public void AssertRestored()
        {
            for (var i = 0; i < Setters.Length; i++)
            {
                ComMethod<GetConstantBufferRange>(this.ranges, 125 + i)(this.ranges, 0, 1, out var bound, out var first, out var length);
                if (bound != 0)
                    Marshal.Release(bound);
                Assert.Equal(this.buffer, bound);
                Assert.Equal(this.useRanges ? (uint)(i + 1) * 16 : 0u, first);
                if (this.useRanges)
                    Assert.Equal((uint)(6 - i) * 16, length);
                else
                    Assert.True(length >= 256);
            }
        }

        public void Dispose()
        {
            if (!this.useRanges)
                PointerWriter(typeof(D3D11GraphicsContext), "rangeContext")(this.offscreen.Graphics, this.ranges);
            foreach (var setter in Setters)
                ComMethod<SetConstantBuffer>(this.offscreen.Context, setter)(this.offscreen.Context, 0, 1, 0);
            Marshal.Release(this.buffer);
        }
    }
}
