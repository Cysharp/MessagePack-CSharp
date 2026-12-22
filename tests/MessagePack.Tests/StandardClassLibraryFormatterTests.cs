// Copyright (c) All contributors. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System;
using System.Buffers;
using System.Numerics;
using Nerdbank.Streams;

namespace MessagePack.Tests
{
    public class StandardClassLibraryFormatterTests : TestBase
    {
        private readonly ITestOutputHelper logger;

        public StandardClassLibraryFormatterTests(ITestOutputHelper logger)
        {
            this.logger = logger;
        }

        [Fact]
        public void SystemType_Serializable()
        {
            Type type = typeof(string);
            byte[] msgpack = MessagePackSerializer.Serialize(type, MessagePackSerializerOptions.Standard);
            Type type2 = MessagePackSerializer.Deserialize<Type>(msgpack, MessagePackSerializerOptions.Standard);
            Assert.Equal(type, type2);
        }

        [Fact]
        public void SystemType_Serializable_Null()
        {
            Type type = null;
            byte[] msgpack = MessagePackSerializer.Serialize(type, MessagePackSerializerOptions.Standard);
            Type type2 = MessagePackSerializer.Deserialize<Type>(msgpack, MessagePackSerializerOptions.Standard);
            Assert.Equal(type, type2);
        }

        [Fact]
        public void SystemType_DeserializeUsesLoadType()
        {
            byte[] msgpack = MessagePackSerializer.Serialize(new TypeHolder { Type = typeof(Uri) }, MessagePackSerializerOptions.Standard);
            var options = new RejectingTypeLoadOptions(typeof(Uri));

            var ex = Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<TypeHolder>(msgpack, options));
            Assert.IsType<TypeLoadException>(ex.InnerException);
            Assert.Equal(1, options.LoadTypeCalls);
        }

