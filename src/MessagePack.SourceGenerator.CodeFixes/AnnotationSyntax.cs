using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.Simplification;

namespace MessagePack.CodeFixes;

/// <summary>
/// The shared annotation edits behind the fixers: adding [MessagePackObject],
/// numbering [Key(n)] over a declaration's unannotated members, appending [UnionTag].
/// All symbol matching goes by full attribute name (base-chain walk), mirroring the parsers.
/// </summary>
static class AnnotationSyntax
{
    public const string MessagePackObjectAttributeName = "MessagePack.MessagePackObjectAttribute";
    public const string KeyAttributeName = "MessagePack.KeyAttribute";
    public const string IgnoreMemberAttributeName = "MessagePack.IgnoreMemberAttribute";
    public const string UnionTagAttributeName = "MessagePack.UnionTagAttribute";
    const string ReservedKeyAttributeName = "MessagePack.ReservedKeyAttribute";
    const string ReservedUnionTagAttributeName = "MessagePack.ReservedUnionTagAttribute";

    public static bool HasAttribute(ISymbol symbol, string fullName)
    {
        foreach (var attribute in symbol.GetAttributes())
        {
            for (var attributeType = attribute.AttributeClass; attributeType is not null; attributeType = attributeType.BaseType)
            {
                if (attributeType.ToDisplayString() == fullName)
                {
                    return true;
                }
            }
        }
        return false;
    }

    // The attribute by its global name, left to the simplifier: `MessagePack.Key` written as such binds to the nearest
    // MessagePack, which inside `namespace Contoso.MessagePack` is the user's own namespace. The simplifier drops the
    // qualification down to what still binds to the library's attribute there ([Key] under `using MessagePack;`).
    static SyntaxNode Attribute(SyntaxGenerator generator, string name, params SyntaxNode[] arguments) =>
        generator.Attribute(SyntaxFactory.ParseName("global::MessagePack." + name), arguments.Length == 0 ? null : arguments); // null: no `()`

    public static void AddMessagePackObject(DocumentEditor editor, TypeDeclarationSyntax declaration)
    {
        editor.AddAttribute(declaration, Attribute(editor.Generator, "MessagePackObject").WithAdditionalAnnotations(Simplifier.Annotation));
    }

    // The whole edit of the [Key] fixes, or null where TryAddKeyAttributes refuses it.
    public static async Task<Document?> AddKeyAttributesAsync(Document document, TypeDeclarationSyntax declaration, bool withMessagePackObject, CancellationToken cancellationToken)
    {
        var editor = await DocumentEditor.CreateAsync(document, cancellationToken).ConfigureAwait(false);
        if (withMessagePackObject)
        {
            AddMessagePackObject(editor, declaration);
        }
        return TryAddKeyAttributes(editor, declaration) ? editor.GetChangedDocument() : null;
    }

    // Whether TryAddKeyAttributes can refuse the type for a reserved name. A fix is registered each time the editor
    // asks what is available, so the edit is only tried at that point for such a type, and computed on application
    // for every other. (Running out of int keys refuses too, and is left to the application: it takes 65536 of them.)
    public static bool MayRefuseKeys(INamedTypeSymbol? type) => ReadKeys(type) is { StringKeys: true, ReservedNames.Count: > 0 };

