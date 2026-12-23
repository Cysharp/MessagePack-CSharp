using System.Diagnostics.CodeAnalysis;

namespace MessagePack;

public static partial class MessagePackSerializer
{
    const int DeserializeScratchSize = 64;

    /// <summary>Deserializes a value from the MessagePack bytes in <paramref name="source"/>.</summary>
    [RequiresDynamicCode(MessagePackFormatterFactory.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(MessagePackFormatterFactory.RequiresUnreferencedCodeMessage)]
    public static T Deserialize<T>(ReadOnlySpan<byte> source)
    {
        return Deserialize<T>(source, MessagePackSerializerOptions.Default);
    }

    /// <inheritdoc cref="Deserialize{T}(ReadOnlySpan{byte})"/>
    public static T Deserialize<T>(ReadOnlySpan<byte> source, MessagePackSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        T result = default!;
        Deserialize(source, ref result, options);
        return result;
    }

    /// <summary>
    /// Deserializes from <paramref name="source"/> into an existing instance.
    /// A non-null <paramref name="value"/> is reused, so pooled objects avoid the result allocation.
    /// </summary>
    [RequiresDynamicCode(MessagePackFormatterFactory.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(MessagePackFormatterFactory.RequiresUnreferencedCodeMessage)]
    public static void Deserialize<T>(ReadOnlySpan<byte> source, ref T value)
    {
        Deserialize(source, ref value, MessagePackSerializerOptions.Default);
    }

    /// <inheritdoc cref="Deserialize{T}(ReadOnlySpan{byte}, ref T)"/>
    public static void Deserialize<T>(ReadOnlySpan<byte> source, ref T value, MessagePackSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var processor = options.MessageProcessor;
        if (processor != null)
        {
            if (options.RejectTrailingData && processor.DefinesMessageBoundaries)
            {
                RejectDataAfterContainer(processor, source);
            }
            if (processor.TryDecode(source, out var decoded))
            {
                try
                {
                    if (options.RejectTrailingData && !processor.DefinesMessageBoundaries)
                    {
                        RejectTrailingData(MessageLength(source), source.Length);
                    }
                    DeserializeDecoded(ref value, in decoded, source, options, options.RejectTrailingData);
                }
                finally
                {
                    decoded.Dispose();
                }
                return;
            }
        }

        DeserializeUnframed(source, ref value, options, options.RejectTrailingData);
    }

    // A decoded message or the bin inside MessagePackAny is already plain MessagePack.
    internal static void DeserializeUnframed<T>(ReadOnlySpan<byte> source, ref T value, MessagePackSerializerOptions options, bool rejectTrailingData)
    {
        var state = new DeserializeState(options.MaxDepth, source.Length);
        var consumed = DeserializeSpanCore(ref value, source, options, ref state);
        if (rejectTrailingData)
        {
            RejectTrailingData(consumed, source.Length);
        }
    }

    // RejectTrailingData: the input is one message and nothing else. Without an envelope the formatter's own consumption
    // says so. Under a processor there are two levels. The envelope: of a processor that defines its own message
    // boundaries (a compression container) the processor finds the end, before anything is decoded; any other
    // processor's envelope is a MessagePack value, whose end the serializer finds itself, so such a processor needs no
    // code for this. The content: read like a message without envelope.
    static void RejectTrailingData(long consumed, long length)
    {
        if (consumed != length)
        {
            ThrowTrailingData(consumed, length);
        }
    }

    [DoesNotReturn]
    static void ThrowTrailingData(long consumed, long length)
    {
        var extra = length - consumed;
        throw new MessagePackSerializationException($"The message ends after {consumed} of the {length} bytes given: {extra} more byte{(extra == 1 ? "" : "s")} follow{(extra == 1 ? "s" : "")}, which MessagePackSerializerOptions.RejectTrailingData refuses.");
    }

    // the length of the MessagePack value the source starts with
    static unsafe long MessageLength(ReadOnlySpan<byte> source)
    {
#if NET9_0_OR_GREATER
        var buffer = new ReadOnlySpanReadBuffer(source);
        try
        {
            buffer.Skip();
            return buffer.BytesConsumed;
        }
        finally
        {
            buffer.Dispose();
        }
#else
        fixed (byte* pointer = source)
        {
            var buffer = new CompatibleReadOnlySpanReadBuffer(pointer, source.Length);
            try
            {
                buffer.Skip();
                return buffer.BytesConsumed;
            }
            finally
            {
                buffer.Dispose();
            }
        }
#endif
    }

    [SkipLocalsInit]
    static long MessageLength(in ReadOnlySequence<byte> source)
    {
        if (source.IsSingleSegment)
        {
            return MessageLength(source.FirstSpan);
        }
#if NET9_0_OR_GREATER
        Span<byte> scratch = stackalloc byte[DeserializeScratchSize];
        var buffer = new ReadOnlySequenceReadBuffer(source, scratch);
#else
        var buffer = new CompatibleReadOnlySequenceReadBuffer(in source);
#endif
        try
        {
            buffer.Skip();
            return buffer.BytesConsumed;
        }
        finally
        {
            buffer.Dispose();
        }
    }

    // TryFindMessageEnd takes a sequence; the span is lent to it through a memory manager for the length of the call
    static unsafe void RejectDataAfterContainer(MessagePackMessageProcessor processor, ReadOnlySpan<byte> source)
    {
        fixed (byte* pointer = source)
        {
            var sequence = new ReadOnlySequence<byte>(new PinnedSpanMemory(pointer, source.Length).Memory);
            RejectDataAfterContainer(processor, in sequence);
        }
    }

    static void RejectDataAfterContainer(MessagePackMessageProcessor processor, in ReadOnlySequence<byte> source)
    {
        // false: the container is not complete, which the decode reports in its own words
        if (processor.TryFindMessageEnd(in source, out var length))
        {
            RejectTrailingData(length, source.Length);
        }
    }

    sealed unsafe class PinnedSpanMemory : MemoryManager<byte>
    {
        readonly byte* pointer;
        readonly int length;

        public PinnedSpanMemory(byte* pointer, int length)
        {
            this.pointer = pointer;
            this.length = length;
        }

        public override Span<byte> GetSpan() => new(pointer, length);

        public override MemoryHandle Pin(int elementIndex = 0) => new(pointer + elementIndex);

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing)
        {
        }
    }

#if NET9_0_OR_GREATER

    /// <summary>
    /// Deserializes one value straight from a read buffer and leaves the following bytes unconsumed, for reading MessagePack embedded inside another protocol.
    /// Options with a MessageProcessor are rejected, since the processor needs the complete message and this entry never sees it.
    /// A type whose formatter comes from a netstandard-only library throws here instead of rerouting to the Compatible buffers as the whole-message entries do; multi-target that library with net9.0.
    /// </summary>
    [RequiresDynamicCode(MessagePackFormatterFactory.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(MessagePackFormatterFactory.RequiresUnreferencedCodeMessage)]
    public static T Deserialize<TReadBuffer, T>(ref TReadBuffer buffer)
        where TReadBuffer : struct, IReadBuffer, allows ref struct
    {
        return Deserialize<TReadBuffer, T>(ref buffer, MessagePackSerializerOptions.Default);
    }

    /// <inheritdoc cref="Deserialize{TReadBuffer, T}(ref TReadBuffer)"/>
    public static T Deserialize<TReadBuffer, T>(ref TReadBuffer buffer, MessagePackSerializerOptions options)
        where TReadBuffer : struct, IReadBuffer, allows ref struct
    {
        ArgumentNullException.ThrowIfNull(options);
        T value = default!;
        Deserialize(ref buffer, ref value, options);
        return value;
    }

    /// <inheritdoc cref="Deserialize{TReadBuffer, T}(ref TReadBuffer)"/>
    [RequiresDynamicCode(MessagePackFormatterFactory.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(MessagePackFormatterFactory.RequiresUnreferencedCodeMessage)]
    public static void Deserialize<TReadBuffer, T>(ref TReadBuffer buffer, ref T value)
        where TReadBuffer : struct, IReadBuffer, allows ref struct
    {
        Deserialize(ref buffer, ref value, MessagePackSerializerOptions.Default);
    }

    /// <inheritdoc cref="Deserialize{TReadBuffer, T}(ref TReadBuffer)"/>
    public static void Deserialize<TReadBuffer, T>(ref TReadBuffer buffer, ref T value, MessagePackSerializerOptions options)
        where TReadBuffer : struct, IReadBuffer, allows ref struct
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.MessageProcessor != null)
        {
            ThrowMessageProcessorNotApplicable();
        }
        var state = new DeserializeState(options.MaxDepth, buffer.BytesRemaining);
        options.Resolver.GetFormatter<ArrayPoolListWriteBuffer, TReadBuffer, T>().Deserialize(ref buffer, ref state, ref value);
    }

#endif

    /// <summary>Deserializes a value from the MessagePack bytes in <paramref name="source"/>.</summary>
    [RequiresDynamicCode(MessagePackFormatterFactory.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(MessagePackFormatterFactory.RequiresUnreferencedCodeMessage)]
    public static T Deserialize<T>(in ReadOnlySequence<byte> source)
    {
        return Deserialize<T>(source, MessagePackSerializerOptions.Default);
    }

    /// <inheritdoc cref="Deserialize{T}(in ReadOnlySequence{byte})"/>
    public static T Deserialize<T>(in ReadOnlySequence<byte> source, MessagePackSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        T result = default!;
        Deserialize(source, ref result, options);
        return result;
    }

    /// <summary>
    /// Deserializes from <paramref name="source"/> into an existing instance.
    /// A non-null <paramref name="value"/> is reused, so pooled objects avoid the result allocation.
    /// </summary>
    [RequiresDynamicCode(MessagePackFormatterFactory.RequiresDynamicCodeMessage)]
    [RequiresUnreferencedCode(MessagePackFormatterFactory.RequiresUnreferencedCodeMessage)]
    public static void Deserialize<T>(in ReadOnlySequence<byte> source, ref T value)
    {
        Deserialize(source, ref value, MessagePackSerializerOptions.Default);
    }

    /// <inheritdoc cref="Deserialize{T}(in ReadOnlySequence{byte}, ref T)"/>
    public static void Deserialize<T>(in ReadOnlySequence<byte> source, ref T value, MessagePackSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        DeserializeSequence(in source, ref value, options, options.RejectTrailingData);
    }

    // rejectTrailingData: the option, for the entry that is given the whole input. The PipeReader entries pass false:
    // they hand over the one message they located and leave what follows it to the caller, by contract, and the
    // option does not reach inside that message either (the sync Stream entry never looked there; 4.1.0's async
    // entries did, so the same framed data was a value through one and an exception through the other)
    static void DeserializeSequence<T>(in ReadOnlySequence<byte> source, ref T value, MessagePackSerializerOptions options, bool rejectTrailingData)
    {
        var processor = options.MessageProcessor;
        if (processor != null)
        {
            if (rejectTrailingData && processor.DefinesMessageBoundaries)
            {
                RejectDataAfterContainer(processor, in source);
            }
            if (processor.TryDecode(in source, out var decoded))
            {
                try
                {
                    if (rejectTrailingData && !processor.DefinesMessageBoundaries)
                    {
                        RejectTrailingData(MessageLength(in source), source.Length);
                    }
                    DeserializeDecoded(ref value, in decoded, source, options, rejectTrailingData);
                }
                finally
                {
                    decoded.Dispose();
                }
                return;
            }
        }

        var state = new DeserializeState(options.MaxDepth, source.Length);
        var consumed = DeserializeSequenceOrSpan(ref value, in source, options, ref state);
        if (rejectTrailingData)
        {
            RejectTrailingData(consumed, source.Length);
        }
    }

    // the cores take the state their caller built for exactly the bytes they are given (a single message), or, for
    // an element stream, the one state of the whole array, re-budgeted per element by the stream (DeserializeElement)
    static long DeserializeSequenceOrSpan<T>(ref T value, in ReadOnlySequence<byte> source, MessagePackSerializerOptions options, ref DeserializeState state)
    {
        return source.IsSingleSegment
            ? DeserializeSpanCore(ref value, source.FirstSpan, options, ref state)
            : DeserializeSequenceCore(ref value, source, options, ref state);
    }

    // returns the bytes consumed by the value; the sync entry points ignore it, the async completed-reader fast path advances the PipeReader by it
    static unsafe long DeserializeSpanCore<T>(ref T value, ReadOnlySpan<byte> source, MessagePackSerializerOptions options, ref DeserializeState state)
    {
#if NET9_0_OR_GREATER
        if (!options.Resolver.TryGetFormatter<ArrayPoolListWriteBuffer, ReadOnlySpanReadBuffer, T>(out var formatter))
        {
            return DeserializeSpanCompatible(ref value, source, options, ref state);
        }

        var buffer = new ReadOnlySpanReadBuffer(source);
        try
        {
            formatter.Deserialize(ref buffer, ref state, ref value);
            return buffer.BytesConsumed;
        }
        finally
        {
            buffer.Dispose();
        }

        static long DeserializeSpanCompatible(ref T value, ReadOnlySpan<byte> source, MessagePackSerializerOptions options, ref DeserializeState state)
#endif
        {
            // The Compatible read buffer reads through a fixed view of the caller's span, so the whole deserialization
            // runs inside the fixed scope (an empty source pins to null, which PointerSpan represents as an empty window).
            fixed (byte* pointer = source)
            {
                var buffer = new CompatibleReadOnlySpanReadBuffer(pointer, source.Length);
                try
                {
                    options.Resolver.GetFormatter<CompatibleArrayPoolListWriteBuffer, CompatibleReadOnlySpanReadBuffer, T>().Deserialize(ref buffer, ref state, ref value);
                    return buffer.BytesConsumed;
                }
                finally
                {
                    buffer.Dispose();
                }
            }
        }
    }

    /// <inheritdoc cref="DeserializeSpanCore{T}(ref T, ReadOnlySpan{byte}, MessagePackSerializerOptions, ref DeserializeState)"/>
    [SkipLocalsInit]
    static long DeserializeSequenceCore<T>(ref T value, in ReadOnlySequence<byte> source, MessagePackSerializerOptions options, ref DeserializeState state)
    {
#if NET9_0_OR_GREATER
        if (!options.Resolver.TryGetFormatter<ArrayPoolListWriteBuffer, ReadOnlySequenceReadBuffer, T>(out var formatter))
        {
            return DeserializeSequenceCompatible(ref value, in source, options, ref state);
        }

        Span<byte> scratch = stackalloc byte[DeserializeScratchSize];
        var buffer = new ReadOnlySequenceReadBuffer(source, scratch);
        try
        {
            formatter.Deserialize(ref buffer, ref state, ref value);
            return buffer.BytesConsumed;
        }
        finally
        {
            buffer.Dispose();
        }

        static long DeserializeSequenceCompatible(ref T value, in ReadOnlySequence<byte> source, MessagePackSerializerOptions options, ref DeserializeState state)
#endif
        {
            // the Compatible tier windows each segment as ReadOnlyMemory (pin-free) and stitches through its rented temp,
            // with no caller scratch involved
            var buffer = new CompatibleReadOnlySequenceReadBuffer(in source);
            try
            {
                options.Resolver.GetFormatter<CompatibleArrayPoolListWriteBuffer, CompatibleReadOnlySequenceReadBuffer, T>().Deserialize(ref buffer, ref state, ref value);
                return buffer.BytesConsumed;
            }
            finally
            {
                buffer.Dispose();
            }
        }
    }

    // rejectTrailingData: the content of the envelope has to be one value and nothing else (the whole-input entries
    // under RejectTrailingData; the Stream entries pass false)
    static void DeserializeDecoded<T>(ref T value, in DecodedMessage decoded, ReadOnlySpan<byte> source, MessagePackSerializerOptions options, bool rejectTrailingData = false)
    {
        switch (decoded)
        {
            case DecodedMessage.SourceSlice slice:
                CheckSourceSlice(slice, source.Length);
                var sliced = source.Slice(slice.Offset, slice.Length);
                DeserializeUnframed(sliced, ref value, options, rejectTrailingData);
                break;
            case DecodedMessage.Buffer buffer:
                DeserializeBuffer(ref value, in buffer, options, rejectTrailingData);
                break;
            default:
                throw new InvalidOperationException("The message processor returned an empty DecodedMessage.");
        }
    }

    static void DeserializeDecoded<T>(ref T value, in DecodedMessage decoded, in ReadOnlySequence<byte> source, MessagePackSerializerOptions options, bool rejectTrailingData = false)
    {
        switch (decoded)
        {
            case DecodedMessage.SourceSlice slice:
                CheckSourceSlice(slice, source.Length);
                var sliced = source.Slice(slice.Offset, slice.Length);
                var state = new DeserializeState(options.MaxDepth, sliced.Length);
                var consumed = DeserializeSequenceOrSpan(ref value, in sliced, options, ref state);
                if (rejectTrailingData)
                {
                    RejectTrailingData(consumed, sliced.Length);
                }
                break;
            case DecodedMessage.Buffer buffer:
                DeserializeBuffer(ref value, in buffer, options, rejectTrailingData);
                break;
            default:
                throw new InvalidOperationException("The message processor returned an empty DecodedMessage.");
        }
    }

    static void DeserializeBuffer<T>(ref T value, in DecodedMessage.Buffer buffer, MessagePackSerializerOptions options, bool rejectTrailingData)
    {
        var sequence = buffer.Sequence;
        var state = new DeserializeState(options.MaxDepth, sequence.Length);
        var consumed = DeserializeSequenceOrSpan(ref value, in sequence, options, ref state);
        if (rejectTrailingData)
        {
            RejectTrailingData(consumed, sequence.Length);
        }
    }

    // a slice outside the source is a processor bug, not a data error
    static void CheckSourceSlice(DecodedMessage.SourceSlice slice, long sourceLength)
    {
        if ((long)slice.Offset + slice.Length > sourceLength)
        {
            throw new InvalidOperationException($"The message processor returned a source slice ({slice.Offset}, {slice.Length}) outside the {sourceLength}-byte source.");
        }
    }
}