        [Fact]
        public void SystemType_DeserializeRejectsDisallowedType()
        {
            byte[] msgpack = MessagePackSerializer.Serialize(new TypeHolder { Type = typeof(Uri) }, MessagePackSerializerOptions.Standard);
            var options = new DisallowingTypeOptions(typeof(Uri));

            var ex = Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<TypeHolder>(msgpack, options));
            Assert.IsType<TypeAccessException>(ex.InnerException);
        }

        [Theory]
        [InlineData("[]", 33)]
        [InlineData("[,]", 33)]
        [InlineData("*", 33)]
        [InlineData("[ ]", 33)]
        [InlineData("[\t]", 33)]
        [InlineData("[\u3000]", 33)]
        [InlineData("[ ,]", 33)]
        [InlineData("[ *]", 33)]
        [InlineData("[]", 1000)]
        [InlineData("[ ]", 1000)]
        [InlineData("*", 4000)]
        public void SystemType_DeserializeRejectsDeeplyNestedModifiers(string modifier, int count)
        {
            string typeName = "System.Int32" + string.Concat(System.Linq.Enumerable.Repeat(modifier, count));

            var ex = Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<TypeHolder>(SerializeTypeHolderWithName(typeName), MessagePackSerializerOptions.Standard));
            Assert.IsType<MessagePackSerializationException>(ex.InnerException);
            Assert.Contains("implausibly", ex.InnerException.Message);
        }

        [Fact]
        public void SystemType_DeserializeRejectsDeeplyNestedGenericArguments()
        {
            const int Depth = 33;
            string typeName = string.Concat(System.Linq.Enumerable.Repeat("System.Collections.Generic.List`1[[", Depth)) + "System.Int32" + string.Concat(System.Linq.Enumerable.Repeat("]]", Depth));

            var ex = Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<TypeHolder>(SerializeTypeHolderWithName(typeName), MessagePackSerializerOptions.Standard));
            Assert.IsType<MessagePackSerializationException>(ex.InnerException);
            Assert.Contains("implausibly", ex.InnerException.Message);
        }

        [Fact]
        public void SystemType_DeserializeRejectsOverlongName()
        {
            string typeName = "System.Int32, " + new string('a', 8192);

            var ex = Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<TypeHolder>(SerializeTypeHolderWithName(typeName), MessagePackSerializerOptions.Standard.WithSecurity(MessagePackSecurity.UntrustedData)));
            Assert.IsType<MessagePackSerializationException>(ex.InnerException);
            Assert.Contains("implausibly", ex.InnerException.Message);
            this.logger.WriteLine(ex.ToString());
        }

        [Fact]
        public void SystemType_DeserializeAcceptsWhitespaceInOrdinaryNames()
        {
            Assert.Equal(typeof(int[][]), MessagePackSerializer.Deserialize<TypeHolder>(SerializeTypeHolderWithName("System.Int32[ ][ ]"), MessagePackSerializerOptions.Standard).Type);
            Assert.Equal(typeof(System.Collections.Generic.List<int>), MessagePackSerializer.Deserialize<TypeHolder>(SerializeTypeHolderWithName("System.Collections.Generic.List`1[ [System.Int32]]"), MessagePackSerializerOptions.Standard).Type);
        }

        [Fact]
        public void SystemType_DeserializeAcceptsOrdinaryNestedTypes()
        {
            Type deepestAcceptedArray = typeof(int);
            for (int i = 0; i < 32; i++)
            {
                deepestAcceptedArray = deepestAcceptedArray.MakeArrayType();
            }

            Type[] types =
            [
                typeof(int[][]),
                typeof(int[,,]),
                typeof(System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<int[][]>>[]),
                typeof(System.Collections.Generic.Dictionary<string, System.Collections.Generic.Dictionary<Guid, System.Collections.Generic.List<Tuple<int, string, Uri, DateTime[], decimal?, object, byte[]>>>>),
                typeof(int).MakePointerType().MakeArrayType(),
                deepestAcceptedArray,
            ];

            foreach (Type type in types)
            {
                byte[] msgpack = MessagePackSerializer.Serialize(new TypeHolder { Type = type }, MessagePackSerializerOptions.Standard);
                Assert.Equal(type, MessagePackSerializer.Deserialize<TypeHolder>(msgpack, MessagePackSerializerOptions.Standard).Type);
            }
        }

        [Fact]
        public void Typeless_DeserializeRejectsDeeplyNestedModifiers_EvenWhenLoadTypeIsOverridden()
        {
            string typeName = "System.Int32" + string.Concat(System.Linq.Enumerable.Repeat("[]", 1000));
            var body = new Sequence<byte>();
            var bodyWriter = new MessagePackWriter(body);
            bodyWriter.Write(typeName);
            bodyWriter.WriteNil();
            bodyWriter.Flush();
            var payload = new Sequence<byte>();
            var payloadWriter = new MessagePackWriter(payload);
            payloadWriter.WriteExtensionFormat(new ExtensionResult(100, body.AsReadOnlySequence.ToArray()));
            payloadWriter.Flush();
            byte[] msgpack = payload.AsReadOnlySequence.ToArray();

            var ex = Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Typeless.Deserialize(msgpack, MessagePackSerializer.Typeless.DefaultOptions));
            Assert.Contains("implausibly", ex.ToString());

            var nullLoadingOptions = new NullTypeLoadOptions(MessagePackSerializer.Typeless.DefaultOptions);
            ex = Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Typeless.Deserialize(msgpack, nullLoadingOptions));
            Assert.Contains("implausibly", ex.ToString());
        }

        private static byte[] SerializeTypeHolderWithName(string typeName)
        {
            var buffer = new Sequence<byte>();
            var writer = new MessagePackWriter(buffer);
            writer.WriteArrayHeader(1);
            writer.Write(typeName);
            writer.Flush();
            return buffer.AsReadOnlySequence.ToArray();
        }

        [Fact]
        public void DeserializeByteArrayFromFixArray()
        {
            var input = new byte[] { 0x93, 0x01, 0x02, 0x03 };
            byte[] byte_array = MessagePackSerializer.Deserialize<byte[]>(input);
            Assert.Equal(new byte[] { 1, 2, 3 }, byte_array);
        }

        [Fact]
        public void DeserializeByteArrayFromFixArray_LargerNumbers()
        {
            var input = new byte[] { 0x93, 0x01, 0x02, 0xCC, 0xD4 };
            byte[] byte_array = MessagePackSerializer.Deserialize<byte[]>(input);
            Assert.Equal(new byte[] { 1, 2, 212 }, byte_array);
        }

        [Fact]
        public void DeserializeByteArrayFromFixArray_LargerThanByte()
        {
            var input = new byte[] { 0x93, 0x01, 0x02, 0xCD, 0x08, 0x48 }; // 1, 2, 2120
            var ex = Assert.Throws<MessagePackSerializationException>(() => MessagePackSerializer.Deserialize<byte[]>(input));
            this.logger.WriteLine(ex.ToString());
        }

        [Fact]
        public void DeserializeByteArrayFromFixArray_ZeroLength()
        {
            var input = new byte[] { 0x90 }; // [ ]
            byte[] actual = MessagePackSerializer.Deserialize<byte[]>(input);
            Assert.Empty(actual);

            // Make sure we're optimized to reuse singleton empty arrays.
            Assert.Same(Array.Empty<byte>(), actual);
        }

        [Fact]
        public void DeserializeByteArrayFromFixArray_Array32()
        {
            var input = new byte[] { 0xDD, 0, 0, 0, 3, 1, 2, 3 };
            byte[] byte_array = MessagePackSerializer.Deserialize<byte[]>(input);
            Assert.Equal(new byte[] { 1, 2, 3 }, byte_array);
        }

        [Theory]
        [InlineData(600)]
        [InlineData(650)]
        public void BigInteger(int length)
        {
            var x = System.Numerics.BigInteger.Parse(new string('1', length));
            var bytes = MessagePackSerializer.Serialize(x);
            var y = MessagePackSerializer.Deserialize<BigInteger>(bytes);

            Assert.Equal(x, y);
        }

