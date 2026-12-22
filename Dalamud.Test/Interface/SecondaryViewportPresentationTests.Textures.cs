using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Bindings.ImGui;
using Dalamud.Configuration.Internal;
using Dalamud.Game;
using Dalamud.Interface.ImGuiBackend;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.Internal;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Textures.TextureWraps.Internal;
using Dalamud.Plugin.Services;
using Dalamud.Utility;

using TerraFX.Interop.DirectX;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void TextureDeviceGate(nint self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void SetTextureShader(nint self, nint shader, nint instances, uint count);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GetTextureShader(nint self, out nint shader, nint instances, nint count);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void SetTextureBlend(nint self, nint state, in Vector4 factor, uint mask);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GetTextureBlend(nint self, out nint state, out Vector4 factor, out uint mask);

    [Fact]
    public void DirectTextureCopyRequiresOneMatchingRgba8ImageAndAnUnmodifiedView()
    {
        const DXGI_FORMAT rgba = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM;
        const DXGI_FORMAT srgb = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM_SRGB;
        var image = new D3D11_TEXTURE2D_DESC
        {
            Width = 7,
            Height = 3,
            MipLevels = 1,
            ArraySize = 1,
            Format = rgba,
            SampleDesc = new(1, 0),
        };
        var view = new D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D,
            Format = rgba,
            Texture2D = new() { MipLevels = 1 },
        };
        var immutable = image with { Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE };
        var full = new TextureModificationArgs { Uv1 = Vector2.One, NewWidth = 7, NewHeight = 3, Format = rgba };
        Assert.True(TextureManager.CanCopyTextureDirectly(default, image, view, image));
        Assert.True(TextureManager.CanCopyTextureDirectly(full, immutable, view, image));
        Assert.False(TextureManager.CanCopyTextureDirectly(default, image, view, immutable));
        Assert.False(TextureManager.CanCopyTextureDirectly(full with { Uv0 = new(0.1f, 0) }, image, view, image));
        Assert.False(TextureManager.CanCopyTextureDirectly(full with { Uv1 = new(1, 0.9f) }, image, view, image));
        Assert.False(TextureManager.CanCopyTextureDirectly(full with { NewWidth = 8 }, image, view, image));
        Assert.False(TextureManager.CanCopyTextureDirectly(full with { NewHeight = 2 }, image, view, image));
        Assert.False(TextureManager.CanCopyTextureDirectly(full with { MakeOpaque = true }, image, view, image));
        Assert.False(TextureManager.CanCopyTextureDirectly(full with { Format = srgb }, image, view, image));

        RejectSourceOrTarget(image with { Width = 6 });
        RejectSourceOrTarget(image with { Height = 4 });
        RejectSourceOrTarget(image with { MipLevels = 2 });
        RejectSourceOrTarget(image with { ArraySize = 2 });
        RejectSourceOrTarget(image with { SampleDesc = new(2, 0) });
        RejectSourceOrTarget(image with { SampleDesc = new(1, 1) });
        RejectSourceOrTarget(image with { Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_TYPELESS });
        RejectSourceOrTarget(image with { Format = srgb });

        var gamma = image with { Format = srgb };
        Assert.False(TextureManager.CanCopyTextureDirectly(default, gamma, view with { Format = srgb }, gamma));
        Assert.False(TextureManager.CanCopyTextureDirectly(default, image, view with { Format = srgb }, image));
        var arrayView = view with { ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2DARRAY };
        Assert.False(TextureManager.CanCopyTextureDirectly(default, image, arrayView, image));
        var mipView = view;
        mipView.Texture2D.MostDetailedMip = 1;
        Assert.False(TextureManager.CanCopyTextureDirectly(default, image, mipView, image));
        mipView.Texture2D.MostDetailedMip = 0;
        mipView.Texture2D.MipLevels = 2;
        Assert.False(TextureManager.CanCopyTextureDirectly(default, image, mipView, image));

        void RejectSourceOrTarget(D3D11_TEXTURE2D_DESC other)
        {
            Assert.False(TextureManager.CanCopyTextureDirectly(default, other, view, image));
            Assert.False(TextureManager.CanCopyTextureDirectly(default, image, view, other));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void TextureConversionPreservesStraightColorAndRestoresStateBeforeDeviceExit(bool queued, bool opaque)
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            backend.Step();
            var manager = (InterfaceManager)RuntimeHelpers.GetUninitializedObject(typeof(InterfaceManager));
            GC.SuppressFinalize(manager);
            var renderLock = new Lock();
            var requests = new ConcurrentQueue<Action>();
            SetField(manager, "backend", backend);
            SetField(manager, "renderDalamudLock", renderLock);
            SetField(manager, "runBeforeImGuiRender", requests);
            using var textures = new ViewportTextureFixture(ReadComPointer(backend.Renderer, "device"), manager);
            var source = textures.CreateSource();
            using var bindings = new TextureBindings(fixture, textures.Textures.SimpleDrawer);

            var left = Read(false);
            var right = Read(true);
            Assert.Equal(opaque ? 0xFF634221u : 0x80634221u, left);
            Assert.Equal(opaque ? 0xFF98BADCu : 0x0098BADCu, right);
            bindings.AssertRestored(2);

            uint Read(bool second)
            {
                var args = new TextureModificationArgs
                {
                    Uv0 = second ? new(0.5f, 0) : Vector2.Zero,
                    Uv1 = second ? Vector2.One : new(0.5f, 1),
                    MakeOpaque = opaque,
                };
                Task<(RawImageSpecification Specification, byte[] RawData)> read;
                if (queued)
                {
                    read = textures.Textures.GetRawImageAsync(source, args, leaveWrapOpen: true);
                    Assert.False(read.IsCompleted);
                    // Conversion and the subsequent staging read each dispatch to presentation.
                    for (var pass = 0; pass < 2; ++pass)
                    {
                        Assert.True(SpinWait.SpinUntil(() => !requests.IsEmpty || read.IsCompleted, Limit));
                        if (read.IsCompleted)
                            break;
                        Assert.Single(requests);
                        Assert.True(requests.TryDequeue(out var execute));
                        using (renderLock.EnterScope())
                            execute();
                    }

                    DrainReadbackPolls(manager, renderLock, read);
                }
                else
                {
                    using var scope = renderLock.EnterScope();
                    read = textures.Textures.GetRawImageAsync(source, args, leaveWrapOpen: true);
                    Assert.True(read.IsCompleted);
                }

                var result = read.WaitAsync(Limit).GetAwaiter().GetResult();
                Assert.Empty(requests);
                Assert.Equal(1, result.Specification.Width);
                return BitConverter.ToUInt32(result.RawData);
            }
        });
    }

    [Fact]
    public void FailedConversionAndAlphaRemovalRestoreBindingsAndAllowTheNextOperation()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            backend.Step();
            backend.Step();
            var viewport = ImGui.GetPlatformIO().Viewports[1].ID;
            var manager = (InterfaceManager)RuntimeHelpers.GetUninitializedObject(typeof(InterfaceManager));
            GC.SuppressFinalize(manager);
            var renderLock = new Lock();
            SetField(manager, "backend", backend);
            SetField(manager, "renderDalamudLock", renderLock);
            using var textures = new ViewportTextureFixture(ReadComPointer(backend.Renderer, "device"), manager);
            var source = textures.CreateSource();
            var drawer = textures.Textures.SimpleDrawer;
            var context = ReadComPointer(backend.Renderer, "context");
            ComMethod<RemoveTargets>(context, 33)(context, 0, 0, 0);
            var stripAlpha = drawer.GetType().GetMethod(nameof(TextureManager.SimpleDrawerImpl.StripAlpha))!;
            Assert.False((bool)stripAlpha.Invoke(drawer, [context])!);

            using var bindings = new TextureBindings(fixture, drawer);
            using var scope = renderLock.EnterScope();

            using (var otherDevice = new GameTargetFixture(createBackend: false))
            using (var otherTextures = new ViewportTextureFixture(otherDevice.Device, manager))
            {
                var other = otherTextures.CreateSource();
                var failed = textures.Textures.GetRawImageAsync(other, new() { MakeOpaque = true }, leaveWrapOpen: true);
                Assert.Throws<InvalidOperationException>(() => failed.GetAwaiter().GetResult());
                using var loader = new DynamicPriorityQueueLoader(1);
                SetField(textures.Textures, "dynamicPriorityTextureLoader", loader);
                var duplicate = textures.Textures.CreateFromExistingTextureAsync(other, leaveWrapOpen: true);
                var error = Assert.Throws<InvalidOperationException>(() => duplicate.WaitAsync(Limit, TestContext.Current.CancellationToken).GetAwaiter().GetResult());
                Assert.Contains("another D3D11 device", error.Message);
                bindings.AssertRestored(0);
            }

            // An immutable upload buffer rejects WRITE_DISCARD after the conversion has bound its target.
            var args = new TextureModificationArgs { Uv1 = new(0.5f, 1), MakeOpaque = true };
            var setUpload = PointerWriter(drawer.GetType(), "vertexBufferMutable");
            var upload = ReadComPointer(drawer, "vertexBufferMutable");
            try
            {
                setUpload(drawer, ReadComPointer(drawer, "vertexBufferFill"));
                Assert.Throws<InvalidOperationException>(() => ConvertPixel());
                bindings.AssertRestored(1);
            }
            finally
            {
                setUpload(drawer, upload);
            }

            var setWhite = PointerWriter(drawer.GetType(), "whiteTexture");
            var white = ReadComPointer(drawer, "whiteTexture");
            try
            {
                setWhite(drawer, 0);
                Assert.Equal(0xFF634221u, ConvertPixel());
                bindings.AssertRestored(2);
                Assert.Throws<InvalidOperationException>(() => textures.Copy(backend, viewport, keepTransparency: false));
                bindings.AssertRestored(3);
                textures.WithoutOpaqueShader(() =>
                {
                    var failure = Assert.Throws<InvalidOperationException>(() => ConvertPixel());
                    Assert.Equal("Could not make the converted texture opaque.", failure.Message);
                    bindings.AssertRestored(4);
                });
            }
            finally
            {
                setWhite(drawer, white);
            }

            Assert.Equal(0xFF634221u, ConvertPixel());
            var transparent = textures.Copy(backend, viewport, keepTransparency: true);
            var opaque = textures.Copy(backend, viewport, keepTransparency: false);
            Assert.Equal(textures.ReadPixel(transparent) | 0xFF000000u, textures.ReadPixel(opaque));
            bindings.AssertRestored(7);

            uint ConvertPixel() => BitConverter.ToUInt32(
                textures.Textures.GetRawImageAsync(source, args, leaveWrapOpen: true).GetAwaiter().GetResult().RawData);
        });
    }

    [Fact]
    public void OpaqueConversionHandoffChargesOnlyTheDrawsItNeeds()
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var textures = new ViewportTextureFixture(target.Device, route.Manager);
            using var loader = new DynamicPriorityQueueLoader(1);
            SetField(textures.Textures, "dynamicPriorityTextureLoader", loader);
            Check(3);
            textures.WithoutOpaqueShader(() => Check(2));

            void Check(int remainingOperations)
            {
                var conversion = textures.Textures.CreateFromExistingTextureAsync(textures.CreateSource(), new() { MakeOpaque = true });
                WaitForConversionHandoff(route.Manager, conversion);

                // Fill the rest of the four-job batch with single-operation probes.
                var ran = 0;
                for (var i = 0; i < 3; i++)
                    _ = EnqueueOptional(route.Manager, OptionalRenderQueue.Phase.Before, () => ++ran > 0);

                route.Present();
                using var result = conversion.WaitAsync(Limit).GetAwaiter().GetResult();
                Assert.Equal(remainingOperations, ran);
                if (ran < 3)
                    route.Present();
                Assert.Equal(3, ran);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TerminalGameDeviceRejectsQueuedAndNewTextureWork(bool moved)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var textures = new ViewportTextureFixture(target.Device, route.Manager);
            using var loader = new DynamicPriorityQueueLoader(1);
            SetField(textures.Textures, "dynamicPriorityTextureLoader", loader);
            var queue = new ConcurrentQueue<Action>();
            SetField(route.Manager, "runBeforeImGuiRender", queue);
            var source = textures.CreateSource();
            var duplicate = textures.Textures.CreateFromExistingTextureAsync(source, leaveWrapOpen: true);
            WaitForConversionHandoff(route.Manager, duplicate);
            Assert.Empty(queue);
            var conversion = Read(true);
            var readback = Read(false);
            Assert.False(conversion.IsCompleted || readback.IsCompleted);
            if (moved)
            {
                using var replacement = new GameTargetFixture(createBackend: false);
                target.ActiveTexture = replacement.Texture;
                using var resize = target.Backend.BeginResize();
                target.Backend.OnPreResize();
                Assert.False(target.TryUpdate());
                Assert.True(target.Backend.IsTargetIncompatible);
                target.ActiveTexture = target.Texture;
            }
            else
            {
                target.Backend.ReportDeviceFailure(DXGI.DXGI_ERROR_DEVICE_REMOVED);
            }

            route.Present();
            Assert.Equal(1, route.NativeCalls);
            AssertFailed(duplicate);
            AssertFailed(conversion);
            AssertFailed(readback);
            AssertFailed(Read(true));
            AssertFailed(Read(false));
            AssertFailed(textures.Textures.CreateFromImGuiViewportAsync(new() { AutoUpdate = true }, null));
            Assert.Throws<InvalidOperationException>(() => textures.CreateSource());
            Assert.Throws<InvalidOperationException>(() => textures.Textures.CreateEmpty(RawImageSpecification.Rgba32(1, 1), false, false));
            Assert.Throws<InvalidOperationException>(() => textures.Textures.CreateDrawListTexture());
            Assert.Throws<InvalidOperationException>(() => ((ITextureProvider)textures.Textures).ConvertToKernelTexture(source, leaveWrapOpen: true));
            Assert.Equal(moved, target.Backend.IsTargetIncompatible);
            Assert.Equal(!moved, target.Backend.IsDeviceLost);

            Task Read(bool opaque) => textures.Textures.GetRawImageAsync(
                source, new TextureModificationArgs { MakeOpaque = opaque }, leaveWrapOpen: true);

            void AssertFailed(Task task)
            {
                var error = Assert.Throws<InvalidOperationException>(() => task.WaitAsync(Limit).GetAwaiter().GetResult());
                Assert.Contains(moved ? "incompatible" : "lost", error.Message);
            }
        });
    }

    /// <summary>Checks the caller's bindings at native device exit, while the WARP lock is still held.</summary>
    private sealed class TextureBindings : IDisposable
    {
        private readonly BackendConstructionTests.NativeComObject gate = new(7);
        private readonly PipelineState pipeline;
        private readonly object graphics;
        private readonly Dx11Win32Backend backend;
        private readonly nint originalBackendGate;
        private readonly nint originalDrawerGate;
        private readonly nint context;
        private readonly nint ranges;
        private readonly nint vertex;
        private readonly nint pixel;
        private readonly nint blend;
        private readonly nint buffer;
        private readonly Vector4 factor = new(0.25f, 0.5f, 1, 0);
        private ExceptionDispatchInfo? failure;
        private int enters;
        private int leaves;

        public TextureBindings(BackendFixture fixture, TextureManager.SimpleDrawerImpl drawer)
        {
            this.pipeline = fixture.BindPipelineState(1, 2);
            this.backend = fixture.Backend;
            var renderer = this.backend.Renderer;
            var device = ReadComPointer(renderer, "device");
            this.context = ReadComPointer(renderer, "context");
            this.ranges = ReadComPointer(renderer, "constantBufferContext");
            // The regular ImGui shaders can be shared with the drawer. Use distinct shader objects.
            this.vertex = ReadComPointer(renderer, "blurFullscreenVertexShader");
            this.pixel = ReadComPointer(renderer, "kawaseDownsamplePixelShader");
            this.blend = ReadComPointer(renderer, "blendState");
            Assert.NotEqual(nint.Zero, this.ranges);
            Assert.NotEqual(ReadComPointer(drawer, "vertexShader"), this.vertex);
            Assert.NotEqual(ReadComPointer(drawer, "pixelShader"), this.pixel);
            ComMethod<SetTextureShader>(this.context, 11)(this.context, this.vertex, 0, 0);
            ComMethod<SetTextureShader>(this.context, 9)(this.context, this.pixel, 0, 0);
            ComMethod<SetTextureBlend>(this.context, 35)(this.context, this.blend, this.factor, 0xABCD);
            var desc = new D3D11_BUFFER_DESC { ByteWidth = 4096, BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER };
            Marshal.ThrowExceptionForHR(ComMethod<CreateConstantBuffer>(device, 3)(device, ref desc, 0, out this.buffer));
            for (var i = 0; i < 6; i++)
                ComMethod<SetConstantBufferRange>(this.ranges, 119 + i)(this.ranges, 0, 1, this.buffer, (uint)(i + 1) * 16, 32);

            this.graphics = drawer.GetType().GetField("graphics", PrivateInstance)!.GetValue(drawer)!;
            this.originalBackendGate = ReadComPointer(this.backend, "deviceMultithread");
            this.originalDrawerGate = ReadComPointer(this.graphics, "multithread");
            Assert.NotEqual(nint.Zero, this.originalDrawerGate);
            this.AssertRestored(0);
            this.gate.SetCallback(3, new TextureDeviceGate(_ =>
            {
                ComMethod<TextureDeviceGate>(this.originalDrawerGate, 3)(this.originalDrawerGate);
                this.enters++;
            }));
            this.gate.SetCallback(4, new TextureDeviceGate(_ =>
            {
                try
                {
                    this.AssertRestored(++this.leaves);
                }
                catch (Exception e)
                {
                    this.failure ??= ExceptionDispatchInfo.Capture(e);
                }
                finally
                {
                    ComMethod<TextureDeviceGate>(this.originalDrawerGate, 4)(this.originalDrawerGate);
                }
            }));
            PointerWriter(this.backend.GetType(), "deviceMultithread")(this.backend, this.gate.Address);
            PointerWriter(this.graphics.GetType(), "multithread")(this.graphics, this.gate.Address);
        }

        public void AssertRestored(int expected)
        {
            this.failure?.Throw();
            Assert.Equal(expected, this.enters);
            Assert.Equal(expected, this.leaves);
            this.pipeline.AssertRestored();
            ComMethod<GetTextureShader>(this.context, 76)(this.context, out var vs, 0, 0);
            ComMethod<GetTextureShader>(this.context, 74)(this.context, out var ps, 0, 0);
            ComMethod<GetTextureBlend>(this.context, 91)(this.context, out var state, out var blendFactor, out var mask);
            if (vs != 0)
                Marshal.Release(vs);
            if (ps != 0)
                Marshal.Release(ps);
            if (state != 0)
                Marshal.Release(state);
            Assert.Equal(this.vertex, vs);
            Assert.Equal(this.pixel, ps);
            Assert.Equal(this.blend, state);
            Assert.Equal(this.factor, blendFactor);
            Assert.Equal(0xABCDu, mask);
            for (var i = 0; i < 6; i++)
            {
                ComMethod<GetConstantBufferRange>(this.ranges, 125 + i)(this.ranges, 0, 1, out var bound, out var first, out var length);
                if (bound != 0)
                    Marshal.Release(bound);
                Assert.Equal((this.buffer, (uint)(i + 1) * 16, 32u), (bound, first, length));
            }
        }

        public void Dispose()
        {
            PointerWriter(this.graphics.GetType(), "multithread")(this.graphics, this.originalDrawerGate);
            PointerWriter(this.backend.GetType(), "deviceMultithread")(this.backend, this.originalBackendGate);
            this.gate.Dispose();
            this.pipeline.Dispose();
            Marshal.Release(this.buffer);
        }
    }

    /// <summary>Uses real drawer resources and the owner fixture's WARP device without starting the loader.</summary>
    private sealed class ViewportTextureFixture : IDisposable
    {
        private readonly SceneService<TextureManager> service;
        private readonly TextureManager.SimpleDrawerImpl drawer = new();
        private readonly List<IDeferredDisposable> resources = [];

        public ViewportTextureFixture(nint device, InterfaceManager manager)
        {
            this.Textures = (TextureManager)RuntimeHelpers.GetUninitializedObject(typeof(TextureManager));
            GC.SuppressFinalize(this.Textures);
            SetField(this.Textures, "disposeCts", new CancellationTokenSource());
            SetField(this.Textures, "interfaceManager", manager);
            SetField(this.Textures, "framework", RuntimeHelpers.GetUninitializedObject(typeof(Framework)));
            SetField(this.Textures, "<BlameTracker>k__BackingField", new TextureManager.TextureTracker());
            SetField(this.Textures, "dalamudConfiguration", new DalamudConfiguration { UseTexturePluginTracking = false });
            PointerWriter(typeof(TextureManager), "device")(this.Textures, device);
            SetField(this.Textures, "simpleDrawer", this.drawer);
            var type = typeof(TextureManager.SimpleDrawerImpl);
            var setup = new DynamicMethod("SetupTextureDrawer", typeof(void), [type, typeof(nint)], type, true);
            var il = setup.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, type.GetMethod("Setup")!);
            il.Emit(OpCodes.Ret);
            setup.CreateDelegate<Action<TextureManager.SimpleDrawerImpl, nint>>()(this.drawer, device);
            this.service = new(this.Textures);
        }

        public TextureManager Textures { get; }

        public void WithoutOpaqueShader(Action check)
        {
            var shader = ReadComPointer(this.drawer, "opaquePixelShader");
            Assert.NotEqual(0, shader);
            var setShader = PointerWriter(this.drawer.GetType(), "opaquePixelShader");
            try
            {
                setShader(this.drawer, 0);
                check();
            }
            finally
            {
                setShader(this.drawer, shader);
            }
        }

        public ViewportTextureWrap Copy(IImGuiBackend backend, uint id, bool keepTransparency)
        {
            var texture = new ViewportTextureWrap(new() { ViewportId = id, KeepTransparency = keepTransparency }, null, null, default);
            this.resources.Add(texture);
            var copy = typeof(ViewportTextureWrap).GetMethod("UpdateFromBackBuffer", PrivateInstance)!
                .CreateDelegate<Func<nint, IImGuiBackend, bool>>(texture);
            Assert.True(backend.TryReadViewportBackBuffer(id, buffer => Assert.True(copy(buffer, backend))));
            return texture;
        }

        public uint ReadPixel(IDalamudTextureWrap texture, int x = 0, int y = 0)
        {
            var read = this.Textures.GetRawImageAsync(texture, new TextureModificationArgs(), leaveWrapOpen: true);
            var (spec, bytes) = read.WaitAsync(Limit).GetAwaiter().GetResult();
            return BitConverter.ToUInt32(bytes, (y * spec.Pitch) + (x * sizeof(uint)));
        }

        public IDalamudTextureWrap CreateSource()
        {
            var texture = this.Textures.NoThrottleCreateFromRaw(
                RawImageSpecification.Rgba32(2, 1),
                [0x21, 0x42, 0x63, 0x80, 0xDC, 0xBA, 0x98, 0]);
            this.resources.Add((IDeferredDisposable)texture);
            return texture;
        }

        public void Dispose()
        {
            this.service.Dispose();
            foreach (var resource in this.resources)
            {
                resource.RealDispose();
                GC.SuppressFinalize(resource);
            }

            this.drawer.Dispose();
        }
    }
}
