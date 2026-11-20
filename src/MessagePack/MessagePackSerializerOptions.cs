// Copyright (c) All contributors. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Nerdbank.Streams;

namespace MessagePack
{
#if !DYNAMICCODEDUMPER
    /// <summary>
    /// An immutable description of options for running the <see cref="MessagePackSerializer"/>.
    /// </summary>
#endif
    public class MessagePackSerializerOptions
    {
        private const RegexOptions CompiledNonBacktracking = RegexOptions.Compiled
#if NET8_0_OR_GREATER
            | RegexOptions.NonBacktracking
#endif
            ;

        /// <summary>
        /// The longest type name that <see cref="LoadType(string)"/> will give to <see cref="Type.GetType(string, bool)"/>.
        /// </summary>
        /// <remarks>
        /// Assembly-qualified names of constructed generic types repeat the full assembly name for every type argument, so real names can run to a few thousand characters.
        /// The nesting limits are what bound the cost of resolving a name; this limit only bounds how wide a name can be.
        /// </remarks>
        internal const int MaxTypeNameLength = 8192;

        /// <summary>
        /// The most array, pointer and by-ref modifiers that a type name may carry in total, across the type and all its generic type arguments.
        /// </summary>
        /// <remarks>
        /// The count is conservative: <c>[*]</c> counts twice, and these characters are counted wherever they appear in the name.
        /// </remarks>
        internal const int MaxTypeNameModifiers = 32;

        /// <summary>
        /// The deepest nesting of square brackets that a type name may have.
        /// </summary>
        /// <remarks>
        /// An assembly-qualified generic type argument opens two brackets per level of nesting (<c>List`1[[...]]</c>), so this allows 32 such levels.
        /// </remarks>
        internal const int MaxTypeNameBracketDepth = 64;

        // see:http://msdn.microsoft.com/en-us/library/w3f99sx1.aspx
        internal static readonly Regex AssemblyNameVersionSelectorRegex = new(@", Version=\d+\.\d+\.\d+\.\d+, Culture=[\w-]+, PublicKeyToken=(?:null|[a-f0-9]{16})", CompiledNonBacktracking);

        /// <summary>
        /// A collection of known dangerous types that are not expected in a typical MessagePack stream,
        /// and thus are rejected by the default implementation of <see cref="ThrowIfDeserializingTypeIsDisallowed(Type)"/>.
        /// </summary>
        private static readonly HashSet<string> DisallowedTypes = new HashSet<string>
        {
            "Microsoft.VisualStudio.Text.Formatting.TextFormattingRunProperties",
            "System.CodeDom.Compiler.CompilerResults",
            "System.CodeDom.Compiler.TempFileCollection",
            "System.Configuration.SettingsPropertyValue",
            "System.Data.DataSet",
            "System.Data.DataTable",
            "System.Diagnostics.Process",
            "System.Diagnostics.ProcessStartInfo",
            "System.Drawing.Design.ToolboxItemContainer",
            "System.IdentityModel.Tokens.SessionSecurityToken",
            "System.Management.IWbemClassObjectFreeThreaded",
            "System.Security.Claims.ClaimsIdentity",
            "System.Security.Claims.ClaimsPrincipal",
            "System.Security.Principal.WindowsIdentity",
            "System.Security.Principal.WindowsPrincipal",
            "System.Web.Security.RolePrincipal",
            "System.Windows.Data.ObjectDataProvider",
            "System.Windows.ResourceDictionary",
            "System.Workflow.ComponentModel.Serialization.ActivitySurrogateSelector",
        };

#if !DYNAMICCODEDUMPER
        /// <summary>
        /// Gets a good default set of options that uses the <see cref="Resolvers.StandardResolver"/> and no compression.
        /// </summary>
        public static MessagePackSerializerOptions Standard => MessagePackSerializerOptionsDefaultSettingsLazyInitializationHelper.Standard;
#endif