#if NET6_0_OR_GREATER
        [Fact]
        public void DateOnly()
        {
            var value = new DateOnly(2012, 3, 5);
            this.AssertRoundtrip(value);
            this.AssertRoundtrip<DateOnly?>(value);
            this.AssertRoundtrip(new[] { value });
        }

        [Fact]
        public void TimeOnly()
        {
            TimeOnly lowRes = new TimeOnly(5, 4, 3);
            this.AssertRoundtrip(lowRes);
            this.AssertRoundtrip<TimeOnly?>(lowRes);
            this.AssertRoundtrip(new[] { lowRes });

            TimeOnly mediumRes = new TimeOnly(5, 4, 3, 2);
            this.AssertRoundtrip(mediumRes);
            this.AssertRoundtrip<TimeOnly?>(mediumRes);
            this.AssertRoundtrip(new[] { mediumRes });

            TimeOnly highRes = new TimeOnly(lowRes.Ticks + 1);
            this.AssertRoundtrip(highRes);
            this.AssertRoundtrip(System.TimeOnly.MaxValue);
        }
#endif

        private void AssertRoundtrip<T>(T value)
        {
            Assert.Equal(value, this.Roundtrip(value, breakupBuffer: false));
            Assert.Equal(value, this.Roundtrip(value, breakupBuffer: true));
        }

        private T Roundtrip<T>(T value, bool breakupBuffer = false)
        {
            byte[] msgpack = MessagePackSerializer.Serialize(value, MessagePackSerializerOptions.Standard);
            this.logger.WriteLine("{0} 0x{1}", value, TestUtilities.ToHex(msgpack));

            if (breakupBuffer)
            {
                using (Sequence<byte> seq = new Sequence<byte>())
                {
                    seq.Append(msgpack.AsMemory(0, msgpack.Length - 1));
                    seq.Append(msgpack.AsMemory(msgpack.Length - 1, 1));
                    return MessagePackSerializer.Deserialize<T>(seq, MessagePackSerializerOptions.Standard);
                }
            }
            else
            {
                return MessagePackSerializer.Deserialize<T>(msgpack, MessagePackSerializerOptions.Standard);
            }
        }

        [MessagePackObject]
        public class TypeHolder
        {
            [Key(0)]
            public Type Type { get; set; }
        }

        private class RejectingTypeLoadOptions : MessagePackSerializerOptions
        {
            private readonly Type rejectedType;

            internal RejectingTypeLoadOptions(Type rejectedType)
                : base(MessagePackSerializerOptions.Standard)
            {
                this.rejectedType = rejectedType;
            }

            private RejectingTypeLoadOptions(RejectingTypeLoadOptions copyFrom)
                : base(copyFrom)
            {
                this.rejectedType = copyFrom.rejectedType;
                this.LoadTypeCalls = copyFrom.LoadTypeCalls;
            }

            public int LoadTypeCalls { get; private set; }

            public override Type LoadType(string typeName)
            {
                Type type = base.LoadType(typeName);
                this.LoadTypeCalls++;
                return type == this.rejectedType ? null : type;
            }

            protected override MessagePackSerializerOptions Clone() => new RejectingTypeLoadOptions(this);
        }

        private class NullTypeLoadOptions : MessagePackSerializerOptions
        {
            internal NullTypeLoadOptions(MessagePackSerializerOptions copyFrom)
                : base(copyFrom)
            {
            }

            public override Type LoadType(string typeName) => null;

            protected override MessagePackSerializerOptions Clone() => new NullTypeLoadOptions(this);
        }

        private class DisallowingTypeOptions : MessagePackSerializerOptions
        {
            private readonly Type rejectedType;

            internal DisallowingTypeOptions(Type rejectedType)
                : base(MessagePackSerializerOptions.Standard)
            {
                this.rejectedType = rejectedType;
            }

            private DisallowingTypeOptions(DisallowingTypeOptions copyFrom)
                : base(copyFrom)
            {
                this.rejectedType = copyFrom.rejectedType;
            }

            public override void ThrowIfDeserializingTypeIsDisallowed(Type type)
            {
                if (type == this.rejectedType)
                {
                    throw new TypeAccessException();
                }
            }

            protected override MessagePackSerializerOptions Clone() => new DisallowingTypeOptions(this);
        }
    }
}
