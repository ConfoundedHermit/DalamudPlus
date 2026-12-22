using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Interface.ImGuiBackend.Helpers.D3D11;
using Dalamud.Interface.ImGuiBackend.Renderers;
using Dalamud.Interface.Textures.TextureWraps.Internal;
using Dalamud.Utility;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using Xunit;

using NativeComObject = Dalamud.Test.Interface.BackendConstructionTests.NativeComObject;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void OffscreenGuard(nint self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void ClearOffscreen(nint context, nint target, ref Vector4 color);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateOffscreenBuffer(nint self, nint desc, nint data, out nint buffer);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateOffscreenShader(nint self, nint code, nuint length, nint linkage, out nint shader);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateOffscreenLayout(nint self, nint elements, uint count, nint code, nuint length, out nint layout);

    [Fact]
    public void OffscreenSetupFailureReleasesImmediateContextAndBothConversionBuffers()
    {
        using var device = new NativeComObject(41);
        using var context = new NativeComObject(3);
        using var shaders = new NativeComObject(3);
        using var buffers = new NativeComObject(3);
        device.SetCallback(40, new GetOffscreenResource((nint _, out nint value) => value = context.Acquire()));
        device.SetCallback(11, new CreateOffscreenLayout((nint _, nint _, uint _, nint _, nuint _, out nint value) =>
        {
            value = shaders.Acquire();
            return 0;
        }));
        foreach (var slot in new[] { 12, 15 })
        {
            device.SetCallback(slot, new CreateOffscreenShader((nint _, nint _, nuint _, nint _, out nint value) =>
            {
                value = shaders.Acquire();
                return 0;
            }));
        }

        var calls = 0;
        device.SetCallback(3, new CreateOffscreenBuffer((nint _, nint _, nint _, out nint value) =>
        {
            value = ++calls == 3 ? 0 : buffers.Acquire();
            return value == 0 ? unchecked((int)0x80004005) : 0;
        }));
        Assert.Throws<COMException>(() => new DrawListTextureWrap.Renderer(device.Address));
        Assert.Equal(3, calls);
        Assert.Equal(2, buffers.ReleaseCalls);
        Assert.Equal(6, shaders.ReleaseCalls);
        Assert.Equal(1, context.ReleaseCalls);
        Assert.All(new[] { device, context, shaders, buffers }, resource => Assert.Equal(1, resource.ReferenceCount));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(192)]
    public void OffscreenDrawKeepsBothPassesOnTheSameViewsAcrossWorkerResize(int width)
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            using var offscreen = new OffscreenFixture(fixture);
            fixture.Backend.Step();
            using var pipeline = fixture.BindPipelineState(1, 2);
            using var original = offscreen.Texture.CreateWrapSharingLowLevelResource();
            using var uploads = new NativeComObject(15);
            var writeContext = PointerWriter(typeof(DrawListTextureWrap.Renderer), "deviceContext");
            Exception? resizeError = null;
            uploads.SetCallback(14, new MapTexel((nint _, nint resource, uint index, D3D11_MAP type, uint flags, out D3D11_MAPPED_SUBRESOURCE mapped) =>
            {
                // Pause after the intermediate clear, before uploading the first vertices.
                writeContext(offscreen.Renderer, offscreen.Context);
                var worker = new Thread(() => resizeError = Record.Exception(() => offscreen.Texture.Width = width)) { IsBackground = true };
                worker.Start();
                if (!worker.Join(Limit))
                    resizeError = new TimeoutException("Resize blocked on the active draw.");
                return ComMethod<MapTexel>(offscreen.Context, 14)(offscreen.Context, resource, index, type, flags, out mapped);
            }));
            using var gate = new OffscreenGuardProbe(offscreen, pipeline);
            gate.Entered = () => writeContext(offscreen.Renderer, uploads.Address);
            try
            {
                offscreen.Draw();
            }
            finally
            {
                writeContext(offscreen.Renderer, offscreen.Context);
            }

            gate.AssertComplete();
            Assert.Null(resizeError);
            Assert.Equal(width, offscreen.Texture.Width);
            Assert.NotEqual(original.Handle, offscreen.Texture.Handle);
            Assert.Equal(0xc00055aau, offscreen.ReadPixel(20, 20, original));
            Assert.Equal(0x8000ff00u, offscreen.ReadPixel(45, 45, original));
        });
    }

    [Theory]
    [InlineData(true, DXGI.DXGI_ERROR_DEVICE_HUNG)]
    [InlineData(true, 0)]
    [InlineData(false, DXGI.DXGI_ERROR_DEVICE_RESET)]
    public void OffscreenMapFailureChecksTheRetainedDeviceBeforeReturningToPlugin(bool sameDevice, int reason)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var offscreen = new OffscreenFixture(target.Backend);
            target.Backend.Step();
            offscreen.Draw(); // Allocate the upload buffers before substituting the device.
            using var pipeline = target.BindPipelineState();
            using var device = new NativeComObject(40);
            using var uploads = new NativeComObject(15);
            var checks = 0;
            device.SetCallback(39, new GetDeviceRemovedReasonCallback(_ => ++checks == 1 ? 0 : reason));
            uploads.SetCallback(14, new MapTexel((nint _, nint _, uint _, D3D11_MAP _, uint _, out D3D11_MAPPED_SUBRESOURCE mapped) =>
            {
                mapped = default;
                return DXGI.DXGI_ERROR_DEVICE_REMOVED;
            }));
            var writeBackend = PointerWriter(target.Backend.GetType(), "device");
            var writeGraphics = PointerWriter(offscreen.Graphics.GetType(), "device");
            var writeRenderer = PointerWriter(offscreen.Renderer.GetType(), "device");
            var writeContext = PointerWriter(offscreen.Renderer.GetType(), "deviceContext");
            using var gate = new OffscreenGuardProbe(offscreen, pipeline);
            gate.Entered = () => writeContext(offscreen.Renderer, uploads.Address);
            try
            {
                if (sameDevice)
                    writeBackend(target.Backend, device.Address);
                writeGraphics(offscreen.Graphics, device.Address);
                writeRenderer(offscreen.Renderer, device.Address);
                Assert.Equal(DXGI.DXGI_ERROR_DEVICE_REMOVED, Assert.Throws<COMException>(offscreen.Draw).HResult);
                Assert.Equal(sameDevice ? reason : 0, ((Dx11Renderer)target.Backend.Renderer).RemovalReason);
                Assert.Equal(sameDevice ? 2 : 1, checks);
            }
            finally
            {
                writeContext(offscreen.Renderer, offscreen.Context);
                writeBackend(target.Backend, target.Device);
                writeGraphics(offscreen.Graphics, target.Device);
                writeRenderer(offscreen.Renderer, target.Device);
            }

            gate.AssertComplete();
        });
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void OffscreenUploadUnmapsOnlySuccessfulMapsAndRetries(int failure)
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            using var offscreen = new OffscreenFixture(fixture);
            fixture.Backend.Step();
            using var pipeline = fixture.BindPipelineState(1, 2);
            using var constants = new OffscreenConstants(offscreen, true);
            using var uploads = new NativeComObject(16);
            var writeContext = PointerWriter(typeof(DrawListTextureWrap.Renderer), "deviceContext");
            var mappedResources = new List<nint>();
            var unmappedResources = new List<nint>();
            var attempts = 0;
            uploads.SetCallback(14, new MapTexel((nint _, nint resource, uint index, D3D11_MAP type, uint flags, out D3D11_MAPPED_SUBRESOURCE mapped) =>
            {
                if (++attempts == failure)
                {
                    mapped = default;
                    return unchecked((int)0x80004005);
                }

                var result = ComMethod<MapTexel>(offscreen.Context, 14)(offscreen.Context, resource, index, type, flags, out mapped);
                if (result >= 0)
                    mappedResources.Add(resource);
                return result;
            }));
            uploads.SetCallback(15, new UnmapTexel((_, resource, index) =>
            {
                unmappedResources.Add(resource);
                ComMethod<UnmapTexel>(offscreen.Context, 15)(offscreen.Context, resource, index);
            }));

            // Intercept only the renderer uploads. Backup and restoration still use the real WARP context.
            using (var gate = new OffscreenGuardProbe(offscreen, pipeline))
            {
                gate.Entered = () => writeContext(offscreen.Renderer, uploads.Address);
                try
                {
                    Assert.Throws<COMException>(offscreen.Draw);
                }
                finally
                {
                    writeContext(offscreen.Renderer, offscreen.Context);
                }

                gate.AssertComplete();
            }

            Assert.Equal(failure, attempts);
            Assert.Equal(failure - 1, mappedResources.Count);
            Assert.Equal(mappedResources, unmappedResources);
            constants.AssertRestored();
            offscreen.Draw();
            pipeline.AssertRestored();
            constants.AssertRestored();
            offscreen.AssertPixels();
        });
    }

    [Fact]
    public void OffscreenInterruptedConversionRestoresBindingsBeforeLeavingDevice()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            using var offscreen = new OffscreenFixture(fixture);
            fixture.Backend.Step();
            using var pipeline = fixture.BindPipelineState(16, 16);
            using var constants = new OffscreenConstants(offscreen, true);
            using var view = new NativeComObject(8);
            using var resource = new NativeComObject(3);
            // GetResource succeeds, but the resource does not expose ID3D11Texture2D.
            view.SetCallback(7, new GetOffscreenResource((nint _, out nint value) => value = resource.Acquire()));
            var writeView = PointerWriter(typeof(DrawListTextureWrap), "rtv");
            var original = ReadComPointer(offscreen.Texture, "rtv");
            using (var gate = new OffscreenGuardProbe(offscreen, pipeline))
            {
                try
                {
                    writeView(offscreen.Texture, view.Address);
                    Assert.Equal(unchecked((int)0x80004002), Assert.ThrowsAny<Exception>(offscreen.Draw).HResult);
                }
                finally
                {
                    writeView(offscreen.Texture, original);
                }

                gate.AssertComplete();
            }

            Assert.Equal(1, resource.ReferenceCount);
            Assert.Equal(1, resource.ReleaseCalls);
            constants.AssertRestored();
            offscreen.Draw();
            offscreen.AssertPixels();
            pipeline.AssertRestored();
            constants.AssertRestored();
        });
    }

    [Fact]
    public void OffscreenShutdownDrainsTheAdmittedDrawBeforeReleasingTargetAndRenderer()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            using var offscreen = new OffscreenFixture(fixture);
            fixture.Backend.Step();
            using var pipeline = fixture.BindPipelineState(1, 2);
            using var gate = new OffscreenGuardProbe(offscreen, pipeline);
            Task? cleanup = null;
            gate.Entered = () =>
            {
                var shutdown = new Thread(() =>
                {
                    cleanup = offscreen.Renderer.DisposeServiceAsync();
                    offscreen.Texture.RealDispose();
                }) { IsBackground = true };
                shutdown.Start();
                Assert.True(shutdown.Join(Limit));
                Assert.False(cleanup!.IsCompleted);
                Assert.Equal(offscreen.Context, ReadComPointer(offscreen.Renderer, "deviceContext"));
                Assert.Equal(offscreen.Context, ReadComPointer(offscreen.Graphics, "context"));
                offscreen.Draw();
            };
            gate.Leaving = () =>
            {
                Assert.False(cleanup!.IsCompleted);
                offscreen.AssertPixels();
            };
            offscreen.Draw();
            gate.AssertComplete();
            Assert.True(cleanup!.IsCompletedSuccessfully);
            Assert.Equal(0, ReadComPointer(offscreen.Renderer, "deviceContext"));
            Assert.Equal(0, ReadComPointer(offscreen.Renderer, "makeStraightVertexBuffer"));
            Assert.Equal(0, ReadComPointer(offscreen.Renderer, "makeStraightIndexBuffer"));
            Assert.Equal(0, ReadComPointer(offscreen.Graphics, "context"));
            Assert.Equal(0, ReadComPointer(offscreen.Texture, "rtv"));
            offscreen.Draw();
            pipeline.AssertRestored();
        });
    }

    /// <summary>Observes the real guard boundaries without changing the D3D11 context's vtable.</summary>
    private sealed class OffscreenGuardProbe : IDisposable
    {
        private readonly NativeComObject probe = new(5);
        private readonly OffscreenFixture offscreen;
        private readonly nint original;
        private readonly Action<object, nint> writeGate = PointerWriter(typeof(D3D11GraphicsContext), "multithread");
        private int entries;
        private int exits;
        private ExceptionDispatchInfo? error;

        public OffscreenGuardProbe(OffscreenFixture offscreen, PipelineState pipeline)
        {
            this.offscreen = offscreen;
            this.original = ReadComPointer(offscreen.Graphics, "multithread");
            Assert.NotEqual(0, this.original);
            var texture = ReadComPointer(offscreen.Texture, "texPremultiplied");
            var view = ReadComPointer(offscreen.Texture, "rtvPremultiplied");
            var clear = Vector4.Zero;
            ComMethod<ClearOffscreen>(offscreen.Context, 50)(offscreen.Context, view, ref clear);
            this.probe.SetCallback(3, new OffscreenGuard(_ =>
            {
                ComMethod<OffscreenGuard>(this.original, 3)(this.original);
                try
                {
                    this.entries++;
                    Assert.True(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
                    Assert.Equal(0u, ReadRgbaPixel(offscreen.Device, offscreen.Context, texture, 45, 45));
                    this.Entered?.Invoke();
                }
                catch (Exception ex)
                {
                    this.error = ExceptionDispatchInfo.Capture(ex);
                }
            }));
            this.probe.SetCallback(4, new OffscreenGuard(_ =>
            {
                try
                {
                    this.exits++;
                    pipeline.AssertRestored();
                    Assert.Equal(0x80008000u, ReadRgbaPixel(offscreen.Device, offscreen.Context, texture, 45, 45));
                    this.Leaving?.Invoke();
                }
                catch (Exception ex)
                {
                    this.error ??= ExceptionDispatchInfo.Capture(ex);
                }
                finally
                {
                    this.writeGate(offscreen.Graphics, this.original);
                    ComMethod<OffscreenGuard>(this.original, 4)(this.original);
                }
            }));
            this.writeGate(offscreen.Graphics, this.probe.Address);
        }

        public Action? Entered { get; set; }

        public Action? Leaving { get; set; }

        public void AssertComplete()
        {
            this.error?.Throw();
            Assert.Equal(1, this.entries);
            Assert.Equal(1, this.exits);
            Assert.False(ThreadSafety.NativeFrameworkRenderSyncRoot.IsHeldByCurrentThread);
        }

        public void Dispose()
        {
            if (ReadComPointer(this.offscreen.Graphics, "multithread") == this.probe.Address)
                this.writeGate(this.offscreen.Graphics, this.original);
            this.probe.Dispose();
        }
    }
}
