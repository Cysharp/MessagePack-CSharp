#if NET9_0_OR_GREATER
namespace MessagePack.Formatters;

// Loops of their own for the collections of strings: string[], List<string> and Dictionary<string, V> with V one of
// string, int, long, double and bool.
//
// The collection formatters call the element formatter through its interface for every element. Under the JIT,
// dynamic PGO turns that into a direct call; a compiler ahead of time (Native AOT, IL2CPP) cannot. And where a type
// argument is a reference type the loop is code shared by all reference types, which reaches the formatter of T and
// the dictionary's slot through a lookup. So when the element formatters are the built-in ones (sealed classes: one type
// test each, the test generated code makes for a string member), the collection runs a loop here instead, which is
// written for string and calls the buffer directly. A formatter the chain supplied in place of a built-in one fails the
// test and is called as before, element by element, so the bytes and the extension points are what they were.
//
// Each loop is a method of its own, never inlined: inside the formatter's Serialize or Deserialize it would take from
// what the JIT inlines there for every other element type.
internal static class StringCollectionLoops<TWriteBuffer, TReadBuffer>
    where TWriteBuffer : struct, IWriteBuffer, allows ref struct
    where TReadBuffer : struct, IReadBuffer, allows ref struct
{
    /// <summary>
    /// Whether an array or a list of strings is written by <see cref="WriteStrings"/>: only where there is no JIT.
    /// Under the JIT, dynamic PGO has already made the per-element call a direct one, and the loop gains nothing for
    /// writing them. A constant for the JIT and for a compiler ahead of time alike, so only one of the two loops is compiled.
    /// </summary>
    public static bool UseWriteLoop
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => !RuntimeFeature.IsDynamicCodeCompiled;
    }

    /// <summary>Whether the elements are strings written and read by the built-in formatter.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsBuiltInString<T>(IMessagePackFormatter<TWriteBuffer, TReadBuffer, T> formatter) =>
        typeof(T) == typeof(string) && formatter is StringFormatter<TWriteBuffer, TReadBuffer>;

    /// <summary>Whether the values are of a type the entry loops write, served by the built-in formatter of that type.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsBuiltInValue<TValue>(IMessagePackFormatter<TWriteBuffer, TReadBuffer, TValue> formatter)
    {
        if (typeof(TValue) == typeof(int)) return formatter is Int32Formatter<TWriteBuffer, TReadBuffer>;
        if (typeof(TValue) == typeof(long)) return formatter is Int64Formatter<TWriteBuffer, TReadBuffer>;
        if (typeof(TValue) == typeof(double)) return formatter is DoubleFormatter<TWriteBuffer, TReadBuffer>;
        if (typeof(TValue) == typeof(bool)) return formatter is BooleanFormatter<TWriteBuffer, TReadBuffer>;
        return typeof(TValue) == typeof(string) && formatter is StringFormatter<TWriteBuffer, TReadBuffer>;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void WriteStrings(ref TWriteBuffer buffer, scoped ReadOnlySpan<string?> values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            buffer.WriteString(values[i]);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void ReadStrings(ref TReadBuffer buffer, scoped Span<string?> values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = buffer.ReadString();
        }
    }

    /// <summary>The entries of a map with string keys and values that <see cref="IsBuiltInValue"/> answered for.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void WriteStringKeyedEntries<TValue>(ref TWriteBuffer buffer, Dictionary<string, TValue> value)
    {
        if (typeof(TValue) == typeof(string))
        {
            foreach (var entry in Unsafe.As<Dictionary<string, string?>>(value))
            {
                buffer.WriteString(entry.Key);
                buffer.WriteString(entry.Value);
            }
            return;
        }
        foreach (var entry in value)
        {
            buffer.WriteString(entry.Key);
            var v = entry.Value;
            if (typeof(TValue) == typeof(int)) buffer.WriteInt32(Unsafe.As<TValue, int>(ref v));
            else if (typeof(TValue) == typeof(long)) buffer.WriteInt64(Unsafe.As<TValue, long>(ref v));
            else if (typeof(TValue) == typeof(double)) buffer.WriteDouble(Unsafe.As<TValue, double>(ref v));
            else buffer.WriteBoolean(Unsafe.As<TValue, bool>(ref v));
        }
    }

    /// <summary>
    /// Reads <paramref name="count"/> entries into <paramref name="result"/>, as DictionaryFormatter's own loop does:
    /// a nil key and a key read twice are errors of the data.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void ReadStringKeyedEntries<TValue>(ref TReadBuffer buffer, Dictionary<string, TValue> result, int count)
    {
        if (typeof(TValue) == typeof(string))
        {
            var strings = Unsafe.As<Dictionary<string, string?>>(result);
            for (int i = 0; i < count; i++)
            {
                var k = buffer.ReadString();
                MessagePackSerializationException.ThrowIfNullMapKey(k);
                ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(strings, k!, out var exists);
                if (exists)
                {
                    MessagePackSerializationException.ThrowDuplicateMapKey();
                }
                slot = buffer.ReadString();
            }
            return;
        }
        for (int i = 0; i < count; i++)
        {
            var k = buffer.ReadString();
            MessagePackSerializationException.ThrowIfNullMapKey(k);
            ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(result, k!, out var exists);
            if (exists)
            {
                MessagePackSerializationException.ThrowDuplicateMapKey();
            }
            if (typeof(TValue) == typeof(int)) Unsafe.As<TValue, int>(ref slot!) = buffer.ReadInt32();
            else if (typeof(TValue) == typeof(long)) Unsafe.As<TValue, long>(ref slot!) = buffer.ReadInt64();
            else if (typeof(TValue) == typeof(double)) Unsafe.As<TValue, double>(ref slot!) = buffer.ReadDouble();
            else Unsafe.As<TValue, bool>(ref slot!) = buffer.ReadBoolean();
        }
    }
}
#endif