        /// <summary>
        /// Initializes a new instance of the <see cref="MessagePackSerializerOptions"/> class.
        /// </summary>
        public MessagePackSerializerOptions(IFormatterResolver resolver)
        {
            this.Resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="MessagePackSerializerOptions"/> class
        /// with members initialized from an existing instance.
        /// </summary>
        /// <param name="copyFrom">The options to copy from.</param>
        protected MessagePackSerializerOptions(MessagePackSerializerOptions copyFrom)
        {
            if (copyFrom == null)
            {
                throw new ArgumentNullException(nameof(copyFrom));
            }

            this.Resolver = copyFrom.Resolver;
            this.Compression = copyFrom.Compression;
            this.CompressionMinLength = copyFrom.CompressionMinLength;
            this.SuggestedContiguousMemorySize = copyFrom.SuggestedContiguousMemorySize;
            this.OldSpec = copyFrom.OldSpec;
            this.OmitAssemblyVersion = copyFrom.OmitAssemblyVersion;
            this.AllowAssemblyVersionMismatch = copyFrom.AllowAssemblyVersionMismatch;
            this.Security = copyFrom.Security;
            this.SequencePool = copyFrom.SequencePool;
        }

        /// <summary>
        /// Gets the resolver to use for complex types.
        /// </summary>
        /// <value>An instance of <see cref="IFormatterResolver"/>. Never <see langword="null"/>.</value>
        /// <exception cref="ArgumentNullException">Thrown if an attempt is made to set this property to <see langword="null"/>.</exception>
        public IFormatterResolver Resolver { get; private set; }

        /// <summary>
        /// Gets the compression scheme to apply to serialized sequences.
        /// </summary>
        /// <remarks>
        /// When set to something other than <see cref="MessagePackCompression.None"/>,
        /// deserialization can still work on uncompressed sequences,
        /// and serialization may not compress if msgpack sequences are short enough that compression would not likely be advantageous.
        /// </remarks>
        public MessagePackCompression Compression { get; private set; }

        /// <summary>
        /// Gets the length a serialized msgpack result must equal or exceed before <see cref="Compression"/> is applied.
        /// </summary>
        /// <value>The default value is 64.</value>
        /// <remarks>
        /// When compression is <em>not</em> applied due to a short serialized result, deserialization will still succeed
        /// even if <see cref="Compression"/> is set to something other than <see cref="MessagePackCompression.None"/>.
        /// </remarks>
        public int CompressionMinLength { get; private set; } = 64;

        /// <summary>
        /// Gets the size of contiguous memory blocks in bytes that may be allocated for buffering purposes.
        /// </summary>
        /// <value>The default value is 1MB.</value>
        /// <remarks>
        /// Larger values may perform a bit faster, but may result in adding a runtime perf tax due to using the
        /// <see href="https://docs.microsoft.com/en-us/dotnet/standard/garbage-collection/large-object-heap">Large Object Heap</see>.
        /// </remarks>
        public int SuggestedContiguousMemorySize { get; private set; } = 1024 * 1024;

        /// <summary>
        /// Gets a value indicating whether to serialize with <see cref="MessagePackWriter.OldSpec"/> set to some value
        /// causing messagepack spec compliance to be explicitly set to the old or new format.
        /// </summary>
        /// <value>
        /// A null value means the <see cref="MessagePackWriter"/>'s default or previous setting will be used.
        /// A non-null value will be applied to the <see cref="MessagePackWriter.OldSpec"/> property for the duration of a
        /// serialization and then reverted to its prior setting.
        /// </value>
        /// <remarks>
        /// Reading always supports both new and old spec.
        /// </remarks>
        public bool? OldSpec { get; private set; }

        /// <summary>
        /// Gets a value indicating whether serialization should omit assembly version, culture and public key token metadata when using the typeless formatter.
        /// </summary>
        /// <value>The default value is <see langword="false"/>.</value>
        public bool OmitAssemblyVersion { get; private set; }

        /// <summary>
        /// Gets a value indicating whether deserialization may instantiate types from an assembly with a different version if a matching version cannot be found.
        /// </summary>
        /// <value>The default value is <see langword="false"/>.</value>
        public bool AllowAssemblyVersionMismatch { get; private set; }

        /// <summary>
        /// Gets the security-related options for deserializing messagepack sequences.
        /// </summary>
        /// <value>
        /// The default value is to use <see cref="MessagePackSecurity.TrustedData"/>.
        /// </value>
        public MessagePackSecurity Security { get; private set; } = MessagePackSecurity.TrustedData;

        /// <summary>
        /// Gets a thread-safe pool of reusable <see cref="Sequence{T}"/> objects.
        /// </summary>
        /// <value>The default value is the <see cref="SequencePool.Shared"/> instance.</value>
        public SequencePool SequencePool { get; private set; } = SequencePool.Shared;

        /// <summary>
        /// Gets a type given a string representation of the type.
        /// </summary>
        /// <param name="typeName">The name of the type to load. This is typically the <see cref="Type.AssemblyQualifiedName"/> but may use the assembly's simple name.</param>
        /// <returns>The loaded type or <see langword="null"/> if no matching type could be found.</returns>
        /// <remarks>
        /// The default implementation rejects names that are longer or more deeply nested than any plausible type name
        /// before giving them to <see cref="Type.GetType(string, bool)"/>, because the name may come from an untrusted payload
        /// and the runtime's cost of resolving a name grows steeply with its array, pointer and generic nesting.
        /// An override that resolves names by other means (for example, from a fixed set of expected types) is not subject to these limits.
        /// </remarks>
        /// <exception cref="MessagePackSerializationException">Thrown when <paramref name="typeName"/> exceeds the limits described in the remarks.</exception>
        public virtual Type? LoadType(string typeName)
        {
            ThrowIfTypeNameIsImplausible(typeName);

            Type? result = Type.GetType(typeName, false);
            if (result == null && this.AllowAssemblyVersionMismatch)
            {
                string shortenedName = AssemblyNameVersionSelectorRegex.Replace(typeName, string.Empty);
                if (shortenedName != typeName)
                {
                    result = Type.GetType(shortenedName, false);
                }
            }

            return result;
        }

        /// <summary>
        /// Throws if a type name is longer or more deeply nested than any plausible type name.
        /// </summary>
        /// <param name="typeName">The type name, typically read from a payload, that is about to be resolved to a <see cref="Type"/>.</param>
        /// <exception cref="MessagePackSerializationException">Thrown when the name exceeds <see cref="MaxTypeNameLength"/>, <see cref="MaxTypeNameModifiers"/> or <see cref="MaxTypeNameBracketDepth"/>.</exception>
        /// <remarks>
        /// <see cref="Type.GetType(string, bool)"/> constructs one type per array, pointer or by-ref modifier in the name and recurses per level of generic nesting.
        /// A name such as <c>System.Int32[][][]...</c> with a thousand modifiers fits in 2 KB yet costs hundreds of megabytes of memory
        /// that the runtime never releases, and longer names overflow the stack.
        /// This check runs before the name reaches the runtime and does not need to parse the name exactly: it only counts.
        /// </remarks>
        internal static void ThrowIfTypeNameIsImplausible(string typeName)
        {
            if (typeName.Length > MaxTypeNameLength)
            {
                throw new MessagePackSerializationException($"Type name is implausibly long ({typeName.Length} chars; up to {MaxTypeNameLength} are accepted).");
            }

            int modifiers = 0;
            int depth = 0;
            for (int i = 0; i < typeName.Length; i++)
            {
                switch (typeName[i])
                {
                    case '\\':
                        // The next character is escaped and is part of an identifier.
                        i++;
                        break;
                    case '*':
                    case '&':
                        modifiers++;
                        break;
                    case '[':
                        // The runtime skips whitespace after an opening bracket, so "[ ]" is an array just as "[]" is.
                        int j = i + 1;
                        while (j < typeName.Length && char.IsWhiteSpace(typeName[j]))
                        {
                            j++;
                        }

                        char next = j < typeName.Length ? typeName[j] : '\0';
                        if (next is ']' or ',' or '*')
                        {
                            // An array rank specifier: [], [,], [*].
                            modifiers++;
                        }

                        if (++depth > MaxTypeNameBracketDepth)
                        {
                            throw new MessagePackSerializationException($"Type name nests brackets implausibly deeply (up to {MaxTypeNameBracketDepth} levels are accepted).");
                        }

                        break;
                    case ']':
                        depth--;
                        break;
                }

                if (modifiers > MaxTypeNameModifiers)
                {
                    throw new MessagePackSerializationException($"Type name has implausibly many array, pointer or by-ref modifiers (up to {MaxTypeNameModifiers} are accepted).");
                }
            }
        }

        /// <summary>
        /// Checks whether a given type may be deserialized.
        /// </summary>
        /// <param name="type">The type to be instantiated.</param>
        /// <exception cref="TypeAccessException">Thrown if the <paramref name="type"/> is not allowed to be deserialized.</exception>
        /// <remarks>
        /// <para>
        /// This method provides a means for an important security mitigation when using the Typeless formatter to prevent untrusted messagepack from
        /// deserializing objects that may be harmful if instantiated, disposed or finalized.
        /// The default implementation throws for only a few known dangerous types, or types that nest those dangerous types as generic type arguments or array element types.
        /// Applications that deserialize from untrusted sources should override this method and throw if the type is not among the expected set.
        /// </para>
        /// <para>
        /// This method is <see langword="virtual" /> for backward compatibility reasons.
        /// For better security, the preferred method to override is <see cref="ThrowIfDeserializingTypeIsDisallowedCore(Type)"/>.
        /// </para>
        /// </remarks>
        public virtual void ThrowIfDeserializingTypeIsDisallowed(Type type)
        {
            this.ThrowIfDeserializingTypeIsDisallowedCore(type);

            if (type.HasElementType && type.GetElementType() is Type elementType)
            {
                this.ThrowIfDeserializingTypeIsDisallowed(elementType);
            }

            if (type.IsConstructedGenericType)
            {
                foreach (Type genericTypeArgument in type.GenericTypeArguments)
                {
                    this.ThrowIfDeserializingTypeIsDisallowed(genericTypeArgument);
                }
            }
        }

        /// <summary>
        /// Gets a copy of these options with the <see cref="Resolver"/> property set to a new value.
        /// </summary>
        /// <param name="resolver">The new value for the <see cref="Resolver"/>.</param>
        /// <returns>The new instance; or the original if the value is unchanged.</returns>
        public MessagePackSerializerOptions WithResolver(IFormatterResolver resolver)
        {
            if (this.Resolver == resolver)
            {
                return this;
            }

            var result = this.Clone();
            result.Resolver = resolver;
            return result;
        }

        /// <summary>
        /// Gets a copy of these options with the <see cref="Compression"/> property set to a new value.
        /// </summary>
        /// <param name="compression">The new value for the <see cref="Compression"/> property.</param>
        /// <returns>The new instance; or the original if the value is unchanged.</returns>
        public MessagePackSerializerOptions WithCompression(MessagePackCompression compression)
        {
            if (this.Compression == compression)
            {
                return this;
            }

            var result = this.Clone();
            result.Compression = compression;
            return result;
        }

        /// <summary>
        /// Gets a copy of these options with the <see cref="CompressionMinLength"/> property set to a new value.
        /// </summary>
        /// <param name="compressionMinLength">The new value for the <see cref="CompressionMinLength"/> property. Must be a positive integer.</param>
        /// <returns>The new instance; or the original if the value is unchanged.</returns>
        public MessagePackSerializerOptions WithCompressionMinLength(int compressionMinLength)
        {
            if (this.CompressionMinLength == compressionMinLength)
            {
                return this;
            }

            if (compressionMinLength <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(compressionMinLength));
            }

            var result = this.Clone();
            result.CompressionMinLength = compressionMinLength;
            return result;
        }

