using System.Text;
using AgentPipelines.Shared.Contracts;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AgentPipelines.CodeIndexer.Core;

public sealed class CSharpChunker : ICodeChunker
{
    public SourceLanguage Language => SourceLanguage.CSharp;

    public bool CanHandle(string fileExtension)
    {
        return string.Equals(fileExtension, SupportedFileExtensions.CSharp, StringComparison.OrdinalIgnoreCase);
    }

    public IReadOnlyList<ChunkingUnit> Chunk(string filePath, string content)
    {
        CSharpParseOptions parseOptions = new(languageVersion: LanguageVersion.Preview);
        SyntaxTree syntaxTree = CSharpSyntaxTree.ParseText(content, parseOptions, path: filePath);
        CompilationUnitSyntax root = syntaxTree.GetCompilationUnitRoot();

        List<ChunkingUnit> chunks = new();
        List<TypeDeclarationSyntax> typeDeclarations = root
            .DescendantNodes()
            .OfType<TypeDeclarationSyntax>()
            .Where(static node => node is ClassDeclarationSyntax or RecordDeclarationSyntax)
            .ToList();

        if (typeDeclarations.Count == 0)
        {
            string symbolName = Path.GetFileNameWithoutExtension(filePath);
            string rootContent = root.NormalizeWhitespace().ToFullString();
            foreach (string part in ChunkingSafety.SplitByMaxSize(rootContent))
            {
                chunks.Add(new ChunkingUnit(symbolName, "global|global", part));
            }

            return chunks;
        }

        foreach (TypeDeclarationSyntax typeDeclaration in typeDeclarations)
        {
            BaseNamespaceDeclarationSyntax? namespaceNode = typeDeclaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault();
            string namespaceName = namespaceNode?.Name.ToString() ?? "global";
            string typeName = typeDeclaration.Identifier.Text;
            string symbolName = string.Equals(namespaceName, "global", StringComparison.Ordinal)
                ? typeName
                : string.Concat(namespaceName, ".", typeName);

            string header = BuildHeader(namespaceName);
            string chunkContent = BuildChunk(namespaceName, typeDeclaration);

            if (ChunkingSafety.IsWithinTokenLimit(chunkContent))
            {
                chunks.Add(new ChunkingUnit(symbolName, BuildScope(namespaceName, typeName), chunkContent));
                continue;
            }

            IReadOnlyList<string> methodChunks = BuildMethodChunks(header, typeDeclaration);
            int index = 0;
            foreach (string methodChunk in methodChunks)
            {
                index++;
                chunks.Add(new ChunkingUnit(
                    SymbolName: string.Concat(symbolName, "#part", index),
                    Scope: BuildScope(namespaceName, typeName),
                    Content: methodChunk));
            }
        }

        return chunks;
    }

    private static IReadOnlyList<string> BuildMethodChunks(string header, TypeDeclarationSyntax declaration)
    {
        List<string> output = [];
        List<MemberDeclarationSyntax> members = declaration.Members
            .Where(static member => member is BaseMethodDeclarationSyntax || member is PropertyDeclarationSyntax || member is FieldDeclarationSyntax)
            .ToList();

        if (members.Count == 0)
        {
            string fullType = declaration.NormalizeWhitespace().ToFullString();
            return ChunkingSafety.PrefixWithHeader(header, ChunkingSafety.SplitByMaxSize(fullType));
        }

        foreach (MemberDeclarationSyntax member in members)
        {
            string memberText = member.NormalizeWhitespace().ToFullString();
            string candidate = string.Concat(header, Environment.NewLine, memberText);
            if (ChunkingSafety.IsWithinTokenLimit(candidate))
            {
                output.Add(candidate);
                continue;
            }

            foreach (string block in SplitMemberByBraces(memberText))
            {
                string blockCandidate = string.Concat(header, Environment.NewLine, block);
                if (ChunkingSafety.IsWithinTokenLimit(blockCandidate))
                {
                    output.Add(blockCandidate);
                    continue;
                }

                foreach (string fallback in ChunkingSafety.SplitByMaxSize(blockCandidate))
                {
                    output.Add(fallback);
                }
            }
        }

        return output;
    }

    private static IReadOnlyList<string> SplitMemberByBraces(string content)
    {
        List<string> parts = [];
        int openBraceIndex = content.IndexOf('{');
        if (openBraceIndex < 0)
        {
            return ChunkingSafety.SplitByMaxSize(content);
        }

        string signature = content[..openBraceIndex].Trim();
        string body = content[openBraceIndex..];
        int depth = 0;
        int segmentStart = 0;

        for (int index = 0; index < body.Length; index++)
        {
            char current = body[index];
            if (current == '{')
            {
                depth++;
            }
            else if (current == '}')
            {
                depth--;
            }

            if (depth == 1 && current == '{' && index > segmentStart)
            {
                string segment = body[segmentStart..index].Trim();
                if (!string.IsNullOrWhiteSpace(segment))
                {
                    parts.Add(string.Concat(signature, Environment.NewLine, segment));
                }

                segmentStart = index;
            }
            else if (depth == 0 && current == '}')
            {
                string segment = body[segmentStart..(index + 1)].Trim();
                if (!string.IsNullOrWhiteSpace(segment))
                {
                    parts.Add(string.Concat(signature, Environment.NewLine, segment));
                }

                segmentStart = index + 1;
            }
        }

        if (parts.Count == 0)
        {
            return ChunkingSafety.SplitByMaxSize(content);
        }

        return parts;
    }

    private static string BuildChunk(string namespaceName, TypeDeclarationSyntax declaration)
    {
        StringBuilder builder = new();

        if (!string.Equals(namespaceName, "global", StringComparison.Ordinal))
        {
            builder.Append("namespace ");
            builder.Append(namespaceName);
            builder.AppendLine(";");
            builder.AppendLine();
        }

        builder.Append(declaration.NormalizeWhitespace().ToFullString());
        return builder.ToString();
    }

    private static string BuildHeader(string namespaceName)
    {
        if (string.Equals(namespaceName, "global", StringComparison.Ordinal))
        {
            return string.Empty;
        }

        return string.Concat("namespace ", namespaceName, ";");
    }

    private static string BuildScope(string namespaceName, string className)
    {
        return string.Concat(namespaceName, "|", className);
    }
}
