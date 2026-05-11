using System.Text;
using System.Text.RegularExpressions;
using AgentPipelines.Shared.Contracts;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging;

namespace AgentPipelines.CodeIndexer.Core;

public sealed partial class MultiLanguageContentProcessor(ILogger<MultiLanguageContentProcessor> logger) : IContentProcessor
{
    private readonly ILogger<MultiLanguageContentProcessor> _logger = logger;

    public async IAsyncEnumerable<CodeChunk> ProcessAsync(string rootPath, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(rootPath))
        {
            yield break;
        }

        IEnumerable<string> files = Directory
            .EnumerateFiles(rootPath, "*.*", SearchOption.AllDirectories)
            .Where(static path => SupportedFileExtensions.All.Contains(Path.GetExtension(path)));

        foreach (string filePath in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string extension = Path.GetExtension(filePath);
            string content = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);

            foreach (CodeChunk chunk in ExtractChunks(filePath, extension, content))
            {
                if (string.IsNullOrWhiteSpace(chunk.Content))
                {
                    continue;
                }

                yield return chunk;
            }
        }
    }

    private IEnumerable<CodeChunk> ExtractChunks(string filePath, string extension, string content)
    {
        return extension.ToLowerInvariant() switch
        {
            SupportedFileExtensions.CSharp => ExtractBackendChunks(filePath, content),
            SupportedFileExtensions.TypeScript => ExtractFrontendChunks(filePath, content, SourceLanguage.TypeScript),
            SupportedFileExtensions.Tsx => ExtractFrontendChunks(filePath, content, SourceLanguage.Tsx),
            SupportedFileExtensions.Sql => ExtractDatabaseChunks(filePath, content),
            _ => Array.Empty<CodeChunk>()
        };
    }

    private IEnumerable<CodeChunk> ExtractBackendChunks(string filePath, string content)
    {
        CSharpParseOptions parseOptions = new(languageVersion: LanguageVersion.Preview);
        SyntaxTree syntaxTree = CSharpSyntaxTree.ParseText(content, parseOptions, path: filePath);
        CompilationUnitSyntax root = syntaxTree.GetCompilationUnitRoot();

        List<ClassDeclarationSyntax> classDeclarations = root.DescendantNodes().OfType<ClassDeclarationSyntax>().ToList();

        if (classDeclarations.Count == 0)
        {
            string globalContent = root.NormalizeWhitespace().ToFullString();
            yield return new CodeChunk(filePath, LayerEnum.Backend, SourceLanguage.CSharp, Path.GetFileNameWithoutExtension(filePath), "global", globalContent);
            yield break;
        }

        foreach (ClassDeclarationSyntax classDeclaration in classDeclarations)
        {
            BaseNamespaceDeclarationSyntax? namespaceNode = classDeclaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault();
            string namespaceName = namespaceNode?.Name.ToString() ?? "global";
            string className = classDeclaration.Identifier.Text;
            string symbolName = string.Concat(namespaceName, ".", className);

            string classContent = BuildClassChunkContent(namespaceName, classDeclaration);
            yield return new CodeChunk(filePath, LayerEnum.Backend, SourceLanguage.CSharp, symbolName, namespaceName, classContent);
        }
    }

    private static string BuildClassChunkContent(string namespaceName, ClassDeclarationSyntax classDeclaration)
    {
        StringBuilder builder = new();

        if (!string.Equals(namespaceName, "global", StringComparison.Ordinal))
        {
            builder.Append("namespace ");
            builder.Append(namespaceName);
            builder.AppendLine(";");
            builder.AppendLine();
        }

        builder.Append(classDeclaration.NormalizeWhitespace().ToFullString());
        return builder.ToString();
    }

    private IEnumerable<CodeChunk> ExtractFrontendChunks(string filePath, string content, SourceLanguage language)
    {
        HashSet<string> seenSymbols = new(StringComparer.Ordinal);

        foreach ((string symbolName, string block) in FindFunctionLikeBlocks(content))
        {
            bool isHook = symbolName.StartsWith("use", StringComparison.Ordinal);
            bool isComponent = !isHook && char.IsUpper(symbolName[0]);

            if (!isHook && !isComponent)
            {
                continue;
            }

            if (!seenSymbols.Add(symbolName))
            {
                continue;
            }

            yield return new CodeChunk(filePath, LayerEnum.Frontend, language, symbolName, "frontend", block);
        }

        if (seenSymbols.Count == 0)
        {
            _logger.LogDebug("Nenhum componente/hook identificado em {FilePath}. Registrando o arquivo completo.", filePath);
            yield return new CodeChunk(filePath, LayerEnum.Frontend, language, Path.GetFileNameWithoutExtension(filePath), "frontend", content);
        }
    }

    private static IEnumerable<(string SymbolName, string Block)> FindFunctionLikeBlocks(string content)
    {
        MatchCollection functionMatches = FrontendFunctionRegex().Matches(content);
        foreach (Match match in functionMatches)
        {
            Group nameGroup = match.Groups["name"];
            if (!nameGroup.Success)
            {
                continue;
            }

            string symbolName = nameGroup.Value;
            if (TryExtractBlock(content, match.Index, out string block))
            {
                yield return (symbolName, block);
            }
        }

        MatchCollection constMatches = FrontendConstRegex().Matches(content);
        foreach (Match match in constMatches)
        {
            Group nameGroup = match.Groups["name"];
            if (!nameGroup.Success)
            {
                continue;
            }

            string symbolName = nameGroup.Value;
            if (TryExtractBlock(content, match.Index, out string block))
            {
                yield return (symbolName, block);
            }
        }
    }

    private static bool TryExtractBlock(string content, int startIndex, out string block)
    {
        block = string.Empty;

        int openBraceIndex = content.IndexOf('{', startIndex);
        if (openBraceIndex < 0)
        {
            return false;
        }

        int depth = 0;
        for (int index = openBraceIndex; index < content.Length; index++)
        {
            char current = content[index];
            if (current == '{')
            {
                depth++;
            }
            else if (current == '}')
            {
                depth--;
                if (depth == 0)
                {
                    int length = (index - startIndex) + 1;
                    block = content.Substring(startIndex, length).Trim();
                    return true;
                }
            }
        }

        return false;
    }

    private IEnumerable<CodeChunk> ExtractDatabaseChunks(string filePath, string content)
    {
        string[] batches = SqlGoSplitRegex().Split(content)
            .Where(static batch => !string.IsNullOrWhiteSpace(batch))
            .ToArray();

        bool hasObjects = false;

        foreach (string batch in batches)
        {
            Match match = SqlObjectRegex().Match(batch);
            if (!match.Success)
            {
                continue;
            }

            string objectType = match.Groups["type"].Value;
            string objectName = match.Groups["name"].Value;
            string schemaName = match.Groups["schema"].Success ? match.Groups["schema"].Value : "dbo";
            string symbolName = string.Concat(schemaName, ".", objectName);

            hasObjects = true;
            yield return new CodeChunk(filePath, LayerEnum.Database, SourceLanguage.SqlServer, symbolName, objectType, batch.Trim());
        }

        if (!hasObjects)
        {
            _logger.LogDebug("Nenhum objeto TABLE/VIEW identificado em {FilePath}. Registrando o arquivo SQL completo.", filePath);
            yield return new CodeChunk(filePath, LayerEnum.Database, SourceLanguage.SqlServer, Path.GetFileNameWithoutExtension(filePath), "script", content);
        }
    }

    [GeneratedRegex(@"(?:export\s+)?function\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\(", RegexOptions.Compiled)]
    private static partial Regex FrontendFunctionRegex();

    [GeneratedRegex(@"(?:export\s+)?const\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*(?::[^=]+)?=\s*(?:async\s*)?(?:\([^)]*\)|[A-Za-z_][A-Za-z0-9_]*)\s*=>", RegexOptions.Compiled)]
    private static partial Regex FrontendConstRegex();

    [GeneratedRegex(@"(?im)^\s*GO\s*$", RegexOptions.Compiled)]
    private static partial Regex SqlGoSplitRegex();

    [GeneratedRegex(@"(?is)\bCREATE\s+(?:OR\s+ALTER\s+)?(?<type>TABLE|VIEW)\s+(?:(?:\[(?<schema>[^\]]+)\]|(?<schema>[A-Za-z_][A-Za-z0-9_]*))\s*\.\s*)?(?:\[(?<name>[^\]]+)\]|(?<name>[A-Za-z_][A-Za-z0-9_]*))", RegexOptions.Compiled)]
    private static partial Regex SqlObjectRegex();
}