        /// <summary>
        /// Gets a copy of these options with the <see cref="SuggestedContiguousMemorySize"/> property set to a new value.
        /// </summary>
        /// <param name="suggestedContiguousMemorySize">The new value for the <see cref="SuggestedContiguousMemorySize"/> property. Must be at least 256.</param>
        /// <returns>The new instance; or the original if the value is unchanged.</returns>
        public MessagePackSerializerOptions WithSuggestedContiguousMemorySize(int suggestedContiguousMemorySize)
        {
            if (this.SuggestedContiguousMemorySize == suggestedContiguousMemorySize)
            {
                return this;
            }

            if (suggestedContiguousMemorySize < 256)
            {
                throw new ArgumentOutOfRangeException(nameof(suggestedContiguousMemorySize), "This should be at least 256");
            }

            var result = this.Clone();
            result.SuggestedContiguousMemorySize = suggestedContiguousMemorySize;
            return result;
        }

        /// <summary>
        /// Gets a copy of these options with the <see cref="OldSpec"/> property set to a new value.
        /// </summary>
        /// <param name="oldSpec">The new value for the <see cref="OldSpec"/>.</param>
        /// <returns>The new instance; or the original if the value is unchanged.</returns>
        public MessagePackSerializerOptions WithOldSpec(bool? oldSpec = true)
        {
            if (this.OldSpec == oldSpec)
            {
                return this;
            }

            var result = this.Clone();
            result.OldSpec = oldSpec;
            return result;
        }

