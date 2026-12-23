using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace MessagePack.SourceGenerator.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class MessagePackTypeIdAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "MsgPack117";

    static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        "Invalid MessagePack type ID",
        "Invalid [MessagePackTypeId] on '{0}': {1}",
        "MessagePack.SourceGenerator",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A MessagePack type ID must be nonblank and identify a single non-generic type in the compilation.",
        customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static startContext =>
        {
            var attributeType = startContext.Compilation.GetTypeByMetadataName("MessagePack.MessagePackTypeIdAttribute");
            if (attributeType is null)
            {
                return;
            }

            // Collect once per symbol so partial declarations count once. At compilation end
            // every participant in a collision gets an error regardless of callback order.
            var declarations = new ConcurrentQueue<(string Id, INamedTypeSymbol Type, SyntaxReference Syntax)>();
            startContext.RegisterSymbolAction(context =>
            {
                var type = (INamedTypeSymbol)context.Symbol;
                foreach (var attribute in type.GetAttributes())
                {
                    if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, attributeType)
                        && attribute.ApplicationSyntaxReference is { } syntax
                        && attribute.ConstructorArguments.Length == 1
                        && attribute.ConstructorArguments[0] is { Kind: TypedConstantKind.Primitive } argument)
                    {
                        declarations.Enqueue((argument.Value as string ?? string.Empty, type, syntax));
                        break;
                    }
                }
            }, SymbolKind.NamedType);

            startContext.RegisterCompilationEndAction(context => ReportDiagnostics(context, declarations));
        });
    }

    static void ReportDiagnostics(CompilationAnalysisContext context,
        IEnumerable<(string Id, INamedTypeSymbol Type, SyntaxReference Syntax)> declarations)
    {
        foreach (var group in declarations.GroupBy(static d => d.Id, StringComparer.Ordinal))
        {
            var idError = string.IsNullOrWhiteSpace(group.Key) ? "the ID cannot be null, empty or whitespace"
                : group.Count() > 1 ? $"the ID '{group.Key}' is assigned to multiple types in this compilation"
                : null;
            foreach (var declaration in group)
            {
                var reason = declaration.Type.IsGenericType
                    ? "a generic type or a type nested in a generic type cannot declare an ID"
                    : idError;
                if (reason is not null)
                {
                    var location = Location.Create(declaration.Syntax.SyntaxTree, declaration.Syntax.Span);
                    context.ReportDiagnostic(Diagnostic.Create(Rule, location, declaration.Type.ToDisplayString(), reason));
                }
            }
        }
    }
}
