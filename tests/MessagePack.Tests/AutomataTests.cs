// Copyright (c) All contributors. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

#if !(MESSAGEPACK_FORCE_AOT || ENABLE_IL2CPP)
#define DYNAMIC_GENERATION
#endif

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using MessagePack.Internal;
using MessagePack.Resolvers;
using Xunit;

namespace MessagePack.Tests
{
    public class AutomataTests
    {
        [Theory]
        [InlineData("a")]
        [InlineData("ab")]
        [InlineData("abc")]
        [InlineData("abcd")]
        [InlineData("abcde")]
        [InlineData("abcdef")]
        [InlineData("abcdefg")]
        [InlineData("abcdefgh")]
        public unsafe void KeyGen(string str)
        {
            ReadOnlySpan<byte> bytes = Encoding.UTF8.GetBytes(str);
            var l1 = AutomataKeyGen.GetKey(ref bytes);
        }

        [Fact]
        public void TryGetValue()
        {
            var keys = new[]
            {
               "abcdefgh",
               "abcdefghabcd1",
               "abcdefghabcd2",
               "zeregzfw",
               "takohogergahu",
               "rezhgoerghouerhgouerhozughoreughozheorugheoghozuehrouehogreuhgoeuz",
               "mp1",
               "mp2",
               "mp3",
               "mp4",
               "mp5",
            };

            var automata = new AutomataDictionary();
            for (int i = 0; i < keys.Length; i++)
            {
                automata.Add(keys[i], i);
            }

            for (int i = 0; i < keys.Length; i++)
            {
                var enc = Encoding.UTF8.GetBytes(keys[i]);
                int v;
                automata.TryGetValue(enc, out v).IsTrue();
                v.Is(i);
            }
        }

        [Fact]
        public void TryGetValue_NameFollowedByNulBytes()
        {
            var keys = new[] { "x", "role", "isAdmin", "username", "username2", "department" };

            var automata = new AutomataDictionary();
            for (int i = 0; i < keys.Length; i++)
            {
                automata.Add(keys[i], i);
            }

            foreach (var key in keys)
            {
                var name = Encoding.UTF8.GetBytes(key);
                for (int nulCount = 1; nulCount <= 9; nulCount++)
                {
                    var padded = new byte[name.Length + nulCount];
                    name.CopyTo(padded, 0);
                    Assert.False(automata.TryGetValue(padded, out _), $"\"{key}\" followed by {nulCount} NUL byte(s) was found.");
                }
            }
        }

#if DYNAMIC_GENERATION

        [Fact]
        public void DynamicObjectResolver_MatchesMapKeysExactly()
        {
            var options = MessagePackSerializerOptions.Standard.WithResolver(
                CompositeResolver.Create(DynamicObjectResolver.Instance, StandardResolver.Instance));

            AssertMapKeysMatchExactly<AutomataManyKeys>(options);
            AssertMapKeysMatchExactly<AutomataFewKeys>(options);
        }

        [Fact]
        public void DynamicContractlessObjectResolver_MatchesMapKeysExactly()
        {
            AssertMapKeysMatchExactly<AutomataManyKeysContractless>(ContractlessStandardResolver.Options);
            AssertMapKeysMatchExactly<AutomataFewKeysContractless>(ContractlessStandardResolver.Options);
        }

        private static void AssertMapKeysMatchExactly<T>(MessagePackSerializerOptions options)
        {
            FieldInfo[] members = typeof(T).GetFields(BindingFlags.Public | BindingFlags.Instance);
            Assert.NotEmpty(members);

            foreach (FieldInfo member in members)
            {
                byte[] name = Encoding.UTF8.GetBytes(member.Name);
                AssertOnlyTheNamedMemberIsSet<T>(name, members, options);

                // The name followed by NUL bytes is another key.
                // A chunk of the automata key holds up to 8 bytes, so 9 of them cover every length of the last chunk.
                for (int nulCount = 1; nulCount <= 9; nulCount++)
                {
                    var padded = new byte[name.Length + nulCount];
                    name.CopyTo(padded, 0);
                    AssertOnlyTheNamedMemberIsSet<T>(padded, members, options);
                }

                if (name.Length > 1)
                {
                    var cut = new byte[name.Length - 1];
                    Array.Copy(name, cut, cut.Length);
                    AssertOnlyTheNamedMemberIsSet<T>(cut, members, options);
                }
            }
        }

        /// <summary>
        /// Deserializes <c>{ key: 1 }</c> and verifies that the member whose name is exactly <paramref name="key"/> is 1
        /// and every other member is left at 0.
        /// </summary>
        private static void AssertOnlyTheNamedMemberIsSet<T>(byte[] key, FieldInfo[] members, MessagePackSerializerOptions options)
        {
            var doc = new byte[1 + 2 + key.Length + 1];
            doc[0] = 0x81; // fixmap of 1 entry
            doc[1] = 0xd9; // str 8
            doc[2] = (byte)key.Length;
            key.CopyTo(doc, 3);
            doc[doc.Length - 1] = 0x01;

            T result = MessagePackSerializer.Deserialize<T>(doc, options);
            foreach (FieldInfo member in members)
            {
                var expected = Encoding.UTF8.GetBytes(member.Name).SequenceEqual(key) ? 1 : 0;
                var actual = (int)member.GetValue(result);
                Assert.True(expected == actual, $"{typeof(T).Name}.{member.Name} is {actual} after reading the key {BitConverter.ToString(key)}.");
            }
        }

#endif
    }

#if DYNAMIC_GENERATION

#pragma warning disable SA1401 // Fields should be private
#pragma warning disable SA1402 // File may only contain a single type

    // Member names of every length from 1 to 10 bytes and beyond, names of exactly 8 and 16 bytes,
    // and names that share their first 8 bytes: enough members that the generated key match searches by halves.
    [MessagePackObject(keyAsPropertyName: true)]
    public class AutomataManyKeys
    {
        public int X;
        public int Id;
        public int Age;
        public int Role;
        public int Level;
        public int Height;
        public int IsAdmin;
        public int Username;
        public int Username2;
        public int Department;
        public int DepartmentCode;
        public int DepartmentCodeName;
        public int SixteenBytesLong;
    }

    // Few enough members that the generated key match compares them one by one.
    [MessagePackObject(keyAsPropertyName: true)]
    public class AutomataFewKeys
    {
        public int Role;
        public int Department;
    }

    public class AutomataManyKeysContractless
    {
        public int X;
        public int Id;
        public int Age;
        public int Role;
        public int Level;
        public int Height;
        public int IsAdmin;
        public int Username;
        public int Username2;
        public int Department;
        public int DepartmentCode;
        public int DepartmentCodeName;
        public int SixteenBytesLong;
    }

    public class AutomataFewKeysContractless
    {
        public int Role;
        public int Department;
    }

#endif
}
