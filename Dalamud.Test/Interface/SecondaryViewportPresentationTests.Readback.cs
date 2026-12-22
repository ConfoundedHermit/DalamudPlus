using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiBackend.Helpers.D3D11;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.Internal;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Utility;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;

using Xunit;

using NativeComObject = Dalamud.Test.Interface.BackendConstructionTests.NativeComObject;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void UploadImage(nint context, nint resource, uint index, nint box, nint data, uint pitch, uint depth);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateMipView(nint device, nint texture, in D3D11_SHADER_RESOURCE_VIEW_DESC desc, out nint view);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void CopyReadbackImage(nint context, nint destination, uint index, uint x, uint y, uint z, nint source, uint sourceIndex, nint box);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void CopyReadbackResource(nint context, nint destination, nint source);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GetReadbackPredicate(nint context, out nint predicate, out int value);

    public enum StagedReadResult
    {
        Ready,
        CapacityExceeded,
        ForeignDevice,
        CreationFailed,
        MapFailed,
        CanceledDuringMap,
        InvalidPitch,
    }

    [Theory]
    [InlineData(StagedReadResult.Ready)]
    [InlineData(StagedReadResult.CapacityExceeded)]
    [InlineData(StagedReadResult.ForeignDevice)]
    [InlineData(StagedReadResult.CreationFailed)]
    [InlineData(StagedReadResult.MapFailed)]
    [InlineData(StagedReadResult.CanceledDuringMap)]
    [InlineData(StagedReadResult.InvalidPitch)]
    public async Task QueuedReadStagesOnceAndPollsAtMostOncePerLaterPhase(StagedReadResult outcome)
    {
        var manager = CreateReadbackManager(out var renderLock, out var queue);
        var fallback = outcome is StagedReadResult.CapacityExceeded or StagedReadResult.ForeignDevice;
        if (outcome == StagedReadResult.CapacityExceeded)
            SetField(manager, "optionalRenderQueue", new OptionalRenderQueue(new(MaxBytes: 1)));
        var textures = (TextureManager)RuntimeHelpers.GetUninitializedObject(typeof(TextureManager));
        GC.SuppressFinalize(textures);
        using var lifetime = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        using var view = new NativeComObject(8);
        using var texture = new NativeComObject(11);
        using var device = new NativeComObject(41);
        using var context = new NativeComObject(87);
        using var staging = new NativeComObject(3);
        using var gate = new NativeComObject(7);
        SetField(textures, "disposeCts", lifetime);
        SetField(textures, "interfaceManager", manager);
        if (outcome != StagedReadResult.ForeignDevice)
            PointerWriter(typeof(TextureManager), "device")(textures, device.Address);
        var copies = 0;
        var attempts = 0;
        var unmaps = 0;
        var entered = 0;
        var left = 0;
        var invalid = false;
        var bytes = GC.AllocateArray<byte>(32, pinned: true);
        bytes[0] = 17;
        bytes[^1] = 29;
        view.SetCallback(0, QueryReadbackResource(view));
        view.SetCallback(7, new GetOffscreenResource((nint _, out nint value) => value = texture.Acquire()));
        texture.SetCallback(0, QueryReadbackResource(texture));
        texture.SetCallback(3, new GetPulseDevice((nint _, out nint value) => value = device.Acquire()));
        texture.SetCallback(10, new GetPulseDescription((nint _, out D3D11_TEXTURE2D_DESC desc) => desc = new()
        {
            Width = 2, Height = 1, MipLevels = 2, ArraySize = 2, SampleDesc = new(1, 0),
            Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
        }));
        device.SetCallback(5, new PipelineState.CreateTextureCallback((nint _, ref D3D11_TEXTURE2D_DESC desc, nint data, out nint result) =>
        {
            invalid |= entered != left + 1 || data != 0 || desc.Width != 2 || desc.Height != 1 ||
                       desc.MipLevels != 1 || desc.ArraySize != 1 || desc.Usage != D3D11_USAGE.D3D11_USAGE_STAGING;
            if (outcome == StagedReadResult.CreationFailed)
            {
                result = 0;
                return unchecked((int)0x80004005);
            }

            result = staging.Acquire();
            return 0;
        }));
        device.SetCallback(40, new GetOffscreenResource((nint _, out nint value) => value = context.Acquire()));
        context.SetCallback(0, QueryReadbackResource(gate));
        gate.SetMultithreadCallbacks(() => entered++, () => left++, _ => true, () => true);
        context.SetCallback(86, new GetReadbackPredicate((nint _, out nint predicate, out int value) =>
        {
            predicate = 0;
            value = 0;
        }));
        context.SetCallback(46, new CopyReadbackImage((_, dst, index, x, y, z, src, sourceIndex, box) =>
        {
            invalid |= entered != left + 1 || dst != staging.Address || src != texture.Address ||
                       index != 0 || sourceIndex != 0 || x != 0 || y != 0 || z != 0 || box != 0;
            copies++;
        }));
        context.SetCallback(14, new MapTexel((nint _, nint resource, uint index, D3D11_MAP type, uint flags, out D3D11_MAPPED_SUBRESOURCE mapped) =>
        {
            invalid |= entered != left + 1 || resource != staging.Address || index != 0 || type != D3D11_MAP.D3D11_MAP_READ ||
                       flags != (fallback ? 0u : (uint)D3D11_MAP_FLAG.D3D11_MAP_FLAG_DO_NOT_WAIT);
            mapped = default;
            attempts++;
            if (!fallback && attempts <= 2)
                return DXGI.DXGI_ERROR_WAS_STILL_DRAWING;
            if (outcome == StagedReadResult.MapFailed)
                return unchecked((int)0x80004005);
            if (outcome == StagedReadResult.CanceledDuringMap)
                caller.Cancel();
            mapped.RowPitch = outcome == StagedReadResult.InvalidPitch ? uint.MaxValue : 16;
            mapped.DepthPitch = (uint)bytes.Length;
            Unsafe.As<D3D11_MAPPED_SUBRESOURCE, nint>(ref mapped) = Marshal.UnsafeAddrOfPinnedArrayElement(bytes, 0);
            return 0;
        }));
        context.SetCallback(15, new UnmapTexel((_, resource, index) =>
        {
            invalid |= entered != left + 1 || resource != staging.Address || staging.ReferenceCount < 2 || index != 0;
            unmaps++;
        }));

        var source = new ReadbackSource(view.Acquire());
        var read = textures.GetRawImageAsync(source, cancellationToken: caller.Token);
        var records = CaptureOptionalWork(DetailGroup.Readback, () =>
        {
            Assert.Single(queue);
            Drain();
            if (outcome == StagedReadResult.CreationFailed)
                return;
            Assert.Equal(1, copies);
            if (fallback)
                return;

            for (var poll = 0; poll < 3; poll++)
            {
                Assert.False(read.IsCompleted, read.Exception?.ToString());
                Assert.Equal(poll, attempts);
                Assert.Equal(0, unmaps);
                Assert.True(staging.ReferenceCount > 1);
                Drain();
            }
        });
        // Only cancellation of the read itself can satisfy the cancellation case.
        var completion = read.WaitAsync(Limit, CancellationToken.None);
        if (outcome is StagedReadResult.CreationFailed or StagedReadResult.MapFailed)
        {
            var error = await Assert.ThrowsAsync<COMException>(() => completion);
            Assert.Equal(unchecked((int)0x80004005), error.HResult);
        }
        else if (outcome == StagedReadResult.CanceledDuringMap)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion);
        }
        else if (outcome == StagedReadResult.InvalidPitch)
        {
            await Assert.ThrowsAsync<OverflowException>(() => completion);
        }
        else
        {
            var image = await completion;
            Assert.Equal(new RawImageSpecification(2, 1, (int)DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM, 16), image.Specification);
            Assert.Equal(bytes, image.RawData);
            Assert.Single(records, r => r.Phase == DetailPhase.ReadbackCopy);
        }

        var failed = outcome == StagedReadResult.CreationFailed;
        Assert.Equal(failed ? 0 : 1, copies);
        Assert.Equal(failed ? 0 : fallback ? 1 : 3, attempts);
        Assert.Equal(failed || outcome == StagedReadResult.MapFailed ? 0 : 1, unmaps);
        Assert.Equal(attempts, records.Count(r => r.Phase == DetailPhase.ReadbackMap));
        Assert.Equal(unmaps, records.Count(r => r.Phase == DetailPhase.ReadbackUnmap));
        if (failed)
        {
            Assert.Equal(DetailResult.Failed, Assert.Single(records, r => r.Phase == DetailPhase.ReadbackTexture).Result);
        }
        else if (!fallback)
        {
            var submission = Assert.Single(records, r => r.Phase == DetailPhase.ReadbackTexture && r.Link == 0);
            Assert.Equal(DetailResult.Created, submission.Result);
            var polls = records.Where(r => r.Phase == DetailPhase.ReadbackTexture && r.Link == submission.Id).ToArray();
            Assert.Equal(3, polls.Length);
            Assert.Equal(2, polls.Count(r => r.Result == DetailResult.Contended));
        }

        Assert.Equal(1, source.Disposals);
        Assert.Equal(1, Assert.Single(source.Shares).Disposals);
        Assert.False(invalid);
        Assert.All(new[] { view, texture, device, context, gate, staging }, resource => Assert.Equal(1, resource.ReferenceCount));
        GC.KeepAlive(bytes);

        void Drain()
        {
            using var scope = renderLock.EnterScope();
            var batch = manager.OptionalRenderQueue.BeginPhase(OptionalRenderQueue.Phase.Before);
            PresentationTestFixture.Drain(queue);
            _ = batch.TryRunNext();
            Assert.False(batch.TryRunNext());
            Assert.Equal(entered, left);
            Assert.Equal(0, typeof(TextureManager).GetField("activeRenderOperations", PrivateInstance)!.GetValue(textures));
        }
    }

    [Fact]
    public void QueuedReadKeepsMipZeroFromSubmissionWhileAllImagesCompleteInTheOriginalPhase()
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var textures = new ViewportTextureFixture(target.Device, route.Manager);
            using var source = CreateMipSource(target.Device, target.Context, 1);
            using var array = CreateArraySource(target.Device, target.Context);
            using var predicate = new RenderingPredicate(target.Device, target.Context);
            predicate.Bind();
            var read = textures.Textures.GetRawImageAsync(source, leaveWrapOpen: true);
            var all = textures.Textures.GetAllRawImagesAsync(array, leaveWrapOpen: true);
            route.Present();
            predicate.AssertBound(true);
            predicate.Unbind();
            var images = all.WaitAsync(Limit).GetAwaiter().GetResult();
            Assert.Equal(2, images.MipLevels);
            Assert.Equal(new[] { 0x80634221u, 0xFF010203u, 0xFF040506u, 0xFF070809u },
                         images.Images.Select(image => BitConverter.ToUInt32(image.RawData)));
            Assert.False(read.IsCompleted, read.Exception?.ToString());

            // Change the original texture before the first poll. The synchronous probe also completes
            // the earlier staging copy on WARP, since the fixture never invokes a real DXGI Present.
            var view = (nint)source.Handle.Handle;
            ComMethod<GetOffscreenResource>(view, 7)(view, out var texture);
            try
            {
                uint[] replacement = [0xFF112233u, 0xFF112233u];
                using var pin = replacement.AsMemory().Pin();
                ComMethod<UploadImage>(target.Context, 48)(
                    target.Context, texture, 0, 0, Marshal.UnsafeAddrOfPinnedArrayElement(replacement, 0), 8, 8);
                Assert.Equal(replacement[0], ReadRgbaPixel(target.Device, target.Context, texture, 0, 0));
            }
            finally
            {
                Marshal.Release(texture);
            }

            route.Present();
            var image = read.WaitAsync(Limit).GetAwaiter().GetResult();
            Assert.Equal((2, 1), (image.Specification.Width, image.Specification.Height));
            Assert.Equal(0x80634221u, BitConverter.ToUInt32(image.RawData));
            Assert.Equal(0, source.Disposals);
            Assert.Equal(1, Assert.Single(source.Shares).Disposals);
        });
    }

    [Fact]
    public void ArrayReadbackUsesOnlyTheFirstImageForDirectAndModifiedReadsAndMapsAllImagesInOrder()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var device = ReadComPointer(fixture.Backend.Renderer, "device");
            var context = ReadComPointer(fixture.Backend.Renderer, "context");
            var manager = CreateReadbackManager(out var renderLock, out _);
            using var textures = new ViewportTextureFixture(device, manager);
            var provider = textures.Textures;
            using var source = CreateArraySource(device, context);
            using var scope = renderLock.EnterScope();
            using var pipeline = fixture.BindPipelineState(1, 2);

            // A direct read needs no conversion resources, including when Uv1 is omitted.
            var drawer = provider.SimpleDrawer;
            SetField<TextureManager.SimpleDrawerImpl?>(provider, "simpleDrawer", null);
            CheckFirstImage(provider.GetRawImageAsync(source, leaveWrapOpen: true).GetAwaiter().GetResult());
            CheckFirstImage(provider.GetRawImageAsync(source, default, true).GetAwaiter().GetResult());
            CheckFirstImage(provider.GetRawImageAsync(source, new() { Uv1 = Vector2.One }, true).GetAwaiter().GetResult());
            SetField(provider, "simpleDrawer", drawer);

            foreach (var opaque in new[] { false, true })
            {
                var args = new TextureModificationArgs { Uv0 = new(0.5f, 0), MakeOpaque = opaque };
                var pixel = provider.GetRawImageAsync(source, args, true).GetAwaiter().GetResult();
                Assert.Equal(1, pixel.Specification.Width);
                Assert.Equal(opaque ? 0xFF98BADCu : 0x0098BADCu, BitConverter.ToUInt32(pixel.RawData));
                pipeline.AssertRestored();
            }

            var records = CaptureOptionalWork(DetailGroup.Readback, () =>
            {
                var all = provider.GetAllRawImagesAsync(source, leaveWrapOpen: true).GetAwaiter().GetResult();
                Assert.Equal(2, all.MipLevels);
                Assert.Equal(new[] { 2, 1, 2, 1 }, all.Images.Select(x => x.Specification.Width));
                Assert.All(all.Images, image => Assert.Equal(1, image.Specification.Height));
                Assert.Equal(new[] { 0x80634221u, 0xFF010203u, 0xFF040506u, 0xFF070809u },
                             all.Images.Select(image => BitConverter.ToUInt32(image.RawData)));
                CheckFirstImage(all.Images[0]);
            });
            foreach (var phase in new[] { DetailPhase.ReadbackMap, DetailPhase.ReadbackCopy, DetailPhase.ReadbackUnmap })
                Assert.Equal(new[] { 0, 1, 2, 3 }, records.Where(r => r.Phase == phase).OrderBy(r => r.Id).Select(r => r.Ordinal));
            pipeline.AssertRestored();
        });

        static void CheckFirstImage((RawImageSpecification Specification, byte[] RawData) image)
        {
            Assert.Equal((2, 1), (image.Specification.Width, image.Specification.Height));
            Assert.Equal(0x80634221u, BitConverter.ToUInt32(image.RawData));
            Assert.Equal(0x0098BADCu, BitConverter.ToUInt32(image.RawData, 4));
        }
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    public void ModifiedReadbackUsesTheMostDetailedTextureMipEvenWhenTheViewOmitsIt(uint firstMip)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            var manager = CreateReadbackManager(out var renderLock, out _);
            using var textures = new ViewportTextureFixture(target.Device, manager);
            using var source = CreateMipSource(target.Device, target.Context, firstMip);
            using var scope = renderLock.EnterScope();
            var provider = textures.Textures;
            var original = provider.GetRawImageAsync(source, leaveWrapOpen: true).GetAwaiter().GetResult();
            Assert.Equal(0x80634221u, BitConverter.ToUInt32(original.RawData));
            foreach (var width in new[] { 2, 1 })
            {
                var args = new TextureModificationArgs { MakeOpaque = true, NewWidth = width };
                var result = provider.GetRawImageAsync(source, args, leaveWrapOpen: true).GetAwaiter().GetResult();
                Assert.Equal(width, result.Specification.Width);
                Assert.Equal(0xFF634221u, BitConverter.ToUInt32(result.RawData));
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CroppedConversionPreservesTheVertexUploadFailure(bool opaque)
    {
        using var context = new NativeComObject(90);
        using var view = new NativeComObject(8);
        using var texture = new NativeComObject(11);
        using var shader = new NativeComObject(3);
        using var drawer = new TextureManager.SimpleDrawerImpl();
        PointerWriter(drawer.GetType(), "opaquePixelShader")(drawer, shader.Acquire());
        var graphics = (D3D11GraphicsContext)RuntimeHelpers.GetUninitializedObject(typeof(D3D11GraphicsContext));
        PointerWriter(typeof(D3D11GraphicsContext), "context")(graphics, context.Acquire());
        SetField(drawer, "graphics", graphics);
        context.SetCallback(89, new ReadTarget((nint _, uint _, out nint result, nint _) => result = view.Acquire()));
        view.SetCallback(7, new GetOffscreenResource((nint _, out nint result) => result = texture.Acquire()));
        texture.SetCallback(0, QueryReadbackResource(texture));
        texture.SetCallback(10, new GetPulseDescription((nint _, out D3D11_TEXTURE2D_DESC desc) => desc = default));
        var maps = 0;
        context.SetCallback(14, new MapTexel((nint _, nint _, uint _, D3D11_MAP _, uint _, out D3D11_MAPPED_SUBRESOURCE mapped) =>
        {
            maps++;
            mapped = default;
            return DXGI.DXGI_ERROR_DEVICE_REMOVED;
        }));

        var args = new TextureModificationArgs { Uv0 = new(0.5f, 0), MakeOpaque = opaque };
        var status = drawer.GetType().GetMethod("Draw")!.Invoke(
            drawer, [context.Address, view.Address, args, null]);
        Assert.Equal(DXGI.DXGI_ERROR_DEVICE_REMOVED, (int)Assert.IsType<TerraFX.Interop.Windows.HRESULT>(status));
        Assert.Equal(1, maps);
        drawer.Dispose();
        Assert.Equal(1, shader.ReferenceCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void QueuedMapFailureChecksTheRendererBeforeTheNextRequest(bool rendererLost)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var textures = new ViewportTextureFixture(target.Device, route.Manager);
            using var view = new NativeComObject(8);
            using var texture = new NativeComObject(11);
            using var device = new NativeComObject(41);
            using var context = new NativeComObject(15);
            var maps = 0;
            view.SetCallback(0, QueryReadbackResource(view));
            view.SetCallback(7, new GetOffscreenResource((nint _, out nint result) => result = texture.Acquire()));
            texture.SetCallback(0, QueryReadbackResource(texture));
            texture.SetCallback(3, new GetPulseDevice((nint _, out nint result) => result = device.Acquire()));
            texture.SetCallback(10, new GetPulseDescription((nint _, out D3D11_TEXTURE2D_DESC desc) => desc = new()
            {
                Width = 2,
                Height = 1,
                MipLevels = 1,
                ArraySize = 1,
                SampleDesc = new(1, 0),
                Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
                CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
            }));
            device.SetCallback(40, new GetOffscreenResource((nint _, out nint result) => result = context.Acquire()));
            device.SetCallback(39, new GetDeviceRemovedReasonCallback(_ => maps == 0 ? 0 : DXGI.DXGI_ERROR_DEVICE_RESET));
            context.SetCallback(14, new MapTexel((nint _, nint _, uint _, D3D11_MAP _, uint _, out D3D11_MAPPED_SUBRESOURCE mapped) =>
            {
                maps++;
                mapped = default;
                return DXGI.DXGI_ERROR_DEVICE_REMOVED;
            }));
            using var source = new ReadbackSource(view.Acquire());
            var read = textures.Textures.GetRawImageAsync(source, default, true);
            var next = textures.Textures.GetRawImageAsync(source, default, true);
            var write = PointerWriter(target.Backend.GetType(), "device");
            try
            {
                Assert.False(FrameTimingRecorder.Instance.IsEnabled);
                if (rendererLost)
                    write(target.Backend, device.Address);
                route.Present();
                Assert.Equal(rendererLost, target.Backend.IsDeviceLost);
                var renderer = target.Backend.Renderer;
                Assert.Equal(rendererLost ? 1 : 0, renderer.GetType().GetField("gpuTimingDeviceLost", PrivateInstance)!.GetValue(renderer));
                Assert.Equal(rendererLost ? 1 : 2, maps);
                var token = TestContext.Current.CancellationToken;
                var error = Assert.Throws<COMException>(() => read.WaitAsync(Limit, token).GetAwaiter().GetResult());
                Assert.Equal(DXGI.DXGI_ERROR_DEVICE_REMOVED, error.HResult);
                if (rendererLost)
                    Assert.Throws<InvalidOperationException>(() => next.WaitAsync(Limit, token).GetAwaiter().GetResult());
                else
                    Assert.Throws<COMException>(() => next.WaitAsync(Limit, token).GetAwaiter().GetResult());
                Assert.Equal(1, route.NativeCalls);
            }
            finally
            {
                write(target.Backend, target.Device);
            }
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ReadbackUnmapsExactlyTheSuccessfulSubresourcesOnFailureOrCancellation(bool cancel, bool staged)
    {
        var token = TestContext.Current.CancellationToken;
        var manager = CreateReadbackManager(out var renderLock, out _);
        var textures = (TextureManager)RuntimeHelpers.GetUninitializedObject(typeof(TextureManager));
        GC.SuppressFinalize(textures);
        using var lifetime = new CancellationTokenSource();
        SetField(textures, "disposeCts", lifetime);
        SetField(textures, "interfaceManager", manager);
        using var scope = renderLock.EnterScope();
        using var view = new NativeComObject(8);
        using var texture = new NativeComObject(11);
        using var device = new NativeComObject(41);
        using var context = new NativeComObject(87);
        using var staging = new NativeComObject(3);
        using var gate = new NativeComObject(7);
        using var cancellation = new CancellationTokenSource();
        var readable = staged ? staging.Address : texture.Address;
        var layouts = new List<(uint Mips, uint Slices)>();
        var copies = new List<string>();
        var samples = 4u;
        var attempts = new List<uint>();
        var unmaps = new List<uint>();
        var entered = 0;
        var left = 0;
        var invalid = false;
        var interrupt = true;
        var data = GC.AllocateArray<byte>(8, pinned: true);
        view.SetCallback(0, QueryReadbackResource(view));
        view.SetCallback(7, new GetOffscreenResource((nint _, out nint value) => value = texture.Acquire()));
        texture.SetCallback(0, QueryReadbackResource(texture));
        texture.SetCallback(3, new GetPulseDevice((nint _, out nint value) => value = device.Acquire()));
        texture.SetCallback(10, new GetPulseDescription((nint _, out D3D11_TEXTURE2D_DESC desc) => desc = new()
        {
            Width = 2,
            Height = 1,
            MipLevels = 2,
            ArraySize = 2,
            SampleDesc = new(samples, 0),
            Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
            CPUAccessFlags = staged ? 0u : (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
        }));
        device.SetCallback(5, new PipelineState.CreateTextureCallback((nint _, ref D3D11_TEXTURE2D_DESC desc, nint data, out nint result) =>
        {
            invalid |= entered != left + 1 || data != 0 || desc.Width != 2 || desc.Height != 1 ||
                       desc.Usage != D3D11_USAGE.D3D11_USAGE_STAGING || desc.CPUAccessFlags != (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
            layouts.Add((desc.MipLevels, desc.ArraySize));
            result = staging.Acquire();
            return 0;
        }));
        device.SetCallback(40, new GetOffscreenResource((nint _, out nint value) => value = context.Acquire()));
        context.SetCallback(0, QueryReadbackResource(gate));
        gate.SetMultithreadCallbacks(() => entered++, () => left++, _ => true, () => true);
        context.SetCallback(86, new GetReadbackPredicate((nint _, out nint predicate, out int value) =>
        {
            predicate = 0;
            value = 0;
        }));
        context.SetCallback(46, new CopyReadbackImage((_, dst, index, x, y, z, src, sourceIndex, box) =>
        {
            invalid |= entered != left + 1 || dst != staging.Address || src != texture.Address ||
                       index != 0 || sourceIndex != 0 || x != 0 || y != 0 || z != 0 || box != 0;
            copies.Add("first");
        }));
        context.SetCallback(47, new CopyReadbackResource((_, dst, src) =>
        {
            invalid |= entered != left + 1 || dst != staging.Address || src != texture.Address;
            copies.Add("all");
        }));
        context.SetCallback(14, new MapTexel((nint _, nint resource, uint index, D3D11_MAP type, uint _, out D3D11_MAPPED_SUBRESOURCE mapped) =>
        {
            invalid |= entered != left + 1 || resource != readable || type != D3D11_MAP.D3D11_MAP_READ;
            attempts.Add(index);
            mapped = new() { RowPitch = 8, DepthPitch = 8 };
            if (interrupt && index == 2)
            {
                if (!cancel)
                    return unchecked((int)0x80004005);
                cancellation.Cancel();
            }

            Unsafe.As<D3D11_MAPPED_SUBRESOURCE, nint>(ref mapped) = Marshal.UnsafeAddrOfPinnedArrayElement(data, 0);
            return 0;
        }));
        context.SetCallback(15, new UnmapTexel((_, resource, index) =>
        {
            invalid |= entered != left + 1 || resource != readable;
            unmaps.Add(index);
        }));

        using (var source = new ReadbackSource(view.Acquire()))
        {
            Assert.Throws<NotSupportedException>(() => textures.GetRawImageAsync(source, default, true, token).GetAwaiter().GetResult());
            Assert.Throws<NotSupportedException>(() => textures.GetRawImageAsync(source, new() { MakeOpaque = true }, true, token).GetAwaiter().GetResult());
            Assert.Throws<NotSupportedException>(() => textures.GetAllRawImagesAsync(source, true, token).GetAwaiter().GetResult());
            Assert.Equal(0, entered);

            samples = 1;
            var read = textures.GetAllRawImagesAsync(source, true, cancellation.Token);
            if (cancel)
                Assert.ThrowsAny<OperationCanceledException>(() => read.GetAwaiter().GetResult());
            else
                Assert.Throws<COMException>(() => read.GetAwaiter().GetResult());
            Assert.Equal(new uint[] { 0, 1, 2 }, attempts);
            Assert.Equal(cancel ? new uint[] { 0, 1, 2 } : new uint[] { 0, 1 }, unmaps);
            Assert.Equal((1, 1), (entered, left));
            Assert.Equal(1, staging.ReferenceCount);
            interrupt = false;
            attempts.Clear();
            unmaps.Clear();
            var retry = textures.GetAllRawImagesAsync(source, true, token);
            Assert.True(retry.IsCompletedSuccessfully, retry.Exception?.ToString());
            Assert.Equal(new uint[] { 0, 1, 2, 3 }, attempts);
            Assert.Equal(attempts, unmaps);
            Assert.Equal((2, 2), (entered, left));

            // Pixels alone cannot distinguish a one-image staging copy from copying the whole array.
            attempts.Clear();
            unmaps.Clear();
            var single = textures.GetRawImageAsync(source, default, true, token);
            Assert.True(single.IsCompletedSuccessfully, single.Exception?.ToString());
            Assert.Equal(0u, Assert.Single(attempts));
            Assert.Equal(attempts, unmaps);
            Assert.Equal((3, 3), (entered, left));
            Assert.Equal<(uint, uint)>(staged ? [(2, 2), (2, 2), (1, 1)] : [], layouts);
            Assert.Equal<string>(staged ? ["all", "all", "first"] : [], copies);
            Assert.False(invalid);
        }

        Assert.All(new[] { view, texture, device, context, gate, staging }, resource => Assert.Equal(1, resource.ReferenceCount));
        GC.KeepAlive(data);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, 0u)]
    [InlineData(false, 1u)]
    public void QueuedDuplicateRetainsMipZeroUnlessCanceledBeforeDeviceEntry(bool cancel, uint? firstMip)
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            fixture.Backend.Step();
            var device = ReadComPointer(fixture.Backend.Renderer, "device");
            var context = ReadComPointer(fixture.Backend.Renderer, "context");
            var manager = CreateReadbackManager(out var renderLock, out var queue);
            using var textures = new ViewportTextureFixture(device, manager);
            using var loader = new DynamicPriorityQueueLoader(1);
            SetField(textures.Textures, "dynamicPriorityTextureLoader", loader);
            using var bindings = new TextureBindings(fixture, textures.Textures.SimpleDrawer);
            using var cancellation = new CancellationTokenSource();
            var source = firstMip.HasValue ? CreateMipSource(device, context, firstMip) : textures.CreateSource();
            var duplicate = textures.Textures.CreateFromExistingTextureAsync(
                source, leaveWrapOpen: true, cancellationToken: cancellation.Token);
            source.Dispose();
            Assert.True(SpinWait.SpinUntil(() => !queue.IsEmpty || duplicate.IsCompleted, Limit));
            Assert.Single(queue);
            if (cancel)
                cancellation.Cancel();

            using var scope = renderLock.EnterScope();
            PresentationTestFixture.Drain(queue);
            if (cancel)
            {
                Assert.ThrowsAny<OperationCanceledException>(() => duplicate.WaitAsync(Limit, CancellationToken.None).GetAwaiter().GetResult());
                bindings.AssertRestored(0);
                return;
            }

            using var result = duplicate.WaitAsync(Limit).GetAwaiter().GetResult();
            bindings.AssertRestored(1);
            Assert.Equal((2, 1), (result.Width, result.Height));
            Assert.Equal(0x80634221u, textures.ReadPixel(result));
            Assert.Equal(firstMip.HasValue ? 0x80634221u : 0x0098BADCu, textures.ReadPixel(result, 1));
        });
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void ConversionOwnsOneIndependentSourceBeforeTheLoaderCanRun(bool cancel, bool leaveOpen)
    {
        var token = TestContext.Current.CancellationToken;
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var device = ReadComPointer(fixture.Backend.Renderer, "device");
            var context = ReadComPointer(fixture.Backend.Renderer, "context");
            var manager = CreateReadbackManager(out var renderLock, out var queue);
            using var textures = new ViewportTextureFixture(device, manager);
            using var loader = new DynamicPriorityQueueLoader(1);
            SetField(textures.Textures, "dynamicPriorityTextureLoader", loader);
            using var cancellation = new CancellationTokenSource();
            using var started = new ManualResetEventSlim();
            var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var busy = loader.LoadAsync(null, ct =>
            {
                started.Set();
                return release.Task.WaitAsync(Limit, ct);
            }, default);
            Assert.True(started.Wait(Limit));

            var source = CreateArraySource(device, context);
            source.ThrowOnDispose = !leaveOpen;
            var converted = textures.Textures.CreateFromExistingTextureAsync(
                source, new() { MakeOpaque = true }, leaveWrapOpen: leaveOpen, cancellationToken: cancellation.Token);
            var retained = Assert.Single(source.Shares);
            Assert.Equal(0, source.Disposals);
            if (leaveOpen)
                source.Dispose();
            if (cancel)
                cancellation.Cancel();
            release.SetResult(1);
            Assert.Equal(1, busy.WaitAsync(Limit).GetAwaiter().GetResult());

            if (cancel)
            {
                Assert.ThrowsAny<OperationCanceledException>(() => converted.WaitAsync(Limit, token).GetAwaiter().GetResult());
            }
            else
            {
                Assert.True(SpinWait.SpinUntil(() => !queue.IsEmpty || converted.IsCompleted, Limit));
                Assert.Single(queue);
                using var scope = renderLock.EnterScope();
                PresentationTestFixture.Drain(queue);
                using var result = converted.WaitAsync(Limit).GetAwaiter().GetResult();
                Assert.Equal(0xFF634221u, textures.ReadPixel(result));
            }

            Assert.Empty(queue);
            Assert.Equal(1, source.Disposals);
            Assert.True(SpinWait.SpinUntil(() => retained.Disposals == 1, Limit));
            Assert.Empty(retained.Shares);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConversionRejectedAfterLoaderRemovalReleasesItsShareAndHonorsOriginalOwnership(bool leaveOpen)
    {
        var textures = (TextureManager)RuntimeHelpers.GetUninitializedObject(typeof(TextureManager));
        GC.SuppressFinalize(textures);
        using var view = new NativeComObject(3);
        var source = new ReadbackSource(view.Acquire()) { ThrowOnDispose = !leaveOpen };
        await Assert.ThrowsAsync<ObjectDisposedException>(() => textures.CreateFromExistingTextureAsync(
            source, leaveWrapOpen: leaveOpen, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(1, Assert.Single(source.Shares).Disposals);
        Assert.Equal(leaveOpen ? 0 : 1, source.Disposals);
        if (leaveOpen)
            source.Dispose();
        Assert.Equal(1, view.ReferenceCount);
    }

    [Fact]
    public void ModifiedReadResumingAfterShutdownCannotAllocateOrQueueConversion()
    {
        var token = TestContext.Current.CancellationToken;
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var device = ReadComPointer(fixture.Backend.Renderer, "device");
            var context = ReadComPointer(fixture.Backend.Renderer, "context");
            var manager = CreateReadbackManager(out _, out var queue);
            using var textures = new ViewportTextureFixture(device, manager);
            using var source = CreateArraySource(device, context);
            using var acquired = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            var resumed = false;
            source.OnShare = () =>
            {
                acquired.Set();
                resumed = resume.Wait(Limit);
            };

            var read = Task.Run(() => textures.Textures.GetRawImageAsync(source, new() { MakeOpaque = true }, true, token), token);
            try
            {
                Assert.True(acquired.Wait(Limit));
                // The fixture normally borrows the device. Give the service its own reference for shutdown.
                Marshal.AddRef(device);
                var shutdown = ((IInternalAsyncDisposableService)textures.Textures).DisposeServiceAsync();
                shutdown.WaitAsync(Limit).GetAwaiter().GetResult();
                Assert.Equal(nint.Zero, ReadComPointer(textures.Textures, "device"));
                Assert.Throws<ObjectDisposedException>(() => textures.Textures.SimpleDrawer);
            }
            finally
            {
                resume.Set();
            }

            Assert.ThrowsAny<OperationCanceledException>(() => read.WaitAsync(Limit, token).GetAwaiter().GetResult());
            Assert.True(resumed);
            Assert.Empty(queue);
            Assert.Equal(1, Assert.Single(source.Shares).Disposals);
            Assert.Equal(0, source.Disposals);
        });
    }

    private static GetDeviceCallback QueryReadbackResource(NativeComObject resource) => (nint _, nint _, out nint value) =>
    {
        value = resource.Acquire();
        return 0;
    };

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void FlushTestContext(nint context);

    // These WARP fixtures never issue a native DXGI Present. Submit the test copy before polling.
    private static void DrainReadbackPolls(InterfaceManager manager, Lock renderLock, Task read)
    {
        var context = ReadComPointer(manager.Backend!.Renderer, "context");
        ComMethod<FlushTestContext>(context, 111)(context);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            using var scope = renderLock.EnterScope();
            var batch = manager.OptionalRenderQueue.BeginPhase(OptionalRenderQueue.Phase.Before);
            return read.IsCompleted || !batch.TryRunNext();
        }, Limit));
    }

    private static InterfaceManager CreateReadbackManager(out Lock renderLock, out ConcurrentQueue<Action> queue)
    {
        var manager = (InterfaceManager)RuntimeHelpers.GetUninitializedObject(typeof(InterfaceManager));
        GC.SuppressFinalize(manager);
        SetField(manager, "renderDalamudLock", renderLock = new Lock());
        SetField(manager, "runBeforeImGuiRender", queue = new ConcurrentQueue<Action>());
        return manager;
    }

    private static ReadbackSource CreateArraySource(nint device, nint context) => CreateMipSource(device, context, null);

    private static ReadbackSource CreateMipSource(nint device, nint context, uint? firstMip)
    {
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = 2,
            Height = 1,
            ArraySize = firstMip.HasValue ? 1u : 2u,
            MipLevels = 2,
            Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
            SampleDesc = new(1, 0),
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
        };
        Marshal.ThrowExceptionForHR(ComMethod<PipelineState.CreateTextureCallback>(device, 5)(device, ref desc, 0, out var texture));
        try
        {
            var upload = ComMethod<UploadImage>(context, 48);
            uint[] pixels = [0x80634221u, 0x0098BADCu, 0xFF010203u, 0xFF040506u, 0xFF070809u, 0xFF070809u];
            if (firstMip.HasValue)
                pixels[1] = pixels[0]; // Downscaling mip 0 must preserve its solid color.
            using var pin = pixels.AsMemory().Pin();
            upload(context, texture, 0, 0, Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0), 8, 8);
            upload(context, texture, 1, 0, Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 2), 4, 4);
            if (firstMip is { } mip)
            {
                var srv = new D3D11_SHADER_RESOURCE_VIEW_DESC
                {
                    Format = desc.Format,
                    ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D,
                };
                srv.Texture2D.MostDetailedMip = mip;
                srv.Texture2D.MipLevels = desc.MipLevels - mip;
                Marshal.ThrowExceptionForHR(ComMethod<CreateMipView>(device, 7)(device, texture, srv, out var mipView));
                return new(mipView);
            }

            upload(context, texture, 2, 0, Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 3), 8, 8);
            upload(context, texture, 3, 0, Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 5), 4, 4);
            Marshal.ThrowExceptionForHR(ComMethod<PipelineState.CreateViewCallback>(device, 7)(device, texture, 0, out var view));
            return new(view);
        }
        finally
        {
            Marshal.Release(texture);
        }
    }

    /// <summary>Releases immediately so any access to an expired source is observable.</summary>
    private sealed class ReadbackSource(nint view) : IDalamudTextureWrap
    {
        private int disposals;

        public int Width => 2;

        public int Height => 1;

        public ImTextureID Handle => this.Disposals == 0 ? new(view) : throw new ObjectDisposedException(nameof(ReadbackSource));

        public List<ReadbackSource> Shares { get; } = [];

        public Action? OnShare { get; set; }

        public bool ThrowOnDispose { get; set; }

        public int Disposals => Volatile.Read(ref this.disposals);

        public IDalamudTextureWrap CreateWrapSharingLowLevelResource()
        {
            Marshal.AddRef((nint)this.Handle.Handle);
            var shared = new ReadbackSource(view);
            this.Shares.Add(shared);
            this.OnShare?.Invoke();
            return shared;
        }

        public void Dispose()
        {
            if (Interlocked.Increment(ref this.disposals) == 1)
                Marshal.Release(view);
            if (this.ThrowOnDispose)
                throw new InvalidOperationException("Conversion input disposal failed.");
        }

        public override string ToString() => this.Handle.Handle.ToString("X");
    }
}
