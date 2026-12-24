using System.Globalization;

namespace MessagePack;

/// <summary>
/// Adds a name accepted when reading an enum member as a string. Repeat this attribute for each old name.
/// Writing still uses the member's name or its <c>[EnumMember(Value = "...")]</c> name.
/// Aliases have no effect on enums serialized as integers.
/// An alias must be distinct from all CLR names, serialized names and aliases under the formatter's comparison.
/// It cannot be empty, contain a comma, start or end in whitespace, or represent an integer.
/// </summary>
[AttributeUsage(AttributeTargets.Field, AllowMultiple = true, Inherited = false)]
#if MESSAGEPACK_SOURCE_GENERATOR
internal sealed class EnumAliasAttribute : Attribute
#else
public sealed class EnumAliasAttribute : Attribute
#endif
{
    /// <summary>The additional name accepted when reading the member.</summary>
    public string Name { get; }

    /// <summary>Accepts <paramref name="name"/> as an additional spelling of this enum member.</summary>
    public EnumAliasAttribute(string name)
    {
        this.Name = name ?? throw new ArgumentNullException(nameof(name));
    }

    // Enum.TryParse already accepts integer text and comma-separated names. An alias must not
    // intercept the output of an unnamed value or a flags combination.
    internal static bool IsValidName(string name) =>
        name.Length != 0 && name.Trim() == name && name.IndexOf(',') < 0
        && !long.TryParse(name, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
        && !ulong.TryParse(name, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);

    internal const string InvalidNameMessage = "Use a nonempty name without surrounding whitespace, commas or an integer value.";
}
