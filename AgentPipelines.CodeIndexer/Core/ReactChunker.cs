using System.Text.RegularExpressions;
using AgentPipelines.Shared.Contracts;

namespace AgentPipelines.CodeIndexer.Core;

public sealed partial class ReactChunker : ICodeChunker
{
    public SourceLanguage Language => SourceLanguage.Tsx;

    public bool CanHandle(string fileExtension)
    {
        return string.Equals(fileExtension, SupportedFileExtensions.Tsx, StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileExtension, SupportedFileExtensions.TypeScript, StringComparison.OrdinalIgnoreCase);
    }

    public IReadOnlyList<ChunkingUnit> Chunk(string filePath, string content)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        List<ChunkingUnit> chunks = new();
        string fileSymbol = Path.GetFileNameWithoutExtension(filePath);

        foreach ((string symbolName, string block) in FindBlocks(content))
        {
            bool isHook = symbolName.StartsWith("use", StringComparison.Ordinal);
            bool isComponent = !isHook && char.IsUpper(symbolName[0]);

            if (!isHook && !isComponent)
            {
                continue;
            }

            if (!seen.Add(symbolName))
            {
                continue;
            }

            if (ChunkingSafety.IsWithinTokenLimit(block))
            {
                chunks.Add(new ChunkingUnit(symbolName, BuildScope(fileSymbol, symbolName), block));
                continue;
            }

            IReadOnlyList<string> parts = SplitReactBlockRecursively(block);
            int index = 0;
            foreach (string part in parts)
            {
                index++;
                chunks.Add(new ChunkingUnit(
                    SymbolName: string.Concat(symbolName, "#part", index),
                    Scope: BuildScope(fileSymbol, symbolName),
                    Content: part));
            }
        }

        if (chunks.Count == 0)
        {
            foreach (string part in ChunkingSafety.SplitByMaxSize(content))
            {
                chunks.Add(new ChunkingUnit(fileSymbol, BuildScope(fileSymbol, fileSymbol), part));
            }
        }

        return chunks;
    }

    private static IReadOnlyList<string> SplitReactBlockRecursively(string block)
    {
        if (ChunkingSafety.IsWithinTokenLimit(block))
        {
            return [block];
        }

        List<string> parts = [];
        foreach ((_, string subFunction) in FindBlocks(block))
        {
            if (!string.IsNullOrWhiteSpace(subFunction))
            {
                parts.Add(subFunction);
            }
        }

        if (parts.Count == 0)
        {
            foreach (Match match in JsxBlockRegex().Matches(block))
            {
                if (!string.IsNullOrWhiteSpace(match.Value))
                {
                    parts.Add(match.Value.Trim());
                }
            }
        }

        if (parts.Count == 0)
        {
            return ChunkingSafety.SplitByMaxSize(block);
        }

        List<string> output = [];
        foreach (string part in parts)
        {
            if (ChunkingSafety.IsWithinTokenLimit(part))
            {
                output.Add(part);
                continue;
            }

            foreach (string fallback in ChunkingSafety.SplitByMaxSize(part))
            {
                output.Add(fallback);
            }
        }

        return output;
    }

    private static string BuildScope(string fileName, string componentName)
    {
        return string.Concat("frontend|", fileName, "|", componentName);
    }

    private static IEnumerable<(string SymbolName, string Block)> FindBlocks(string content)
    {
        MatchCollection functionMatches = ReactFunctionRegex().Matches(content);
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

        MatchCollection constMatches = ReactConstRegex().Matches(content);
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

    [GeneratedRegex(@"(?:export\s+)?function\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\(", RegexOptions.Compiled)]
    private static partial Regex ReactFunctionRegex();

    [GeneratedRegex(@"(?:export\s+)?const\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*(?::[^=]+)?=\s*(?:async\s*)?(?:\([^)]*\)|[A-Za-z_][A-Za-z0-9_]*)\s*=>", RegexOptions.Compiled)]
    private static partial Regex ReactConstRegex();

    [GeneratedRegex(@"(?is)<[A-Za-z][^>]*>.*?</[A-Za-z][^>]*>", RegexOptions.Compiled)]
    private static partial Regex JsxBlockRegex();
}
