using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

using Dalamud.Bindings.ImGui;
using Dalamud.Data;
using Dalamud.Game;
using Dalamud.Interface.ImGuiBackend.Renderers;
using Dalamud.Interface.ImGuiSeStringRenderer.Internal;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Textures.Internal;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;

using Xunit;

using NativeComObject = Dalamud.Test.Interface.BackendConstructionTests.NativeComObject;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [Fact]
    public void TextureManagerSetupFailureReleasesTheDeviceOnceAndClearsTheFinalizerReference()
    {
        WithUnpublishedScene((_, hooks, _, _) =>
        {
            using var data = new SceneService<DataManager>((DataManager)RuntimeHelpers.GetUninitializedObject(typeof(DataManager)));
            using var strings = new SceneService<SeStringRenderer>((SeStringRenderer)RuntimeHelpers.GetUninitializedObject(typeof(SeStringRenderer)));
            using var framework = new SceneService<Framework>((Framework)hooks.GetField("framework")!);
            using var lifecycle = new SceneService<GameLifecycle>(new());
            using var scene = new SceneService<InterfaceManager>(hooks.Manager);
            using var device = new NativeComObject(13);
            device.SetCallback(12, new CreateOffscreenShader((nint _, nint _, nuint _, nint _, out nint value) =>
            {
                value = 0;
                return unchecked((int)0x80004005);
            }));
            var backend = hooks.PrepareStepBackend();
            PointerWriter(backend.GetType(), "device")(backend, device.Address);

            // Retain the failed instance so the finalizer's field can be checked before the stub is freed.
            var manager = (TextureManager)RuntimeHelpers.GetUninitializedObject(typeof(TextureManager));
            GC.SuppressFinalize(manager);
            MethodBase constructor = Assert.Single(typeof(TextureManager).GetConstructors(PrivateInstance));
            var failure = Assert.Throws<TargetInvocationException>(() =>
                constructor.Invoke(manager, [new InterfaceManager.InterfaceManagerWithScene(hooks.Manager)]));
            Assert.IsType<COMException>(failure.InnerException);
            Assert.Equal(1, device.ReleaseCalls);
            Assert.Equal(1, device.ReferenceCount);
            Assert.Equal(nint.Zero, ReadComPointer(manager, "device"));
        });
    }

    [Fact]
    public void FirstUseLayoutFailureReleasesTheShaderAndRetriesBeforeBuildingUi()
    {
        RunOnOwner(() =>
        {
            using var shader = new NativeComObject(3);
            using var device = new NativeComObject(13);
            using var fixture = new BackendFixture();
            var builds = 0;
            fixture.Backend.BuildUi += () => builds++;
            device.SetCallback(12, new CreateOffscreenShader((nint _, nint _, nuint _, nint _, out nint value) =>
            {
                value = shader.Acquire();
                return 0;
            }));
            device.SetCallback(11, new CreateOffscreenLayout((nint _, nint _, uint _, nint _, nuint _, out nint value) =>
            {
                value = 0;
                return unchecked((int)0x80004005);
            }));

            var renderer = fixture.Backend.Renderer;
            FailFirstUse(renderer, device, fixture.Backend.Step);
            Assert.Equal(0, builds);
            Assert.Equal(1, shader.ReferenceCount);
            Assert.Equal(1, shader.ReleaseCalls);
            Assert.Equal(0, ReadComPointer(renderer, "vertexShader"));
            Assert.Equal(0, ReadComPointer(renderer, "inputLayout"));
            Assert.Equal(FrameTimingOutcome.Completed, fixture.Backend.Step(default));
            Assert.Equal(1, builds);
            Assert.NotEqual(0, ReadComPointer(renderer, "vertexShader"));
            Assert.NotEqual(0, ReadComPointer(renderer, "inputLayout"));
        });
    }

    [Fact]
    public void RepeatedFirstUseFailuresBackOffAndResetAfterRecovery()
    {
        RunOnOwner(() =>
        {
            using var device = new NativeComObject(13);
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            var renderer = backend.Renderer;
            var attempts = 0;
            var builds = 0;
            backend.BuildUi += () => builds++;
            device.SetCallback(12, new CreateOffscreenShader((nint _, nint _, nuint _, nint _, out nint value) =>
            {
                attempts++;
                value = 0;
                return unchecked((int)0x80004005);
            }));

            foreach (var skips in new[] { 0, 0, 0, 1, 3, 7, 15, 15 })
            {
                FailFirstUse(renderer, device, backend.Step);
                for (var i = 0; i < skips; ++i)
                    Assert.Equal(FrameTimingOutcome.Skipped, backend.Step(default));
            }

            Assert.Equal(8, attempts);
            Assert.Equal(0, builds);
            Assert.Equal(FrameTimingOutcome.Completed, backend.Step(default));
            Assert.Equal(1, builds);
            Assert.Equal(FrameTimingOutcome.Completed, backend.Render(default));

            // Require setup again after publication. Recovery must have reset the retry interval.
            var shader = ReadComPointer(renderer, "vertexShader");
            PointerWriter(typeof(Dx11Renderer), "vertexShader")(renderer, 0);
            Marshal.Release(shader);
            for (var i = 0; i < 4; ++i)
                FailFirstUse(renderer, device, backend.Step);
            Assert.Equal(FrameTimingOutcome.MissingSnapshot, backend.Render(default));

            // A pending delay must never postpone resize or terminal device handling.
            using (backend.BeginResize())
                Assert.Equal(FrameTimingOutcome.Suspended, backend.Step(default));
            backend.ReportDeviceFailure(DXGI.DXGI_ERROR_DEVICE_REMOVED);
            Assert.Equal(FrameTimingOutcome.Suspended, backend.Step(default));
        });
    }

    [Fact]
    public void FirstUseFontPageFailureKeepsPixelsAndReleasesUnpublishedViewsWithoutRetirement()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture(configureFonts: atlas =>
            {
                atlas.TexDesiredWidth = atlas.TexDesiredHeight = 512;
                atlas.AddCustomRectRegular(300, 300);
                atlas.AddCustomRectRegular(300, 300);
            });
            var renderer = fixture.Backend.Renderer;
            renderer.OnNewFrame(); // Prepare everything but the fonts before framework readiness.

            var fonts = ImGui.GetIO().Fonts;
            Assert.True(fonts.Textures.Size >= 2);
            using var stop = new CancellationTokenSource();
            var framework = (Framework)RuntimeHelpers.GetUninitializedObject(typeof(Framework));
            SetField(framework, "frameworkDestroy", stop);
            using var ticks = new SceneService<Framework>(framework);
            var manager = (InterfaceManager)RuntimeHelpers.GetUninitializedObject(typeof(InterfaceManager));
            GC.SuppressFinalize(manager);
            var pending = new ConcurrentQueue<InterfaceManager.Retirement>();
            var retiring = new List<InterfaceManager.Retirement>();
            SetField(manager, "pendingRetireQueue", pending);
            SetField(manager, "frameRetireActions", retiring);
            using var scene = new SceneService<InterfaceManager>(manager);

            var device = ReadComPointer(renderer, "device");
            using var uploads = new NativeComObject(8);
            uploads.SetCallback(5, new PipelineState.CreateTextureCallback((nint _, ref D3D11_TEXTURE2D_DESC desc, nint data, out nint texture) =>
                ComMethod<PipelineState.CreateTextureCallback>(device, 5)(device, ref desc, data, out texture)));
            var attempts = 0;
            nint retained = 0;
            uploads.SetCallback(7, new PipelineState.CreateViewCallback((nint _, nint texture, nint desc, out nint view) =>
            {
                if (++attempts % 2 == 0)
                {
                    view = 0;
                    return unchecked((int)0x80004005);
                }

                var hr = ComMethod<PipelineState.CreateViewCallback>(device, 7)(device, texture, desc, out view);
                if (hr >= 0)
                {
                    Marshal.AddRef(view);
                    retained = view;
                }

                return hr;
            }));

            for (var attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    FailFirstUse(renderer, uploads, fixture.Backend.Step);
                    Assert.Equal(attempt * 2, attempts);
                    Assert.NotEqual(0, retained);
                    for (var i = 0; i < fonts.Textures.Size; ++i)
                        Assert.Equal(ImTextureID.Null, fonts.Textures[i].TexID);
                    Assert.Empty(pending);
                    Assert.Empty(retiring);
                }
                finally
                {
                    if (retained != 0)
                        Assert.Equal(0, Marshal.Release(retained));
                    retained = 0;
                }
            }

            Assert.Equal(FrameTimingOutcome.Completed, fixture.Backend.Step(default));
            for (var i = 0; i < fonts.Textures.Size; ++i)
                Assert.NotEqual(ImTextureID.Null, fonts.Textures[i].TexID);

            var previousCount = fonts.Textures.Size;
            var first = fonts.Textures[0].TexID;
            fixture.Backend.InvalidateFonts();
            Assert.Equal(first, fonts.Textures[0].TexID);
            Assert.Empty(pending);

            // A new atlas supplies fresh CPU pixels. Only this replacement retires the old pages.
            fonts.Clear();
            fonts.AddFontDefault();
            fixture.Backend.InvalidateFonts();
            Assert.NotEqual(first, fonts.Textures[0].TexID);
            Assert.Equal(previousCount, pending.Count);
            var retire = typeof(InterfaceManager).GetMethod("PostImGuiCopy", PrivateInstance)!.CreateDelegate<Action>(manager);
            retire();
            Assert.Equal(previousCount, retiring.Count);
            retire();
            Assert.Empty(retiring);
        });
    }

    [Fact]
    public void FirstUseNoiseFailureReleasesTheTextureAndReturnsBothBuffersAfterCompactingGc()
    {
        RunOnOwner(() =>
        {
            using var texture = new NativeComObject(3);
            using var device = new NativeComObject(8);
            using var fixture = new BackendFixture();
            var renderer = fixture.Backend.Renderer;
            using var pool = new NoisePool();
            var create = typeof(Dx11Renderer).GetMethod("CreateNoiseTexture", PrivateInstance)!
                .CreateDelegate<Action<MemoryPool<byte>>>(renderer);
            var first = 0;
            var last = 0;
            device.SetCallback(5, new PipelineState.CreateTextureCallback((nint _, ref D3D11_TEXTURE2D_DESC desc, nint data, out nint result) =>
            {
                var pixels = Marshal.ReadIntPtr(data);
                first = Marshal.ReadInt32(pixels);
                last = Marshal.ReadInt32(pixels, (int)(desc.Width * desc.Height - 1) * 4);
                result = texture.Acquire();
                return 0;
            }));
            device.SetCallback(7, new PipelineState.CreateViewCallback((nint _, nint _, nint _, out nint result) =>
            {
                result = 0;
                return unchecked((int)0x80004005);
            }));
            FailFirstUse(renderer, device, () => create(pool));
            Assert.Equal(0xff999999u, (uint)first);
            Assert.Equal(0xff666666u, (uint)last);
            Assert.Equal<int>([2, 1], pool.Returns);
            Assert.Equal(1, texture.ReferenceCount);
            Assert.Equal(1, texture.ReleaseCalls);
            Assert.Equal(0, ReadComPointer(renderer, "blurNoiseTexture"));
            Assert.Equal(0, ReadComPointer(renderer, "blurNoiseSrv"));
            Assert.Equal(FrameTimingOutcome.Completed, fixture.Backend.Step(default));
            Assert.NotEqual(0, ReadComPointer(renderer, "blurNoiseTexture"));
            Assert.NotEqual(0, ReadComPointer(renderer, "blurNoiseSrv"));
        });
    }

    private static void FailFirstUse(IImGuiRenderer renderer, NativeComObject device, Action attempt)
    {
        var write = PointerWriter(typeof(Dx11Renderer), "device");
        var original = ReadComPointer(renderer, "device");
        try
        {
            write(renderer, device.Address);
            Assert.Throws<COMException>(attempt);
        }
        finally
        {
            write(renderer, original);
        }
    }

    private sealed class NoisePool : MemoryPool<byte>
    {
        private int rents;

        public override int MaxBufferSize => int.MaxValue;

        public List<int> Returns { get; } = [];

        public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
        {
            if (++this.rents == 2)
            {
                // WIC has opened its memory stream but has not copied the pixels yet.
                Assert.Empty(this.Returns);
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            }

            return new Rental(this, this.rents, minBufferSize);
        }

        protected override void Dispose(bool disposing)
        {
        }

        private sealed class Rental(NoisePool pool, int index, int length) : IMemoryOwner<byte>
        {
            public Memory<byte> Memory { get; } = new byte[length];

            public void Dispose() => pool.Returns.Add(index);
        }
    }
}
