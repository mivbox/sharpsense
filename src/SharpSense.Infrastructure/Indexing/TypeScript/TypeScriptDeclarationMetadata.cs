using SharpSense.TypeScript.Parsing.Abstractions;
using SharpSense.TypeScript.Parsing.Models;
using System.Security.Cryptography;
using System.Text;

namespace SharpSense.Infrastructure.Indexing.TypeScript;

internal static class TypeScriptDeclarationMetadata
{
    public static string ComputeBodyHash(TypeScriptParsedFile file, INode node)
    {
        var start = TypeScriptSyntax.GetDeclarationStart(file.SyntaxTree, node);
        var declarationText = file.SourceText[start..(node.End ?? file.SourceText.Length)];

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(declarationText)))
            .ToLowerInvariant();
    }

    public static string? ExtractSignatureContext(INode node, TypeScriptSyntaxTree tree)
    {
        const int maxLength = 200;

        var signatureNode = node is VariableDeclaration { Initializer: { } initializer }
            ? initializer
            : node;

        if (signatureNode is ISignatureDeclaration { Parameters: { Count: > 0 } parameters })
        {
            return FormatParameterList(parameters, maxLength);
        }

        var heritageClauses = signatureNode switch
        {
            IClassLikeDeclaration { HeritageClauses: { Count: > 0 } clauses } => clauses,
            InterfaceDeclaration { HeritageClauses: { Count: > 0 } clauses } => clauses,
            _ => null
        };

        return heritageClauses is null ? null : FormatHeritageClauses(heritageClauses, tree, maxLength);
    }

    public static string ReadDocumentation(TypeScriptParsedFile file, INode declaration)
    {
        var tree = file.SyntaxTree;
        var line = tree.GetPosition(tree.GetStart(declaration)).Line - 1;
        while (line > 0 && tree.GetLineText(line).IsWhiteSpace())
        {
            line--;
        }

        if (line == 0 || !tree.GetLineText(line).TrimEnd().EndsWith("*/", StringComparison.Ordinal))
        {
            return string.Empty;
        }

        var end = line;
        while (line > 0 && !tree.GetLineText(line).Contains("/**", StringComparison.Ordinal))
        {
            line--;
        }

        if (line == 0)
        {
            return string.Empty;
        }

        var summary = new StringBuilder();
        for (var current = line; current <= end; current++)
        {
            if (current > line)
            {
                summary.Append('\n');
            }

            summary.Append(tree.GetLineText(current).Trim().TrimStart('/').Trim("*/ "));
        }

        return summary.ToString().Trim();
    }

    public static void AddReExports(
        TypeScriptPassContext context,
        string path,
        ExportDeclaration export,
        string source)
    {
        if (export.ExportClause is NamedExports clause)
        {
            foreach (var binding in clause.Elements)
            {
                var name = TypeScriptSyntax.GetName(binding.PropertyName ?? binding.Name);
                var alias = TypeScriptSyntax.GetName(binding.Name);
                if (name is not null && alias is not null)
                {
                    context.ReExports.Add(new(path, source, name, alias));
                }
            }
        }
        else
        {
            var alias = export.ExportClause is NamespaceExport namespaceExport
                ? TypeScriptSyntax.GetName(namespaceExport.Name)
                : null;
            context.ReExports.Add(new(path, source, null, alias));
        }
    }

    private static string? FormatParameterList(IReadOnlyList<ParameterDeclaration> parameters, int maxLength)
    {
        var names = new List<string>();
        foreach (var parameter in parameters)
        {
            CollectBindingNames(parameter.Name, names);
        }

        if (names.Count == 0)
        {
            return null;
        }

        var joined = $"({string.Join(", ", names.Distinct(StringComparer.Ordinal))})";

        return joined.Length <= maxLength ? joined : joined[..maxLength];
    }

    private static string? FormatHeritageClauses(
        IReadOnlyList<HeritageClause> heritageClauses,
        TypeScriptSyntaxTree tree,
        int maxLength)
    {
        var heritageParts = new List<string>();
        foreach (var clause in heritageClauses)
        {
            var keyword = clause.Token == SyntaxKind.ImplementsKeyword ? "implements" : "extends";
            var types = clause.Types
                .Select(type => tree.GetText(type.Expression).Trim())
                .Where(static text => !string.IsNullOrWhiteSpace(text))
                .ToArray();
            if (types.Length > 0)
            {
                heritageParts.Add($"{keyword} {string.Join(", ", types)}");
            }
        }

        if (heritageParts.Count == 0)
        {
            return null;
        }

        var heritage = string.Join(" ", heritageParts);

        return heritage.Length <= maxLength ? heritage : heritage[..maxLength];
    }

    private static void CollectBindingNames(IBindingName? bindingName, List<string> names)
    {
        switch (bindingName)
        {
            case Identifier { Text: { } text } when !string.IsNullOrWhiteSpace(text):
                names.Add(text);
                break;

            case ObjectBindingPattern { Elements: { } elements }:
                foreach (var element in elements.OfType<BindingElement>())
                {
                    if (TypeScriptSyntax.GetName(element.PropertyName) is { } propertyName)
                    {
                        names.Add(propertyName);
                    }
                    else
                    {
                        CollectBindingNames(element.Name, names);
                    }
                }

                break;

            case ArrayBindingPattern { Elements: { } elements }:
                foreach (var element in elements.OfType<BindingElement>())
                {
                    CollectBindingNames(element.Name, names);
                }

                break;
        }
    }
}
