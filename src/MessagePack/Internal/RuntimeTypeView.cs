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
/// what serializes. So is a lazy sequence: a LINQ result is an iterator class of the framework, a <c>yield</c> method's
/// a state machine the compiler synthesizes, and the <c>IEnumerable&lt;T&gt;</c> it implements is what serializes
/// (the contractless tier took such a value for an object without members and wrote an empty map).
/// </summary>
static class RuntimeTypeView
{
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "GetInterfaces only looks for the IReadOnlyList<T> or IEnumerable<T> of a type nobody declared (a compiler-synthesized list, an iterator); if trimming removed that interface from the type, the type is returned as it is and is served, or refused, exactly as before this view existed")]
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
        if (IsNobodysDeclaration(type))
        {
            // A type the application did not write and cannot name, told by its shape and not by its name: a list
            // (what a collection expression is at run time, <>z__ReadOnlyArray<T> and its siblings) is served as that
            // list, any other sequence (a LINQ iterator, a yield state machine) as that sequence. Left alone: one that
            // is a list or a sequence of two element types (there is no one to serialize as), and a grouping, whose
            // key the elements alone would drop.
            Type? list = null;
            Type? sequence = null;
            foreach (var implemented in type.GetInterfaces())
            {
                if (!implemented.IsGenericType)
                {
                    continue;
                }
                var definition = implemented.GetGenericTypeDefinition();
                if (definition == typeof(IReadOnlyList<>))
                {
                    if (list is not null)
                    {
                        return type;
                    }
                    list = implemented;
                }
                else if (definition == typeof(IEnumerable<>))
                {
                    if (sequence is not null)
                    {
                        return type;
                    }
                    sequence = implemented;
                }
                else if (definition == typeof(IGrouping<,>))
                {
                    return type;
                }
            }
            return list ?? sequence ?? type;
        }
        return type;
    }

    // Compiler-generated (a collection expression's list, a yield state machine: both live in the user's assembly), or
    // declared by the core library or by LINQ (their iterators). A non-visible type of the application's own is its
    // own declaration: a list with a constructor is served as itself, and a sequence with members keeps them under
    // the contractless tier. A public type closed over a non-public argument (Dictionary<string, InternalEnum>,
    // List<InternalDto>) is not visible either, but it is a type the application named and asks back by that name:
    // it is served as itself (4.1.0 took it for an iterator, wrote the dictionary as an array of pairs and handed
    // Deserialize(typeof(List<InternalDto>), ...) an array).
    static bool IsNobodysDeclaration(Type type)
    {
        if (type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
        {
            return true;
        }
        if ((type.IsGenericType ? type.GetGenericTypeDefinition() : type).IsVisible)
        {
            return false;
        }
        var assembly = type.Assembly;
        return assembly == typeof(object).Assembly || assembly == typeof(Enumerable).Assembly;
    }
}
