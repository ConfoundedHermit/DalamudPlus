using System;
using System.IO;

using Dalamud.Configuration;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;

using Xunit;

namespace Dalamud.Test.Game.Text.SeStringHandling
{
    public class SeStringTests
    {
        private class MockConfig : IPluginConfiguration, IEquatable<MockConfig>
        {
            public int Version { get; set; }
            
            public required SeString Text { get; init; }

            public bool Equals(MockConfig? other)
            {
                if (ReferenceEquals(null, other)) return false;
                if (ReferenceEquals(this, other)) return true;
                return Version == other.Version && Equals(Text.TextValue, other.Text.TextValue);
            }

            public override bool Equals(object? obj)
            {
                return Equals(obj as MockConfig);
            }

            public override int GetHashCode()
            {
                return HashCode.Combine(Text);
            }

            public static bool operator ==(MockConfig left, MockConfig right)
            {
                return Equals(left, right);
            }

            public static bool operator !=(MockConfig left, MockConfig right)
            {
                return !Equals(left, right);
            }
        }
        
        // Dalamud#779
        [Fact]
        public void TestConfigSerializable()
        {
            var builder = new SeStringBuilder();
            var seString = builder.AddText("Some text").Build();
            var config = new MockConfig { Text = seString };
            PluginConfigurations.SerializeConfig(config);
        }

        [Fact]
        public void TestConfigDeserializable()
        {
            var builder = new SeStringBuilder();
            var seString = builder.AddText("Some text").Build();
            var config = new MockConfig { Text = seString };

            // This relies on the type information being maintained, which is why we're using these
            // static methods instead of default serialization/deserialization.
            var configSerialized = PluginConfigurations.SerializeConfig(config);
            var configDeserialized = (MockConfig?)PluginConfigurations.DeserializeConfig(configSerialized);
            Assert.Equal(config, configDeserialized);
        }

        [Theory]
        [InlineData(49, 209)]
        [InlineData(71, 7)]
        [InlineData(62, 116)]
        public void TestAutoTranslatePayloadReencode(uint group, uint key)
        {
            var payload = new AutoTranslatePayload(group, key);

            Assert.Equal(group, payload.Group);
            Assert.Equal(key, payload.Key);

            var encoded = payload.Encode();
            using var stream = new MemoryStream(encoded);
            using var reader = new BinaryReader(stream);
            var decodedPayload = Payload.Decode(reader) as AutoTranslatePayload;

            Assert.Equal(group, decodedPayload!.Group);
            Assert.Equal(key, decodedPayload.Key);

            Assert.Equal(encoded, decodedPayload.Encode());
        }

        [Fact]
        public void SpanParsingMatchesTheGeneralDecoderUpToTheFirstNull()
        {
            Compare([]);
            Compare("\0ignored"u8, 0);
            Compare("Alphinaud\0\u0002"u8, 9);
            Compare("Étoile 星 🌙"u8);
            Compare([0x41, 0x03, 0x42]);
            Compare([0x80, 0xFF, 0xE2, 0x82]);
            Compare([0xC3, 0, 0xA9], 1);

            var newline = NewLinePayload.Payload.Encode();
            Compare([.. newline, .. "after"u8]);
            Compare([.. "before"u8, .. newline]);
            Compare([.. "before"u8, .. newline, .. "after"u8]);

            static void Compare(ReadOnlySpan<byte> input, int? length = null)
            {
                var expected = SeString.ParsePayloads(input[..(length ?? input.Length)]);
                var actual = SeString.Parse(input);
                Assert.Equal(expected.Payloads.Count, actual.Payloads.Count);
                Assert.Equal(expected.TextValue, actual.TextValue);
                for (var i = 0; i < expected.Payloads.Count; i++)
                {
                    var reference = expected.Payloads[i];
                    var payload = actual.Payloads[i];
                    Assert.Equal(reference.GetType(), payload.GetType());
                    Assert.False(payload.Dirty);
                    Assert.Equal(reference.Encode(), payload.Encode());
                    Assert.Equal(reference.Encode(force: true), payload.Encode(force: true));
                    Assert.False(payload.Dirty);
                }
            }
        }

        [Fact]
        public void EmptyInputsAndExplicitLengthsKeepTheirPayloadBoundaries()
        {
            Assert.Empty(SeString.Parse((byte[])null!).Payloads);
            Assert.Empty(SeString.Parse("\0text"u8).Payloads);
            Assert.Equal("A", SeString.Parse("A\0B"u8).TextValue);
            Assert.Equal("A\0B", SeString.ParsePayloads("A\0B"u8).TextValue);
        }

        [Fact]
        public void IncompleteMarkersStillReachTheGeneralDecoder()
        {
            Assert.Throws<EndOfStreamException>(() => SeString.Parse("\u0002"u8));
            Assert.Throws<EndOfStreamException>(() => SeString.Parse("name\u0002"u8));
            Assert.Throws<EndOfStreamException>(() => SeString.Parse("name\u0002\0\u0010\u0001\u0003"u8));
        }

        [Fact]
        public void PlainParsesOwnTheirBytesAndEditsIndependently()
        {
            byte[] input = [0x41, 0xFF];
            var first = SeString.Parse(input);
            var second = SeString.Parse(input);
            input.AsSpan().Clear();

            var edited = Assert.IsType<TextPayload>(Assert.Single(first.Payloads));
            var original = Assert.IsType<TextPayload>(Assert.Single(second.Payloads));
            Assert.NotSame(first.Payloads, second.Payloads);
            Assert.NotSame(edited, original);
            Assert.NotSame(edited.Encode(), original.Encode());
            Assert.Equal("A\uFFFD", first.TextValue);
            Assert.Equal(new byte[] { 0x41, 0xFF }, first.Encode());

            edited.Text = "星";
            Assert.True(edited.Dirty);
            Assert.Equal("星", first.TextValue);
            Assert.Equal("星"u8.ToArray(), first.Encode());
            Assert.False(edited.Dirty);

            Assert.Equal("A\uFFFD", second.TextValue);
            Assert.Equal(new byte[] { 0x41, 0xFF }, second.Encode());
            Assert.Equal("A\uFFFD"u8.ToArray(), original.Encode(force: true));
            Assert.Equal("A\uFFFD"u8.ToArray(), second.Encode());
        }

        [Fact]
        public void TextValueTreatsNullTextAsEmptyAndJoinsProvidersInOrder()
        {
            Assert.Equal(string.Empty, SeString.Empty.TextValue);
            var value = new SeString(new TextPayload(null));
            Assert.Equal(string.Empty, value.TextValue);
            value.Payloads.Add(NewLinePayload.Payload);
            value.Payloads.Add(new TextPayload("next"));
            Assert.Equal(Environment.NewLine + "next", value.TextValue);
        }

        [Fact]
        public void PlainNameParsingAllocatesLessThanTheGeneralDecoder()
        {
            var name = "Alphinaud Leveilleur"u8;
            for (var i = 0; i < 32; i++)
            {
                SeString.Parse(name);
                SeString.ParsePayloads(name);
            }

            const int count = 1024;
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < count; i++)
                SeString.Parse(name);
            var plain = GC.GetAllocatedBytesForCurrentThread() - before;

            before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < count; i++)
                SeString.ParsePayloads(name);
            var general = GC.GetAllocatedBytesForCurrentThread() - before;

            TestContext.Current.TestOutputHelper?.WriteLine($"Bytes per parse: plain={plain / count}, general={general / count}");
            Assert.True(plain < general);
        }
    }
}
