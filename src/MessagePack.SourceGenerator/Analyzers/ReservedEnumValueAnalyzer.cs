using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace MessagePack.SourceGenerator.Analyzers;

/// <summary>Check reservations on the enum itself, even when no generated object refers to it.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ReservedEnumValueAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "MsgPack116";

    static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        "Reserved enum value or name reused",
        "'{0}' reuses reserved enum {1}",
        "MessagePack.SourceGenerator",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Reusing a reserved enum value or name can give stored data a different meaning. Assign a new value or name to the member.");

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
        if (type.TypeKind != TypeKind.Enum)
        {
            return;
        }

        // Decimal represents every integral constant exactly, keeping -1 distinct from ulong.MaxValue.
        HashSet<decimal>? values = null;
        HashSet<string>? names = null;
        foreach (var attribute in type.GetAttributes())
        {
            if (attribute.AttributeClass?.ToDisplayString() != "MessagePack.ReservedEnumValueAttribute"
                || attribute.ConstructorArguments.Length != 1
                || attribute.ConstructorArguments[0].Kind != TypedConstantKind.Primitive)
            {
                continue;
            }

            var argument = attribute.ConstructorArguments[0].Value;
            if (argument is string name)
            {
                (names ??= new(StringComparer.Ordinal)).Add(name);
            }
            else if (argument is long or ulong)
            {
                (values ??= new()).Add(Convert.ToDecimal(argument, CultureInfo.InvariantCulture));
            }
        }
        if (values is null && names is null)
        {
            return;
        }

        foreach (var member in type.GetMembers())
        {
            if (member is not IFieldSymbol { IsStatic: true, ConstantValue: { } value } field)
            {
                continue;
            }

            // The compiler also supplies the constant for members with implicit numbering.
            if (values is not null && values.Contains(Convert.ToDecimal(value, CultureInfo.InvariantCulture)))
            {
                Report(field, $"value {value}");
            }
            if (names is not null)
            {
                // Check all accepted spellings, including aliases used only on read.
                if (names.Contains(field.Name))
                {
                    Report(field, $"name '{field.Name}'");
                }
                if (ObjectParser.EnumMemberValue(field) is { } alias && alias != field.Name && names.Contains(alias))
                {
                    Report(field, $"name '{alias}'");
                }
                foreach (var readName in ObjectParser.ReadAliases(field, "MessagePack.EnumAliasAttribute"))
                {
                    if (names.Contains(readName))
                    {
                        Report(field, $"name '{readName}'");
                    }
                }
            }
        }

        void Report(IFieldSymbol field, string conflict) =>
            context.ReportDiagnostic(Diagnostic.Create(Rule, field.Locations[0], field.ToDisplayString(), conflict));
    }
}
