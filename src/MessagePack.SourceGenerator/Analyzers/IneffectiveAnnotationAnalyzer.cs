using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace MessagePack.SourceGenerator.Analyzers;

/// <summary>
/// Annotations the serializer silently ignores: a member carrying both [Key] and [IgnoreMember] (ignore wins,
/// the key is dead), [Key]/[IgnoreMember] on a static member (statics never participate),
/// [Key]/[IgnoreMember] on a member of a struct or sealed class that carries neither [MessagePackObject] nor
/// [DataContract] (nothing can inherit it into an annotated hierarchy,
/// so the annotation can never take effect, unsealed classes are exempt: a base member's [Key] is honored through an
/// annotated derived type), [Key] on a [NonSerialized] field (the field is out in every mode, so the key is dead),
/// an int [Key] on a member of a type written as a map (the member is keyed by its name, the int is not used),
/// a [UnionTag] of an inheritance union that names an abstract type or an interface (no value has that runtime type),
/// and [Key] on a non-public member (or a property with a non-public getter) of a
/// [MessagePackObject] type without AllowPrivate = true (both tiers enumerate public members only there, v3 parity,
/// so the key is never read; AllowPrivate is a type-wide contract the author has to opt into explicitly).
/// MsgPack110 turns each silent no-op into a warning.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class IneffectiveAnnotationAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "MsgPack110";

    const string MessagePackObjectAttributeName = "MessagePack.MessagePackObjectAttribute";
    const string KeyAttributeName = "MessagePack.KeyAttribute";
    const string IgnoreMemberAttributeName = "MessagePack.IgnoreMemberAttribute";
    const string IgnoreDataMemberAttributeName = "System.Runtime.Serialization.IgnoreDataMemberAttribute";
    const string DataContractAttributeName = "System.Runtime.Serialization.DataContractAttribute";
    const string NonSerializedAttributeName = "System.NonSerializedAttribute";

    static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        "Annotation has no effect",
        "{0}",
        "MessagePack.SourceGenerator",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "An annotation the serializer never reads is a latent bug: the member serializes (or not) contrary to what the code says. The analyzer flags the combinations both tiers silently ignore.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSymbolAction(AnalyzeMember, SymbolKind.Property, SymbolKind.Field);
        context.RegisterSymbolAction(AnalyzeUnionRoot, SymbolKind.NamedType);
    }

    // An inheritance union (an interface or an abstract class with [UnionTag]) writes a value under the tag of its
    // exact runtime type, in the generated formatter and in the reflection tier alike. No value's runtime type is
    // abstract or an interface, so a case that names one is never written. It reads like "the types below it are
    // covered", which they are not: a Leaf : Mid serialized as Root with [UnionTag(typeof(Mid), 0)] is no case of Root
    // (the generated formatter throws for it, the reflection tier writes nil). A pattern union is another matter: it
    // holds whatever is assignable to a case, so an interface case is an ordinary one there.
    static void AnalyzeUnionRoot(SymbolAnalysisContext context)
    {
        var root = (INamedTypeSymbol)context.Symbol;
        if (!(root.TypeKind == TypeKind.Interface || (root.TypeKind == TypeKind.Class && root.IsAbstract)))
        {
            return;
        }
        foreach (var attribute in root.GetAttributes())
        {
            if (!UnionParser.IsUnionTagAttribute(attribute.AttributeClass)
                || UnionParser.ResolveCaseType(attribute, root) is not INamedTypeSymbol caseType
                || !(caseType.TypeKind == TypeKind.Interface || caseType.IsAbstract))
            {
                continue;
            }
            var kind = caseType.TypeKind == TypeKind.Interface ? "an interface" : "abstract";
            var location = attribute.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation() ?? PickLocation(root);
            context.ReportDiagnostic(Diagnostic.Create(
                Rule,
                location,
                $"'{root.ToDisplayString()}': the [UnionTag] case type '{caseType.ToDisplayString()}' is {kind}; a value is written under the tag of its exact runtime type, which is never {kind}, so this case is never written and the types below it are not covered by it. Declare the concrete types on '{root.ToDisplayString()}'"));
        }
    }

    static void AnalyzeMember(SymbolAnalysisContext context)
    {
        var member = context.Symbol;
        var hasKey = false;
        var hasIgnore = false;
        int? intKey = null;
        foreach (var attribute in member.GetAttributes())
        {
            var name = attribute.AttributeClass?.ToDisplayString();
            if (ObjectParser.IsKeyAttribute(attribute.AttributeClass))
            {
                hasKey = true;
                if (attribute.ConstructorArguments.Length > 0 && attribute.ConstructorArguments[0].Kind != TypedConstantKind.Array && attribute.ConstructorArguments[0].Value is int key)
                {
                    intKey = key;
                }
            }
            hasIgnore |= ObjectParser.IsIgnoreAttribute(attribute.AttributeClass);
        }
        if (!hasKey && !hasIgnore)
        {
            return;
        }
        var annotation = hasKey && hasIgnore ? "[Key] and [IgnoreMember]" : hasKey ? "[Key]" : "[IgnoreMember]";

        if (hasKey && hasIgnore)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                Rule,
                PickLocation(member),
                $"'{member.ContainingType.ToDisplayString()}.{member.Name}' carries both [Key] and [IgnoreMember]; the member is ignored and the key is dead, so remove one of them"));
            return;
        }

        if (member.IsStatic)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                Rule,
                PickLocation(member),
                $"'{member.ContainingType.ToDisplayString()}.{member.Name}' is static; static members never serialize, so its {annotation} has no effect"));
            return;
        }

        // a struct or sealed class cannot be inherited into an annotated hierarchy,
        // so a [Key] without [MessagePackObject]/[DataContract] on the type is provably dead,
        // [Key] means nothing to contractless either. [IgnoreMember] is exempt (the contractless tier honors it),
        // and so is an unsealed class (a derived [MessagePackObject] type honors a base member's [Key]).
        var containingType = member.ContainingType;
        if (hasKey
            && (containingType.TypeKind == TypeKind.Struct || (containingType.TypeKind == TypeKind.Class && containingType.IsSealed))
            && !HasTypeAnnotation(containingType))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                Rule,
                PickLocation(member),
                $"'{member.ContainingType.ToDisplayString()}' carries neither [MessagePackObject] nor [DataContract] and cannot serve as a base type, so the [Key] on '{member.Name}' has no effect"));
            return;
        }

        // [NonSerialized] takes a field out in every mode, keyed or not (ObjectParser and ReflectionObjectFormatter
        // alike, and v3 before them). The attribute is often there for another serializer while the field is meant to
        // be written by this one (issue 2214), which a property forwarding to the field does. Ahead of the
        // accessibility check below: AllowPrivate would not bring the field back.
        if (hasKey && member is IFieldSymbol && ObjectParser.HasAttribute(member, NonSerializedAttributeName))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                Rule,
                PickLocation(member),
                $"'{member.ContainingType.ToDisplayString()}.{member.Name}' carries [Key] and [NonSerialized]; a [NonSerialized] field is never serialized, so the [Key] has no effect. To serialize the value, move the [Key] to a property that reads and writes this field; otherwise remove the [Key]"));
            return;
        }

        // discovery without AllowPrivate takes public members with a public getter only (ObjectParser and
        // ReflectionObjectFormatter alike), so a [Key] on anything else is never read. Only the member's own
        // declaring type's [MessagePackObject] is judged: that attribute's AllowPrivate is what governs its members
        if (hasKey && !IsPubliclyReadable(member) && FindMessagePackObjectAttribute(containingType) is { } objectAttribute
            && !ReadAllowPrivate(objectAttribute))
        {
            var reason = member is IPropertySymbol { DeclaredAccessibility: Accessibility.Public } ? "its getter is not public" : "it is not public";
            context.ReportDiagnostic(Diagnostic.Create(
                Rule,
                PickLocation(member),
                $"'{member.ContainingType.ToDisplayString()}.{member.Name}' carries [Key] but {reason}; without [MessagePackObject(AllowPrivate = true)] (on a partial type) non-public members are skipped, so the [Key] has no effect. Set AllowPrivate = true, make the member public, or remove the [Key]"));
            return;
        }

        // A type written as a map keys its members by name, and an int [Key] on one of them is not used: the name wins
        // (v3's rule, kept by ObjectParser and ReflectionObjectFormatter). Int and string keys on one type are MsgPack002;
        // this is the same mix, tolerated for v3's sake, so it is said as a warning. A string [Key] is the member's
        // key there and is fine. Only the member's own declaring type's [MessagePackObject] is judged.
        if (intKey is { } unused && FindMessagePackObjectAttribute(containingType) is { } mapAttribute && IsWrittenAsAMap(mapAttribute))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                Rule,
                PickLocation(member),
                $"'{member.ContainingType.ToDisplayString()}.{member.Name}' carries [Key({unused})], but '{member.ContainingType.ToDisplayString()}' is written as a map keyed by member names ([MessagePackObject(true)] or a KeyNamingPolicy), where an int key is not used: the member is keyed by its name. Remove the [Key], or give it a string key"));
        }
    }

    // the bool overload with true, or the KeyNamingPolicy overload (an int-typed argument), which implies it
    internal static bool IsWrittenAsAMap(AttributeData objectAttribute) =>
        objectAttribute.ConstructorArguments.Length > 0 && objectAttribute.ConstructorArguments[0].Value is true or int;

    static bool IsPubliclyReadable(ISymbol member) => member switch
    {
        IPropertySymbol property => property.DeclaredAccessibility == Accessibility.Public
            && property.GetMethod is { DeclaredAccessibility: Accessibility.Public },
        IFieldSymbol field => field.DeclaredAccessibility == Accessibility.Public,
        _ => true,
    };

    internal static AttributeData? FindMessagePackObjectAttribute(INamedTypeSymbol type)
    {
        foreach (var attribute in type.GetAttributes())
        {
            if (attribute.AttributeClass?.ToDisplayString() == MessagePackObjectAttributeName)
            {
                return attribute;
            }
        }
        return null;
    }

    static bool ReadAllowPrivate(AttributeData attribute)
    {
        foreach (var named in attribute.NamedArguments)
        {
            if (named.Key == "AllowPrivate" && named.Value.Value is true)
            {
                return true;
            }
        }
        return false;
    }

    static bool HasTypeAnnotation(INamedTypeSymbol type)
    {
        foreach (var attribute in type.GetAttributes())
        {
            for (var attributeType = attribute.AttributeClass; attributeType is not null; attributeType = attributeType.BaseType)
            {
                var name = attributeType.ToDisplayString();
                if (name is MessagePackObjectAttributeName or DataContractAttributeName)
                {
                    return true;
                }
            }
        }
        // [MessagePackObject] inherits ([DataContract] does not): a sealed derived type of an annotated base is served by
        // the reflection tier through the base's attribute, so its [Key]s are not dead
        return FormatterSymbols.FindInheritedMessagePackObject(type) is not null;
    }

    internal static Location PickLocation(ISymbol symbol)
    {
        foreach (var location in symbol.Locations)
        {
            if (location.SourceTree is not null)
            {
                return location;
            }
        }
        return Location.None;
    }
}
