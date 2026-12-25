using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace MessagePack.SourceGenerator.Analyzers;

/// <summary>
/// A reservation is a compile-time check and nothing else, so one that the check never reaches protects nothing
/// while it reads as if it did: [ReservedKey] on a struct or sealed class without [MessagePackObject] (the source
/// generator checks reservations, and it never sees that type), a [ReservedKey] of the other kind than the type's keys
/// (an index on a type written as a map, a name on a type written as an array), and [ReservedUnionTag] on a type that
/// declares no [UnionTag]. MsgPack118 is an error, as the reuse it fails to catch is (MsgPack033): the attribute has
/// no other purpose, so there is no reading under which the declaration is what its author meant.
/// Only what is certain is reported: an unsealed class without [MessagePackObject] may be the base of an annotated
/// type (which checks the reservations it inherits), and a type whose members show no key of either kind may get
/// its first one later.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class UncheckedReservationAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "MsgPack118";

    const string KeyAttributeName = "MessagePack.KeyAttribute";
    const string ReservedKeyAttributeName = "MessagePack.ReservedKeyAttribute";
    const string ReservedUnionTagAttributeName = "MessagePack.ReservedUnionTagAttribute";

    static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        "Reservation is never checked",
        "{0}",
        "MessagePack.SourceGenerator",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A reservation only exists to be compared with the keys or tags in use. One that is never compared leaves the retired key or tag free to be reused, without any diagnostic.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSymbolAction(AnalyzeType, SymbolKind.NamedType);
    }

    static void AnalyzeType(SymbolAnalysisContext context)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        List<AttributeData>? reservedKeys = null;
        List<AttributeData>? reservedTags = null;
        var hasUnionTag = false;
        foreach (var attribute in type.GetAttributes())
        {
            var name = attribute.AttributeClass?.ToDisplayString();
            if (name == ReservedKeyAttributeName)
            {
                (reservedKeys ??= new()).Add(attribute);
            }
            else if (name == ReservedUnionTagAttributeName)
            {
                (reservedTags ??= new()).Add(attribute);
            }
            else
            {
                hasUnionTag |= UnionParser.IsUnionTagAttribute(attribute.AttributeClass);
            }
        }
        if (reservedKeys is null && reservedTags is null)
        {
            return;
        }

        var typeName = type.ToDisplayString();
        if (reservedTags is not null && !hasUnionTag)
        {
            foreach (var attribute in reservedTags)
            {
                Report(attribute, $"'{typeName}' declares no [UnionTag], so its [ReservedUnionTag] reserves nothing. A tag is reserved on the union root that declares the cases; to retire a member key, use [ReservedKey]");
            }
        }
        if (reservedKeys is null)
        {
            return;
        }

        var objectAttribute = IneffectiveAnnotationAnalyzer.FindMessagePackObjectAttribute(type);
        if (objectAttribute is null)
        {
            if (type.TypeKind == TypeKind.Struct || type.IsSealed)
            {
                foreach (var attribute in reservedKeys)
                {
                    Report(attribute, $"'{typeName}' does not carry [MessagePackObject] and cannot serve as a base type, so its [ReservedKey] is never checked: the source generator compares reservations with the keys of [MessagePackObject] types, and the reflection tier does not look at them");
                }
            }
            return;
        }

        // null: no member says which kind of key the type has
        bool? intKeyed = IneffectiveAnnotationAnalyzer.IsWrittenAsAMap(objectAttribute) ? false : DeclaredKeyKind(type);
        if (intKeyed is not { } arrayType)
        {
            return;
        }
        foreach (var attribute in reservedKeys)
        {
            if (attribute.ConstructorArguments.Length != 1 || attribute.ConstructorArguments[0].Kind != TypedConstantKind.Primitive)
            {
                continue;
            }
            switch (attribute.ConstructorArguments[0].Value)
            {
                case int index when !arrayType:
                    Report(attribute, $"'{typeName}' is written as a map keyed by names, where no member has an int key, so [ReservedKey({index})] reserves nothing. Reserve the serialized name of the removed member");
                    break;
                case string name when arrayType:
                    Report(attribute, $"'{typeName}' is written as an array keyed by index, where no member has a string key, so [ReservedKey(\"{name}\")] reserves nothing. Reserve the index of the removed member");
                    break;
            }
        }

        void Report(AttributeData attribute, string message) =>
            context.ReportDiagnostic(Diagnostic.Create(
                Rule,
                attribute.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation() ?? IneffectiveAnnotationAnalyzer.PickLocation(type),
                message));
    }

    // true: int keys, false: string keys, null: none or both (MsgPack002 speaks about a mix). Read off [Key] itself
    // only: a derived attribute may not pass its first argument on as the key.
    static bool? DeclaredKeyKind(INamedTypeSymbol type)
    {
        var sawInt = false;
        var sawString = false;
        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var member in current.GetMembers())
            {
                if (member is not (IPropertySymbol or IFieldSymbol))
                {
                    continue;
                }
                foreach (var attribute in member.GetAttributes())
                {
                    if (attribute.AttributeClass?.ToDisplayString() == KeyAttributeName
                        && attribute.ConstructorArguments.Length == 1
                        && attribute.ConstructorArguments[0].Kind == TypedConstantKind.Primitive)
                    {
                        sawInt |= attribute.ConstructorArguments[0].Value is int;
                        sawString |= attribute.ConstructorArguments[0].Value is string;
                    }
                }
            }
        }
        return sawInt == sawString ? null : sawInt;
    }
}