        /// <summary>
        /// Gets a copy of these options with the <see cref="OmitAssemblyVersion"/> property set to a new value.
        /// </summary>
        /// <param name="omitAssemblyVersion">The new value for the <see cref="OmitAssemblyVersion"/> property.</param>
        /// <returns>The new instance; or the original if the value is unchanged.</returns>
        public MessagePackSerializerOptions WithOmitAssemblyVersion(bool omitAssemblyVersion)
        {
            if (this.OmitAssemblyVersion == omitAssemblyVersion)
            {
                return this;
            }

            var result = this.Clone();
            result.OmitAssemblyVersion = omitAssemblyVersion;
            return result;
        }

        /// <summary>
        /// Gets a copy of these options with the <see cref="AllowAssemblyVersionMismatch"/> property set to a new value.
        /// </summary>
        /// <param name="allowAssemblyVersionMismatch">The new value for the <see cref="AllowAssemblyVersionMismatch"/> property.</param>
        /// <returns>The new instance; or the original if the value is unchanged.</returns>
        public MessagePackSerializerOptions WithAllowAssemblyVersionMismatch(bool allowAssemblyVersionMismatch)
        {
            if (this.AllowAssemblyVersionMismatch == allowAssemblyVersionMismatch)
            {
                return this;
            }

            var result = this.Clone();
            result.AllowAssemblyVersionMismatch = allowAssemblyVersionMismatch;
            return result;
        }

