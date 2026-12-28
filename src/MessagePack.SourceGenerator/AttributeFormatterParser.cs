using Microsoft.CodeAnalysis;

namespace MessagePack.SourceGenerator;

/// <summary>
/// Parses a type-level [MessagePackFormatter] into an <see cref="AttributeFormatterTypeModel"/>: the generated factory
/// constructs the attribute-directed formatter with compiled code and registers the type into
/// SourceGeneratedFormatterFactory through the module initializer, so the annotation rides the same registry tier as
/// generated object formatters. There is no runtime attribute tier, a type the generator cannot compile a registration
/// for is served by nothing, which MsgPack014 surfaces instead of a silent stand-down.
/// A generic type registers by its definition (see <see cref="AttributeFormatterTypeModel"/>).
/// Binding of the attribute itself is shared with the member-level path
/// (<see cref="ObjectParser.TryBuildCustomFormatter"/>), so the expression-string argument form is compile-time checked
/// here too.
/// </summary>
static class AttributeFormatterParser
{
    const string MessagePackObjectAttributeName = "MessagePack.MessagePackObjectAttribute";

    public static AttributeFormatterParseResult Parse(GeneratorAttributeSyntaxContext context)
    {
        var diagnostics = new List<DiagnosticInfo>();
        var type = (INamedTypeSymbol)context.TargetSymbol;
        var typeLocation = LocationInfo.From(type);
        var typeName = type.ToDisplayString();

        if (ObjectParser.IsNestedInGenericType(type))
        {
            // generic through its container only (Outer<T>.Inner): there is no definition of its own to register by
            diagnostics.Add(new DiagnosticInfo(Diagnostics.TypeLevelFormatterNotGenerated, $"'{typeName}': type-level [MessagePackFormatter] is not generated for a type nested in a generic type; register the factory in the resolver chain instead.", typeLocation));
            return Empty(diagnostics);
        }
        if (ObjectParser.IsFileLocal(type))
        {
            diagnostics.Add(new DiagnosticInfo(Diagnostics.TypeLevelFormatterNotGenerated, $"'{typeName}': type-level [MessagePackFormatter] cannot be registered for a file-local type (generated code in another file cannot name it); register the factory in the resolver chain instead.", typeLocation));
            return Empty(diagnostics);
        }
        for (var accessible = type; accessible is not null; accessible = accessible.ContainingType)
        {
            if (accessible.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal))
            {
                diagnostics.Add(new DiagnosticInfo(Diagnostics.TypeLevelFormatterNotGenerated, $"'{typeName}': type-level [MessagePackFormatter] needs the type (and every containing type) to be public or internal; register the factory in the resolver chain instead.", typeLocation));
                return Empty(diagnostics);
            }
        }
        foreach (var attribute in type.GetAttributes())
        {
            if (attribute.AttributeClass?.ToDisplayString() == MessagePackObjectAttributeName
                && ObjectParser.ReadNamedBool(attribute, "SuppressSourceGeneration"))
            {
                diagnostics.Add(new DiagnosticInfo(Diagnostics.TypeLevelFormatterNotGenerated, $"'{typeName}': SuppressSourceGeneration also suppresses the type-level [MessagePackFormatter] registration; register the factory in the resolver chain instead.", typeLocation));
                return Empty(diagnostics);
            }
        }

        var fullTypeName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (type.IsGenericType)
        {
            // registered by the definition: a factory is asked for every instantiation, a formatter generic over the
            // buffer pair and the type's own parameters (BoxFormatter<TWriteBuffer, TReadBuffer, T> for Box<T>) is closed
            // like a generated generic formatter
            if (!ObjectParser.TryBuildCustomFormatter(context.Attributes[0], type, typeName, typeLocation, context.SemanticModel, diagnostics, out var openCustom, openGenericTarget: type))
            {
                return Empty(diagnostics);
            }
            var openTypeOf = ObjectParser.StripTypeArguments(fullTypeName) + "<" + new string(',', type.TypeParameters.Length - 1) + ">";
            var openFormatterReference = openCustom!.FormatterNew ?? "";
            return new AttributeFormatterParseResult(
                new AttributeFormatterTypeModel(
                    fullTypeName,
                    TypeHash.Of(type),
                    openCustom with { FormatterNew = null },
                    OpenTypeOf: openTypeOf,
                    OpenFormatterTypeOf: openFormatterReference.Length == 0 ? "" : openFormatterReference + "<" + new string(',', type.TypeParameters.Length + 1) + ">",
                    OpenFormatterReference: openFormatterReference),
                new EquatableArray<DiagnosticInfo>([.. diagnostics]));
        }
        if (!ObjectParser.TryBuildCustomFormatter(context.Attributes[0], type, typeName, typeLocation, context.SemanticModel, diagnostics, out var custom))
        {
            return Empty(diagnostics);
        }
        return new AttributeFormatterParseResult(new AttributeFormatterTypeModel(fullTypeName, TypeHash.Of(type), custom!), new EquatableArray<DiagnosticInfo>([.. diagnostics]));
    }

    static AttributeFormatterParseResult Empty(List<DiagnosticInfo> diagnostics) =>
        new(null, new EquatableArray<DiagnosticInfo>([.. diagnostics]));
}
