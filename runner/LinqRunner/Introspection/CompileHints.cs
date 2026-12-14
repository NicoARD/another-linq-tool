using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace LinqRunner.Introspection;

/// <summary>
/// Adds what the author needs next to the two compile errors a guessed name produces: for a type that
/// was not found, the namespace it is in; for a member that does not exist, the members that do.
/// </summary>
public static class CompileHints
{
    private const int MaxMembers = 40;

    public static string? For(Diagnostic diagnostic, Compilation? compilation)
    {
        if (compilation is null || diagnostic.Location.SourceTree is not { } tree)
        {
            return null;
        }

        try
        {
            var node = tree.GetRoot().FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);
            return diagnostic.Id switch
            {
                // The type or namespace name / the name does not exist.
                "CS0246" or "CS0103" or "CS0234" => NamespaceHint(node, compilation),
                // 'T' does not contain a definition for 'M'.
                "CS1061" or "CS0117" => MemberHint(node, compilation.GetSemanticModel(tree)),
                _ => null,
            };
        }
        catch
        {
            // A hint is a convenience; the compiler's own message stands without it.
            return null;
        }
    }

    private static string? NamespaceHint(SyntaxNode node, Compilation compilation)
    {
        var name = node switch
        {
            GenericNameSyntax generic => generic.Identifier.ValueText,
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
            _ => null,
        };
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        var found = new List<INamedTypeSymbol>();
        Collect(compilation.GlobalNamespace, name, found);
        var exact = found.Where(type => type.Name == name).ToList();
        var matches = (exact.Count > 0 ? exact : found)
            // The application's and its libraries' types before the framework's.
            .OrderBy(type => type.ContainingNamespace.ToDisplayString() is var ns && (ns.StartsWith("System", StringComparison.Ordinal) || ns.StartsWith("Microsoft", StringComparison.Ordinal)) ? 1 : 0)
            .Select(type => (type.Name, Namespace: type.ContainingNamespace.ToDisplayString()))
            .Distinct()
            .Take(3)
            .ToList();
        return matches.Count switch
        {
            0 => null,
            1 => $"{matches[0].Name} is in {matches[0].Namespace}: add '@namespace {matches[0].Namespace}' at the top.",
            _ => $"{name} is in {string.Join(", or ", matches.Select(match => match.Name == name ? match.Namespace : $"{match.Namespace} (as {match.Name})"))}: add an '@namespace' line for the one you mean.",
        };
    }

    private static void Collect(INamespaceSymbol container, string name, List<INamedTypeSymbol> found)
    {
        foreach (var type in container.GetTypeMembers())
        {
            if (type.DeclaredAccessibility == Accessibility.Public && string.Equals(type.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                found.Add(type);
            }
        }

        foreach (var child in container.GetNamespaceMembers())
        {
            Collect(child, name, found);
        }
    }

    private static string? MemberHint(SyntaxNode node, SemanticModel model)
    {
        var access = node.FirstAncestorOrSelf<MemberAccessExpressionSyntax>();
        if (access is null)
        {
            return null;
        }

        var type = model.GetTypeInfo(access.Expression).Type ?? model.GetSymbolInfo(access.Expression).Symbol as ITypeSymbol;
        if (type is null || type.TypeKind == TypeKind.Error)
        {
            return null;
        }

        var members = new List<string>();
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            members.AddRange(current.GetMembers()
                .Where(member => member.DeclaredAccessibility == Accessibility.Public && !member.IsImplicitlyDeclared && member.CanBeReferencedByName)
                .Where(member => member is IPropertySymbol or IFieldSymbol || member is IMethodSymbol { MethodKind: MethodKind.Ordinary })
                .Select(member => member is IMethodSymbol ? member.Name + "()" : member.Name));
        }

        var names = members.Distinct().OrderBy(name => name, StringComparer.Ordinal).ToList();
        if (names.Count == 0)
        {
            return null;
        }

        var display = type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        return $"{display} has: {string.Join(", ", names.Take(MaxMembers))}" + (names.Count > MaxMembers ? $", ... (+{names.Count - MaxMembers})" : string.Empty) + ".";
    }
}
