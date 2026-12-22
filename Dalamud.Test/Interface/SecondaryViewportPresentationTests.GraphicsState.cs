using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiBackend.Renderers;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Utility;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using Xunit;

namespace Dalamud.Test.Interface;

public partial class SecondaryViewportPresentationTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    public void CallbackResetResumesTheCurrentPassOnItsOwnTarget(bool capture, bool secondary, bool reset)
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            SetField(backend, "forceGameThreadCallbackCapture", capture);
            backend.Step();
            backend.Step();
            var device = ReadComPointer(backend.Renderer, "device");
            var context = ReadComPointer(backend.Renderer, "context");
            using var predicate = new RenderingPredicate(device, context);
            using var source = new SampledOutput(device, context);
            var calls = 0;
            nint texture = 0;
            Exception? failure = null;
            DrawCallback change = (_, _) => failure = Record.Exception(() =>
            {
                calls++;
                predicate.AssertBound(false);
                texture = AcquireBoundTexture(context);
                fixture.ClearBoundTarget(Vector4.Zero);
                ComMethod<RemoveTargets>(context, 33)(context, 0, 0, 0);
                source.BindOutput();
                predicate.Bind();
            });
            DrawCallback inspect = (_, _) => failure ??= Record.Exception(() =>
            {
                calls++;
                predicate.AssertBound(!reset);
                source.AssertOutput(!reset);
                predicate.Unbind();
                // Observe the actual target before the secondary Present or layer composite.
                Assert.Equal(reset ? 0xff0000ffu : 0u, ReadRgbaPixel(device, context, texture, 2, 2));
                predicate.Bind();
            });
            backend.BuildUi += () =>
            {
                var viewport = secondary ? ImGui.GetPlatformIO().Viewports[1] : ImGui.GetMainViewport();
                var list = ImGui.GetForegroundDrawList(viewport);
                AddCallback(NativeAddress(list), Marshal.GetFunctionPointerForDelegate(change), 1);
                if (reset)
                    AddCallback(NativeAddress(list), (nint)ImDrawCallbackEnum.ResetRenderState, 0);
                list.AddImage(source.Handle, viewport.Pos, viewport.Pos + new Vector2(16));
                AddCallback(NativeAddress(list), Marshal.GetFunctionPointerForDelegate(inspect), 2);
            };

            try
            {
                backend.Step();
                backend.Render();
                Assert.Null(failure);
                Assert.Equal(2, calls);
                predicate.AssertBound(false);
                source.AssertOutput(false);
            }
            finally
            {
                if (texture != 0)
                    Marshal.Release(texture);
                GC.KeepAlive(change);
                GC.KeepAlive(inspect);
            }
        });
    }

    [Theory]
    [InlineData(false, 1.5f, 0)]
    [InlineData(true, 1.5f, 0)]
    [InlineData(true, 0.05f, 0)]
    [InlineData(true, 8f, 240)]
    public void BlurScissorMatchesUnclippedPixelsAndRestoresTheFullTarget(bool secondary, float strength, int inset)
    {
        RunOnOwner(() =>
        {
            var offset = new Vector2(inset);
            var secondarySize = new Vector2(121, 81) + (2 * offset);
            using var fixture = new BackendFixture(secondarySize: secondarySize);
            var backend = fixture.Backend;
            backend.Step();
            backend.Step();
            using var pipeline = fixture.BindPipelineState(1, 2);
            var device = ReadComPointer(backend.Renderer, "device");
            var context = ReadComPointer(backend.Renderer, "context");
            var viewport = secondary ? ImGui.GetPlatformIO().Viewports[1] : ImGui.GetMainViewport();
            var width = (int)viewport.Size.X;
            var height = (int)viewport.Size.Y;
            if (secondary)
            {
                Assert.NotEqual(ImGui.GetMainViewport().Pos, viewport.Pos);
                Assert.Equal(secondarySize, viewport.Size);
            }

            var masks = GC.AllocateArray<BlurCallbackData>(2, pinned: true);
            masks[0] = new() { Rounding = 5, BlurStrength = strength, NoiseOpacity = 0.2f };
            masks[1] = new() { LuminosityColor = Vector4.One, TintColor = new Vector4(0, 1, 0, 0.5f) };
            var frames = new List<int[]>();
            var fullCopy = true;
            var checkScratch = false;
            Exception? failure = null;
            DrawCallback prime = (_, _) => fixture.ClearBoundTarget(new Vector4(1, 0, 1, 1));
            DrawCallback clear = (_, _) => fixture.ClearBoundTarget(Vector4.Zero);
            DrawCallback capture = (_, _) => failure ??= Record.Exception(() =>
            {
                var texture = AcquireBoundTexture(context);
                try
                {
                    var box = new D3D11_BOX { right = (uint)width, bottom = (uint)height, back = 1 };
                    ComMethod<CopyTexel>(context, 46)(context, ScratchTexture("Capture"), 0, 0, 0, 0, texture, 0, box);
                }
                finally
                {
                    Marshal.Release(texture);
                }
            });
            DrawCallback inspect = (_, _) => failure ??= Record.Exception(() =>
            {
                Assert.Equal(new RECT(0, 0, width, height), pipeline.GetSingleScissor());
                var texture = AcquireBoundTexture(context);
                try
                {
                    if (checkScratch && frames.Count == 0)
                        CheckScratchWrites(texture);
                    frames.Add(ReadRgbaPixels(device, context, texture, 0, 0, width, height));
                }
                finally
                {
                    Marshal.Release(texture);
                }

                // A fully offscreen blur must still restore the full scissor before the next callback.
                pipeline.SetScissorRects(new RECT(1, 1, 2, 2));
            });
            backend.BuildUi += () =>
            {
                var list = ImGui.GetForegroundDrawList(viewport);
                // Seed the entire scratch set with magenta before drawing the actual scene.
                AddCallback(NativeAddress(list), Marshal.GetFunctionPointerForDelegate(prime), 0);
                AddCallback(NativeAddress(list), (nint)CustomImDrawCallbackEnum.Blur, Marshal.UnsafeAddrOfPinnedArrayElement(masks, 0));
                AddCallback(NativeAddress(list), Marshal.GetFunctionPointerForDelegate(clear), 0);
                var origin = viewport.Pos + offset;
                list.AddRectFilled(origin + new Vector2(16, 18), origin + new Vector2(25, 26), 0xff00ff00);
                Blur(offset + new Vector2(10.25f, 12.25f), offset + new Vector2(30.75f, 32.75f), 0);
                list.AddRectFilled(origin + new Vector2(8, 10), origin + new Vector2(18, 20), 0xff0000ff);
                Blur(new(-4, -3), offset + new Vector2(21.25f, 24.75f), 1);
                Blur(offset + new Vector2(24.75f, 26.25f), viewport.Size + new Vector2(5), 0);
                Blur(new(width + 2, 0), new(width + 20, height), 1);

                void Blur(Vector2 min, Vector2 max, int index)
                {
                    if (fullCopy)
                        AddCallback(NativeAddress(list), Marshal.GetFunctionPointerForDelegate(capture), 0);
                    list.PushClipRect(viewport.Pos + min, viewport.Pos + max, false);
                    AddCallback(NativeAddress(list), (nint)CustomImDrawCallbackEnum.Blur, Marshal.UnsafeAddrOfPinnedArrayElement(masks, index));
                    list.PopClipRect();
                    AddCallback(NativeAddress(list), Marshal.GetFunctionPointerForDelegate(inspect), 0);
                }
            };

            // The reference refreshes the entire capture before every blur and disables all six scissors.
            var original = ReadComPointer(backend.Renderer, "rasterizerState");
            ComMethod<GetRasterizerDesc>(original, 7)(original, out var desc);
            Assert.True(desc.ScissorEnable);
            desc.ScissorEnable = false;
            int[][] expected;
            Marshal.ThrowExceptionForHR(ComMethod<CreateRasterizer>(device, 22)(device, in desc, out var reference));
            try
            {
                expected = RenderWith("rasterizerState", reference);
            }
            finally
            {
                Marshal.Release(reference);
            }

            var start = (inset * width) + inset;
            Assert.Equal(0, expected[0][start + (12 * width) + 10]);
            Assert.InRange((uint)expected[0][start + (22 * width) + 10] >> 24, 1u, 254u);
            Assert.Equal(255u, (uint)expected[0][start + (22 * width) + 20] >> 24);
            Assert.NotEqual(expected[0][0], expected[1][0]);
            Assert.NotEqual(expected[1][^1], expected[2][^1]);
            Assert.Equal(expected[2], expected[3]);
            fullCopy = false;
            checkScratch = true;
            var actual = Render();
            checkScratch = false;
            for (var i = 0; i < expected.Length; i++)
                Assert.Equal(expected[i], actual[i]);

            // The unmasked upsampler writes opaque pixels, exposing the actual pass-six scissor.
            var unmasked = RenderWith("kawaseUpsampleCompositePixelShader", ReadComPointer(backend.Renderer, "kawaseUpsamplePixelShader"));
            Assert.Equal(529, unmasked[0].Length - unmasked[0].AsSpan().Count(0));
            Assert.Equal(unmasked[2], unmasked[3]);

            GC.KeepAlive(masks);
            GC.KeepAlive(prime);
            GC.KeepAlive(clear);
            GC.KeepAlive(capture);
            GC.KeepAlive(inspect);

            nint ScratchTexture(string name)
            {
                var scratch = typeof(Dx11Renderer).GetField("blurScratch", PrivateInstance)!.GetValue(backend.Renderer)!;
                var surface = scratch.GetType().GetProperty(name)!.GetValue(scratch)!;
                return NativeAddress((ComPtr<ID3D11Texture2D>)surface.GetType().GetField("Texture")!.GetValue(surface)!);
            }

            void CheckScratchWrites(nint texture)
            {
                ComMethod<GetBlurTargetDesc>(texture, 10)(texture, out var target);
                var composite = new RECT(inset + 9, inset + 11, inset + 32, inset + 34);
                var regions = Dx11Renderer.GetBlurRegions(new RECT(0, 0, width, height), composite, strength, target);
                Check("Capture", 1, regions.Source);
                Check("Half", 2, regions.DownHalf);
                Check("Quarter", 4, regions.DownQuarter);
                Check("Eighth", 8, regions.Eighth);

                // The upsample writes stay inside the earlier downsample rectangles.
                void Check(string name, int scale, RECT bounds)
                {
                    const int magenta = unchecked((int)0xffff00ff);
                    var stride = width / scale;
                    var pixels = ReadRgbaPixels(device, context, ScratchTexture(name), 0, 0, stride, height / scale);
                    var area = (bounds.right - bounds.left) * (bounds.bottom - bounds.top);
                    Assert.True(area < pixels.Length);
                    Assert.Equal(area, pixels.Length - pixels.AsSpan().Count(magenta));
                    Assert.NotEqual(magenta, pixels[(bounds.top * stride) + bounds.left]);
                    Assert.NotEqual(magenta, pixels[((bounds.bottom - 1) * stride) + bounds.right - 1]);
                }
            }

            int[][] RenderWith(string field, nint replacement)
            {
                var saved = ReadComPointer(backend.Renderer, field);
                var set = PointerWriter(typeof(Dx11Renderer), field);
                try
                {
                    set(backend.Renderer, replacement);
                    return Render();
                }
                finally
                {
                    set(backend.Renderer, saved);
                }
            }

            int[][] Render()
            {
                frames.Clear();
                backend.Step();
                backend.Render();
                Assert.Null(failure);
                pipeline.AssertRestored();
                Assert.Equal(4, frames.Count);
                return frames.ToArray();
            }
        });
    }

    [Fact]
    public void SecondCaptureLayerClearsEvenWhenTheFirstLeavesAPredicate()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            var backend = fixture.Backend;
            SetField(backend, "forceGameThreadCallbackCapture", true);
            var device = ReadComPointer(backend.Renderer, "device");
            var context = ReadComPointer(backend.Renderer, "context");
            using var predicate = new RenderingPredicate(device, context);
            var blur = GC.AllocateArray<BlurCallbackData>(1, pinned: true);
            var calls = 0;
            Exception? failure = null;
            DrawCallback suppress = (_, _) => predicate.Bind();
            DrawCallback inspect = (_, _) => failure ??= Record.Exception(() =>
            {
                calls++;
                predicate.AssertBound(false);
                var texture = AcquireBoundTexture(context);
                try
                {
                    Assert.Equal(0u, ReadRgbaPixel(device, context, texture, 2, 2));
                }
                finally
                {
                    Marshal.Release(texture);
                }

                // Prime the layer with opaque pixels that a suppressed clear would leave behind.
                fixture.ClearBoundTarget(Vector4.One);
            });
            backend.BuildUi += () =>
            {
                var list = NativeAddress(ImGui.GetForegroundDrawList(ImGui.GetMainViewport()));
                AddCallback(list, Marshal.GetFunctionPointerForDelegate(suppress), 1);
                AddCallback(list, (nint)CustomImDrawCallbackEnum.Blur, Marshal.UnsafeAddrOfPinnedArrayElement(blur, 0));
                AddCallback(list, Marshal.GetFunctionPointerForDelegate(inspect), 2);
            };
            backend.Step();
            backend.Step();
            Assert.Null(failure);
            Assert.Equal(2, calls);
            predicate.AssertBound(false);
            GC.KeepAlive(blur);
            GC.KeepAlive(suppress);
            GC.KeepAlive(inspect);
        });
    }

    [Fact]
    public void NestedOffscreenDrawResumesTheMainPassAndRestoresEachCallersInputs()
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var events = new GameReShadeFixture(target, route);
            using var offscreen = new OffscreenFixture(target.Backend);
            using var source = new SampledOutput(target.Device, target.Context);
            using var predicate = new RenderingPredicate(target.Device, target.Context);
            using var pipeline = target.BindPipelineState();
            var calls = 0;
            Exception? failure = null;
            DrawCallback nested = (_, _) => failure ??= Record.Exception(() =>
            {
                calls++;
                predicate.AssertBound(false);
                offscreen.Draw();
                offscreen.AssertPixels();
                // Replacing the caller's shader inputs as a compute output unbinds both.
                source.BindOutput();
                source.AssertOutput(true);
            });
            target.Backend.BuildUi += () =>
            {
                // OffscreenFixture's foreground image must still reach the game after this callback.
                var list = ImGui.GetBackgroundDrawList(ImGui.GetMainViewport());
                AddCallback(NativeAddress(list), Marshal.GetFunctionPointerForDelegate(nested), 1);
            };
            route.BeforeNative += () =>
            {
                AssertRestored(0);
                predicate.Bind(1);
                events.Dispatch();
                AssertRestored(1);
                predicate.Unbind();
            };

            source.BindInputs();
            for (var i = 1; i <= 2; ++i)
            {
                target.ClearGameTarget(Vector4.Zero);
                predicate.Bind();
                route.Present();
                Assert.Null(failure);
                Assert.Equal(i, calls);
                Assert.True(events.Admission.IsActive);
                Assert.Equal(0x80000080u, ReadRgbaPixel(target.Device, target.Context, target.Texture, 20, 20));
            }

            GC.KeepAlive(nested);

            void AssertRestored(int value)
            {
                pipeline.AssertRestored();
                predicate.AssertBound(true, value);
                source.AssertInputs();
                source.AssertOutput(false);
            }
        });
    }

    [Theory]
    [InlineData(0x80634221u)]
    [InlineData(0x0098badcu)]
    public void ConversionAndCopiesSuspendPredicationAndPreserveComputeOutputsAndCounters(uint pixel)
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture();
            using var route = new GameRouteFixture(target);
            using var textures = new ViewportTextureFixture(target.Device, route.Manager);
            using var source = new SampledOutput(target.Device, target.Context, pixel);
            using var predicate = new RenderingPredicate(target.Device, target.Context);
            var counter = CreateCounter(target.Device);
            try
            {
                ComMethod<BindComputeOutput>(target.Context, 68)(target.Context, 6, 1, counter, 7);
                source.BindOutput();
                target.ClearGameTarget(new Vector4(0, 1, 0, 0.5f));
                predicate.Bind();
                var task = route.Manager.RunBeforeImGuiRender(() =>
                {
                    foreach (var opaque in new[] { false, true })
                    {
                        // Cropping forces conversion to unbind the UAV before sampling, even when preserving alpha.
                        var read = textures.Textures.GetRawImageAsync(
                            source, new() { Uv0 = new(0.25f, 0), Uv1 = new(0.75f, 1), NewWidth = 1, MakeOpaque = opaque }, leaveWrapOpen: true);
                        var rgba = BitConverter.ToUInt32(read.WaitAsync(Limit).GetAwaiter().GetResult().RawData);
                        Assert.Equal(opaque ? pixel | 0xff000000u : pixel, rgba);
                        predicate.AssertBound(true);
                        source.AssertOutput(true);
                        AssertView(target.Context, 106, 6, counter);
                    }

                    Assert.Equal(pixel, textures.ReadPixel(source));
                    var viewport = textures.Copy(target.Backend, ImGui.GetMainViewport().ID, keepTransparency: false);
                    Assert.Equal(0xff00ff00u, textures.ReadPixel(viewport));
                    predicate.AssertBound(true);
                    source.AssertOutput(true);
                    AssertView(target.Context, 106, 6, counter);
                });
                route.Present();
                task.WaitAsync(Limit).GetAwaiter().GetResult();
                predicate.AssertBound(true);
                predicate.Unbind();
                Assert.Equal(7, ReadCounter(target.Device, target.Context, counter));
            }
            finally
            {
                ComMethod<BindComputeOutput>(target.Context, 68)(target.Context, 6, 1, 0, uint.MaxValue);
                Marshal.Release(counter);
            }
        });
    }

    [Fact]
    public void TextureDuplicatesUseExpectedDrawCountsAndKeepIndependentPixelsUnderPredication()
    {
        RunOnOwner(() =>
        {
            using var target = new GameTargetFixture(createBackend: false);
            var context = target.Context;
            var manager = CreateReadbackManager(out var renderLock, out var queue);
            using var textures = new ViewportTextureFixture(target.Device, manager);
            using var loader = new DynamicPriorityQueueLoader(1);
            SetField(textures.Textures, "dynamicPriorityTextureLoader", loader);
            using var pipeline = target.BindPipelineState(1, 2);
            using var predicate = new RenderingPredicate(target.Device, context);
            var desc = new D3D11_QUERY_DESC { Query = D3D11_QUERY.D3D11_QUERY_PIPELINE_STATISTICS };
            Marshal.ThrowExceptionForHR(ComMethod<CreateQuery>(target.Device, 24)(target.Device, desc, out var query));
            try
            {
                Check(default, 0);
                Check(new() { Uv1 = Vector2.One, NewWidth = 1, NewHeight = 1 }, 0);
                // A same-size crop has identical pixels here, but still needs the two conversion triangles.
                var crop = new TextureModificationArgs { Uv0 = new(0.25f, 0), Uv1 = new(0.75f, 1), NewWidth = 1 };
                Check(crop, 2);
                Check(new() { MakeOpaque = true }, 2);
                Check(crop with { MakeOpaque = true }, 2);
                textures.WithoutOpaqueShader(() =>
                {
                    // Only the optional shader needs setup again. Simulate a device rejecting it.
                    using var device = new BackendConstructionTests.NativeComObject(16);
                    var attempts = 0;
                    device.SetCallback(15, new CreateOffscreenShader((nint _, nint _, nuint _, nint _, out nint value) =>
                    {
                        attempts++;
                        value = 0;
                        return unchecked((int)0x80004005);
                    }));
                    var drawer = textures.Textures.SimpleDrawer;
                    drawer.GetType().GetMethod("Setup")!.Invoke(drawer, [device.Address]);
                    Assert.Equal(1, attempts);
                    Check(crop, 2);
                    Check(crop with { MakeOpaque = true }, 4);
                });
            }
            finally
            {
                Marshal.Release(query);
            }

            void Check(TextureModificationArgs args, ulong expectedPrimitives)
            {
                const uint pixel = 0x0098badcu;
                using var source = new SampledOutput(target.Device, context, pixel);
                var duplicate = textures.Textures.CreateFromExistingTextureAsync(source, args, leaveWrapOpen: true);
                Assert.True(SpinWait.SpinUntil(() => !queue.IsEmpty || duplicate.IsCompleted, Limit));
                Assert.Single(queue);
                using var scope = renderLock.EnterScope();
                source.BindOutput();
                predicate.Bind();
                ComMethod<IssueQuery>(context, 27)(context, query);
                PresentationTestFixture.Drain(queue);
                ComMethod<IssueQuery>(context, 28)(context, query);
                using var result = duplicate.WaitAsync(Limit).GetAwaiter().GetResult();
                predicate.AssertBound(true);
                source.AssertOutput(true);
                pipeline.AssertRestored();
                predicate.Unbind();

                var getData = ComMethod<GetPipelineStatistics>(context, 29);
                var stats = default(D3D11_QUERY_DATA_PIPELINE_STATISTICS);
                Assert.True(SpinWait.SpinUntil(() =>
                {
                    var status = getData(context, query, out stats, (uint)Unsafe.SizeOf<D3D11_QUERY_DATA_PIPELINE_STATISTICS>(), 0);
                    Marshal.ThrowExceptionForHR(status);
                    return status == 0;
                }, Limit));
                Assert.Equal(expectedPrimitives, stats.IAPrimitives);

                source.Clear(Vector4.One);
                Assert.Equal(uint.MaxValue, textures.ReadPixel(source));
                Assert.Equal(args.MakeOpaque ? pixel | 0xff000000u : pixel, textures.ReadPixel(result));
            }
        });
    }

    [Fact]
    public void EmptyAndIndexedOffscreenDrawsRestorePredicationAfterClearing()
    {
        RunOnOwner(() =>
        {
            using var fixture = new BackendFixture();
            using var offscreen = new OffscreenFixture(fixture);
            using var predicate = new RenderingPredicate(offscreen.Device, offscreen.Context);
            fixture.Backend.Step();
            predicate.Bind();
            offscreen.Draw();
            predicate.AssertBound(true);
            predicate.Unbind();
            offscreen.AssertPixels();
            predicate.Bind();
            offscreen.Texture.Draw(default(ImDrawDataPtr));
            predicate.AssertBound(true);
            predicate.Unbind();
            Assert.Equal(0x8000ff00u, offscreen.ReadPixel(20, 20));
        });
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GetBlurTargetDesc(nint texture, out D3D11_TEXTURE2D_DESC description);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GetRasterizerDesc(nint state, out D3D11_RASTERIZER_DESC description);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateRasterizer(nint device, in D3D11_RASTERIZER_DESC description, out nint state);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void RemoveTargets(nint context, uint count, nint views, nint depth);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void ReadTarget(nint context, uint count, out nint target, nint depth);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void UploadPixel(nint context, nint texture, uint index, nint box, in uint pixel, uint pitch, uint depth);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void BindComputeOutput(nint context, uint slot, uint count, in nint view, in uint initial);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void BindInput(nint context, uint slot, uint count, in nint view);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void ReadView(nint context, uint slot, uint count, out nint view);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateCounterView(nint device, nint buffer, in D3D11_UNORDERED_ACCESS_VIEW_DESC desc, out nint view);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void CopyCounter(nint context, nint buffer, uint offset, nint view);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateQuery(nint device, in D3D11_QUERY_DESC desc, out nint query);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void IssueQuery(nint context, nint query);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetPipelineStatistics(nint context, nint query, out D3D11_QUERY_DATA_PIPELINE_STATISTICS data, uint size, uint flags);

    private static nint AcquireBoundTexture(nint context)
    {
        ComMethod<ReadTarget>(context, 89)(context, 1, out var target, 0);
        Assert.NotEqual(0, target);
        ComMethod<GetOffscreenResource>(target, 7)(target, out var texture);
        Marshal.Release(target);
        return texture;
    }

    private static void AssertView(nint context, int getter, uint slot, nint expected)
    {
        ComMethod<ReadView>(context, getter)(context, slot, 1, out var view);
        if (view != 0)
            Marshal.Release(view);
        Assert.Equal(expected, view);
    }

    private static nint CreateCounter(nint device)
    {
        var desc = new D3D11_BUFFER_DESC
        {
            ByteWidth = 64,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_UNORDERED_ACCESS,
            MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,
            StructureByteStride = 4,
        };
        Marshal.ThrowExceptionForHR(ComMethod<CreateConstantBuffer>(device, 3)(device, ref desc, 0, out var buffer));
        try
        {
            var view = new D3D11_UNORDERED_ACCESS_VIEW_DESC { ViewDimension = D3D11_UAV_DIMENSION.D3D11_UAV_DIMENSION_BUFFER };
            view.Buffer.NumElements = 16;
            view.Buffer.Flags = (uint)D3D11_BUFFER_UAV_FLAG.D3D11_BUFFER_UAV_FLAG_COUNTER;
            Marshal.ThrowExceptionForHR(ComMethod<CreateCounterView>(device, 8)(device, buffer, view, out var counter));
            return counter;
        }
        finally
        {
            Marshal.Release(buffer);
        }
    }

    private static int ReadCounter(nint device, nint context, nint counter)
    {
        var desc = new D3D11_BUFFER_DESC
        {
            ByteWidth = 4,
            Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
        };
        Marshal.ThrowExceptionForHR(ComMethod<CreateConstantBuffer>(device, 3)(device, ref desc, 0, out var staging));
        try
        {
            ComMethod<CopyCounter>(context, 49)(context, staging, 0, counter);
            Marshal.ThrowExceptionForHR(ComMethod<MapTexel>(context, 14)(context, staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, out var mapped));
            try
            {
                return Marshal.ReadInt32(Unsafe.As<D3D11_MAPPED_SUBRESOURCE, nint>(ref mapped));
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

    private sealed class RenderingPredicate : IDisposable
    {
        private readonly nint context;
        private readonly nint predicate;

        public RenderingPredicate(nint device, nint context)
        {
            this.context = context;
            var desc = new D3D11_QUERY_DESC { Query = D3D11_QUERY.D3D11_QUERY_OCCLUSION_PREDICATE };
            Marshal.ThrowExceptionForHR(ComMethod<CreateQuery>(device, 25)(device, desc, out this.predicate));
            // No geometry passes the query. A predicate value of zero suppresses the following commands.
            ComMethod<IssueQuery>(context, 27)(context, this.predicate);
            ComMethod<IssueQuery>(context, 28)(context, this.predicate);
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void SetPredicate(nint context, nint predicate, int value);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void GetPredicate(nint context, out nint predicate, out int value);

        public void Bind(int value = 0) => ComMethod<SetPredicate>(this.context, 30)(this.context, this.predicate, value);

        public void Unbind() => ComMethod<SetPredicate>(this.context, 30)(this.context, 0, 0);

        public void AssertBound(bool bound, int expected = 0)
        {
            ComMethod<GetPredicate>(this.context, 86)(this.context, out var actual, out var value);
            if (actual != 0)
                Marshal.Release(actual);
            Assert.Equal(bound ? this.predicate : 0, actual);
            Assert.Equal(expected, value);
        }

        public void Dispose()
        {
            this.Unbind();
            Marshal.Release(this.predicate);
        }
    }

    private sealed class SampledOutput : IDalamudTextureWrap
    {
        private readonly nint context;
        private readonly nint input;
        private readonly nint output;

        public SampledOutput(nint device, nint context, uint pixel = 0xff0000ff)
        {
            this.context = context;
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = 1,
                Height = 1,
                ArraySize = 1,
                MipLevels = 1,
                Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
                SampleDesc = new(1, 0),
                BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_FLAG.D3D11_BIND_UNORDERED_ACCESS),
            };
            Marshal.ThrowExceptionForHR(ComMethod<PipelineState.CreateTextureCallback>(device, 5)(device, ref desc, 0, out var texture));
            try
            {
                ComMethod<UploadPixel>(context, 48)(context, texture, 0, 0, pixel, 4, 4);
                Marshal.ThrowExceptionForHR(ComMethod<PipelineState.CreateViewCallback>(device, 7)(device, texture, 0, out this.input));
                Marshal.ThrowExceptionForHR(ComMethod<PipelineState.CreateViewCallback>(device, 8)(device, texture, 0, out this.output));
            }
            finally
            {
                Marshal.Release(texture);
            }
        }

        public ImTextureID Handle => new(this.input);

        public int Width => 1;

        public int Height => 1;

        public void BindInputs()
        {
            ComMethod<BindInput>(this.context, 8)(this.context, 5, 1, this.input);
            ComMethod<BindInput>(this.context, 67)(this.context, 5, 1, this.input);
        }

        public void AssertInputs()
        {
            AssertView(this.context, 73, 5, this.input);
            AssertView(this.context, 105, 5, this.input);
        }

        public void BindOutput() => ComMethod<BindComputeOutput>(this.context, 68)(this.context, 3, 1, this.output, uint.MaxValue);

        public void AssertOutput(bool bound) => AssertView(this.context, 106, 3, bound ? this.output : 0);

        public void Clear(Vector4 color) => ComMethod<ClearOffscreen>(this.context, 52)(this.context, this.output, ref color);

        public void Dispose()
        {
            ComMethod<BindComputeOutput>(this.context, 68)(this.context, 3, 1, 0, uint.MaxValue);
            ComMethod<BindInput>(this.context, 8)(this.context, 5, 1, 0);
            ComMethod<BindInput>(this.context, 67)(this.context, 5, 1, 0);
            Marshal.Release(this.input);
            Marshal.Release(this.output);
        }
    }
}