    // annotates every unannotated serialized member of this declaration with [Key(n)],
    // numbering properties first then fields (the generator's wire order)
    // and continuing after the highest active key anywhere in the type's hierarchy, skipping reservations.
    // Discard the whole edit if a name is reserved: only the author can pick a new wire name.
    static bool TryAddKeyAttributes(DocumentEditor editor, TypeDeclarationSyntax declaration)
    {
        var semanticModel = editor.SemanticModel;
        var type = semanticModel.GetDeclaredSymbol(declaration);
        var (maxKey, stringKeys, reservedKeys, reservedNames) = ReadKeys(type);

        SyntaxNode? NextKey(string name)
        {
            if (stringKeys)
            {
                return reservedNames.Contains(name) ? null : editor.Generator.LiteralExpression(name);
            }
            if (NextNumber(maxKey, reservedKeys, ushort.MaxValue) is not int key) // ObjectParser.MaxIntKeyValue
            {
                return null;
            }
            maxKey = key;
            return editor.Generator.LiteralExpression(key);
        }

        // a positional record's parameters are its first serialized members (the generator numbers them before the body);
        // [property: Key(n)] targets the synthesized property
        if (declaration is RecordDeclarationSyntax { ParameterList: { } parameterList } && type is not null)
        {
            foreach (var parameter in parameterList.Parameters)
            {
                var property = type.GetMembers(parameter.Identifier.ValueText).OfType<IPropertySymbol>().FirstOrDefault();
                if (property is null
                    || HasAttributeInOverrideChain(property, KeyAttributeName)
                    || HasAttributeInOverrideChain(property, IgnoreMemberAttributeName)
                    || IsUnknownMembersPacket(property))
                {
                    continue;
                }
                if (NextKey(property.Name) is not { } key)
                {
                    return false;
                }
                var attribute = (AttributeListSyntax)Attribute(editor.Generator, "Key", key);
                attribute = attribute.WithTarget(SyntaxFactory.AttributeTargetSpecifier(SyntaxFactory.Token(SyntaxKind.PropertyKeyword)));
                editor.AddAttribute(parameter, attribute.WithAdditionalAnnotations(Simplifier.Annotation));
            }
        }

        foreach (var member in SerializedMembersInKeyOrder(declaration))
        {
            var symbol = member is FieldDeclarationSyntax field
                ? semanticModel.GetDeclaredSymbol(field.Declaration.Variables[0])
                : semanticModel.GetDeclaredSymbol(member);
            if (symbol is null
                || HasAttributeInOverrideChain(symbol, KeyAttributeName)
                || HasAttributeInOverrideChain(symbol, IgnoreMemberAttributeName)
                || IsUnknownMembersPacket(symbol))
            {
                continue; // (an override shares its base declaration's key: adding another would duplicate it; the
                          // MessagePackUnknownMembers packet carries no key, MsgPack020)
            }
            if (member is FieldDeclarationSyntax { Declaration.Variables.Count: > 1 } multiple)
            {
                // `public int A, B;` is one declaration, and an attribute on it applies to every declarator: split it,
                // so that each field gets its own key instead of all of them sharing (and duplicating) one
                var replacements = new List<SyntaxNode>();
                foreach (var variable in multiple.Declaration.Variables)
                {
                    var single = multiple
                        .WithDeclaration(multiple.Declaration.WithVariables(SyntaxFactory.SingletonSeparatedList(variable.WithoutTrivia())))
                        .WithLeadingTrivia(multiple.GetLeadingTrivia())
                        .WithTrailingTrivia(multiple.GetTrailingTrivia());
                    if (NextKey(variable.Identifier.ValueText) is not { } key)
                    {
                        return false;
                    }
                    replacements.Add(editor.Generator.AddAttributes(single, Attribute(editor.Generator, "Key", key).WithAdditionalAnnotations(Simplifier.Annotation)));
                }
                editor.InsertAfter(multiple, replacements.Skip(1));
                editor.ReplaceNode(multiple, replacements[0]);
                continue;
            }
            if (NextKey(symbol.Name) is not { } memberKey)
            {
                return false;
            }
            editor.AddAttribute(member, Attribute(editor.Generator, "Key", memberKey).WithAdditionalAnnotations(Simplifier.Annotation));
        }
        return true;
    }

    public static void AddUnionTag(DocumentEditor editor, TypeDeclarationSyntax rootDeclaration, INamedTypeSymbol caseType, int nextTag)
    {
        var attribute = Attribute(
            editor.Generator,
            "UnionTag",
            editor.Generator.TypeOfExpression(editor.Generator.TypeExpression(caseType)),
            editor.Generator.LiteralExpression(nextTag));
        editor.AddAttribute(rootDeclaration, attribute.WithAdditionalAnnotations(Simplifier.Annotation));
    }

