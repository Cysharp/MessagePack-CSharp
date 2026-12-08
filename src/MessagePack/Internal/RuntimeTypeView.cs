using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;

namespace MessagePack;

/// <summary>
/// The type the runtime-type paths (an <see cref="object"/> slot, Typeless, <c>Serialize(value.GetType(), ...)</c>)
/// serialize a value as. A frozen collection's runtime type is a BCL-internal implementation
/// (<c>SmallValueTypeComparableFrozenSet&lt;int&gt;</c> behind <c>ToFrozenSet()</c>) that no factory recognizes and
/// whose name must not reach the Typeless wire; its public base is what serializes. A <see cref="Type"/> value is a
/// <c>System.RuntimeType</c> the same way (the opt-in TypeFormatterFactory serves <see cref="Type"/>).
/// A collection expression assigned to <c>IReadOnlyList&lt;T&gt;</c>, <c>IReadOnlyCollection&lt;T&gt;</c> or
/// <c>IEnumerable&lt;T&gt;</c> is one more: its runtime type is a list the compiler synthesizes into the user's assembly,
/// with no constructor a formatter could use and no members, and the <c>IReadOnlyList&lt;T&gt;</c> it implements is
/// what serializes.
/// </summary>
static class RuntimeTypeView
{
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "GetInterfaces only looks for the IReadOnlyList<T> of a compiler-synthesized list; if trimming removed that interface from the type, the type is returned as it is and is served, or refused, exactly as before this view existed")]
    public static Type Normalize(Type type)
    {
        if (type.IsVisible)
        {
            return type;
        }
        if (typeof(Type).IsAssignableFrom(type))
        {
            return typeof(Type);
        }
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType)
            {
                var definition = current.GetGenericTypeDefinition();
                if (definition == typeof(FrozenSet<>) || definition == typeof(FrozenDictionary<,>))
                {
                    return current;
                }
            }
        }
        if (type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
        {
            // what a collection expression is at run time (<>z__ReadOnlyArray<T> and its siblings), told by its shape
            // and not by those names: a compiler-generated type that is a list. An iterator (yield) is compiler-
            // generated too but only an IEnumerable<T>, and a non-visible list of the user's own is not compiler-
            // generated: neither is touched.
            Type? list = null;
            foreach (var implemented in type.GetInterfaces())
            {
                if (implemented.IsGenericType && implemented.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
                {
                    if (list is not null)
                    {
                        return type; // a list of two element types has no one list to serialize as
                    }
                    list = implemented;
                }
            }
            if (list is not null)
            {
                return list;
            }
        }
        return type;
    }
}