        /// <summary>
        /// Gets a copy of these options with the <see cref="Security"/> property set to a new value.
        /// </summary>
        /// <param name="security">The new value for the <see cref="Security"/> property.</param>
        /// <returns>The new instance; or the original if the value is unchanged.</returns>
        public MessagePackSerializerOptions WithSecurity(MessagePackSecurity security)
        {
            if (security is null)
            {
                throw new ArgumentNullException(nameof(security));
            }

            if (this.Security == security)
            {
                return this;
            }

            var result = this.Clone();
            result.Security = security;
            return result;
        }

        /// <summary>
        /// Gets a copy of these options with the <see cref="SequencePool"/> property set to a new value.
        /// </summary>
        /// <param name="pool">The new value for the <see cref="SequencePool"/> property.</param>
        /// <returns>The new instance.</returns>
        public MessagePackSerializerOptions WithPool(SequencePool pool)
        {
            if (pool is null)
            {
                throw new ArgumentNullException(nameof(pool));
            }

            if (this.SequencePool == pool)
            {
                return this;
            }

            var result = this.Clone();
            result.SequencePool = pool;
            return result;
        }

        /// <summary>
        /// Checks whether a specific given type may be deserialized, disregarding generic type arguments or array element types.
        /// </summary>
        /// <param name="type">The type to be instantiated.</param>
        /// <exception cref="TypeAccessException">Thrown if the <paramref name="type"/> is not allowed to be deserialized.</exception>
        /// <remarks>
        /// <para>
        /// This method provides a means for an important security mitigation when using the Typeless formatter to prevent untrusted messagepack from
        /// deserializing objects that may be harmful if instantiated, disposed or finalized.
        /// The default implementation throws for only a few known dangerous types.
        /// Applications that deserialize from untrusted sources should override this method and throw if the type is not among the expected set.
        /// </para>
        /// <para>
        /// This method is called from the default implementation of <see cref="ThrowIfDeserializingTypeIsDisallowed(Type)"/>
        /// for the top-level type and again for each generic type argument or array element type.
        /// </para>
        /// </remarks>
        protected virtual void ThrowIfDeserializingTypeIsDisallowedCore(Type type)
        {
            if (type.FullName is string fullName && DisallowedTypes.Contains(fullName))
            {
                throw new MessagePackSerializationException($"Deserialization attempted to create the type {fullName} which is not allowed.");
            }
        }

        /// <summary>
        /// Creates a clone of this instance with the same properties set.
        /// </summary>
        /// <returns>The cloned instance. Guaranteed to be a new instance.</returns>
        /// <exception cref="NotSupportedException">Thrown if this instance is a derived type that doesn't override this method.</exception>
        protected virtual MessagePackSerializerOptions Clone()
        {
            if (this.GetType() != typeof(MessagePackSerializerOptions))
            {
                throw new NotSupportedException($"The derived type {this.GetType().FullName} did not override the {nameof(Clone)} method as required.");
            }

            return new MessagePackSerializerOptions(this);
        }

#if !DYNAMICCODEDUMPER
        private static class MessagePackSerializerOptionsDefaultSettingsLazyInitializationHelper
        {
            public static readonly MessagePackSerializerOptions Standard = new MessagePackSerializerOptions(Resolvers.StandardResolver.Instance);
        }
#endif
    }
}