    static IEnumerable<MemberDeclarationSyntax> SerializedMembersInKeyOrder(TypeDeclarationSyntax declaration)
    {
        foreach (var member in declaration.Members)
        {
            if (member is PropertyDeclarationSyntax property
                && property.Modifiers.Any(SyntaxKind.PublicKeyword)
                && !property.Modifiers.Any(SyntaxKind.StaticKeyword))
            {
                yield return property;
            }
        }
        foreach (var member in declaration.Members)
        {
            if (member is FieldDeclarationSyntax field
                && field.Modifiers.Any(SyntaxKind.PublicKeyword)
                && !field.Modifiers.Any(SyntaxKind.StaticKeyword)
                && !field.Modifiers.Any(SyntaxKind.ConstKeyword))
            {
                yield return field;
            }
        }
    }

    static bool IsUnknownMembersPacket(ISymbol symbol) =>
        (symbol is IPropertySymbol property ? property.Type : symbol is IFieldSymbol field ? field.Type : null)
            ?.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString() == "MessagePack.MessagePackUnknownMembers";

    static (int MaxKey, bool StringKeys, HashSet<int> ReservedKeys, HashSet<string> ReservedNames) ReadKeys(INamedTypeSymbol? type)
    {
        var max = -1;
        var stringKeys = false;
        var reservedKeys = new HashSet<int>();
        var reservedNames = new HashSet<string>(StringComparer.Ordinal);
        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var attribute in current.GetAttributes())
            {
                if (attribute.AttributeClass?.ToDisplayString() == ReservedKeyAttributeName && attribute.ConstructorArguments.Length == 1)
                {
                    switch (attribute.ConstructorArguments[0].Value)
                    {
                        case int key: reservedKeys.Add(key); break;
                        case string name: reservedNames.Add(name); break;
                    }
                }
            }
            foreach (var member in current.GetMembers())
            {
                foreach (var attribute in member.GetAttributes())
                {
                    if (IsKeyAttribute(attribute.AttributeClass)
                        && attribute.ConstructorArguments.Length >= 1 // a derived attribute may take more (the generator reads the first)
                        && attribute.ConstructorArguments[0].Kind != TypedConstantKind.Array)
                    {
                        switch (attribute.ConstructorArguments[0].Value)
                        {
                            case int key: max = Math.Max(max, key); break;
                            case string: stringKeys = true; break;
                        }
                    }
                }
            }
        }
        return (max, stringKeys, reservedKeys, reservedNames);
    }

    // [Key] or an attribute derived from it ([MyKey(3)] keys a member the same way, and numbers after it)
    static bool IsKeyAttribute(INamedTypeSymbol? attributeClass)
    {
        for (var attributeType = attributeClass; attributeType is not null; attributeType = attributeType.BaseType)
        {
            if (attributeType.ToDisplayString() == KeyAttributeName)
            {
                return true;
            }
        }
        return false;
    }

    static bool HasAttributeInOverrideChain(ISymbol symbol, string attributeName)
    {
        for (var current = symbol; current is not null; current = current is IPropertySymbol { OverriddenProperty: { } overridden } ? overridden : null)
        {
            if (HasAttribute(current, attributeName))
            {
                return true;
            }
        }
        return false;
    }

    static int? NextNumber(int max, HashSet<int> reserved, int limit)
    {
        while (max < limit)
        {
            max++;
            if (!reserved.Contains(max))
            {
                return max;
            }
        }
        return null;
    }

    public static int? NextUnionTag(INamedTypeSymbol root)
    {
        var max = -1;
        var reserved = new HashSet<int>();
        foreach (var attribute in root.GetAttributes())
        {
            if (attribute.AttributeClass?.ToDisplayString() == ReservedUnionTagAttributeName
                && attribute.ConstructorArguments.Length == 1
                && attribute.ConstructorArguments[0].Value is int retired)
            {
                reserved.Add(retired);
                continue;
            }
            var isUnionTag = false;
            for (var attributeType = attribute.AttributeClass; attributeType is not null; attributeType = attributeType.BaseType)
            {
                if (attributeType.ToDisplayString() == UnionTagAttributeName)
                {
                    isUnionTag = true;
                    break;
                }
            }
            // the tag rides last in every shape
            if (isUnionTag
                && attribute.ConstructorArguments.Length > 0
                && attribute.ConstructorArguments[attribute.ConstructorArguments.Length - 1].Value is int tag
                && tag > max)
            {
                max = tag;
            }
        }
        return NextNumber(max, reserved, int.MaxValue);
    }
}
