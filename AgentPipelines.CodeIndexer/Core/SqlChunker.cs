using System.Text.RegularExpressions;
using AgentPipelines.Shared.Contracts;

namespace AgentPipelines.CodeIndexer.Core;

public sealed partial class SqlChunker : ICodeChunker
{
    public SourceLanguage Language => SourceLanguage.SqlServer;

    public bool CanHandle(string fileExtension)
    {
        return string.Equals(fileExtension, SupportedFileExtensions.Sql, StringComparison.OrdinalIgnoreCase);
    }

    public IReadOnlyList<ChunkingUnit> Chunk(string filePath, string content)
    {
        List<ChunkingUnit> chunks = new();

        string[] batches = SqlGoSplitRegex()
            .Split(content)
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .ToArray();

        foreach (string batch in batches)
        {
            Match match = SqlDdlRegex().Match(batch);
            if (!match.Success)
            {
                continue;
            }

            string schemaName = match.Groups["schema"].Success ? match.Groups["schema"].Value : "dbo";
            string objectName = match.Groups["name"].Value;
            string symbolName = string.Concat(schemaName, ".", objectName);
            string normalizedBatch = batch.Trim();

            if (ChunkingSafety.IsWithinTokenLimit(normalizedBatch))
            {
                chunks.Add(new ChunkingUnit(symbolName, BuildScope(schemaName, objectName), normalizedBatch));
                continue;
            }

            IReadOnlyList<string> parts = SplitSqlRecursively(normalizedBatch);
            int partIndex = 0;
            foreach (string part in parts)
            {
                partIndex++;
                chunks.Add(new ChunkingUnit(
                    SymbolName: string.Concat(symbolName, "#part", partIndex),
                    Scope: BuildScope(schemaName, objectName),
                    Content: part));
            }
        }

        if (chunks.Count == 0)
        {
            string fileSymbol = Path.GetFileNameWithoutExtension(filePath);
            foreach (string part in SplitSqlRecursively(content))
            {
                chunks.Add(new ChunkingUnit(fileSymbol, BuildScope("dbo", fileSymbol), part));
            }
        }

        return chunks;
    }

    private static IReadOnlyList<string> SplitSqlRecursively(string sql)
    {
        if (ChunkingSafety.IsWithinTokenLimit(sql))
        {
            return [sql];
        }

        List<string> byStatement = SplitByStatements(sql);
        if (byStatement.Count > 1)
        {
            return NormalizeRecursive(byStatement);
        }

        List<string> byBlocks = SplitByBeginEnd(sql);
        if (byBlocks.Count > 1)
        {
            return NormalizeRecursive(byBlocks);
        }

        return ChunkingSafety.SplitByMaxSize(sql);
    }

    private static List<string> SplitByStatements(string sql)
    {
        List<string> result = [];
        int start = 0;
        for (int i = 0; i < sql.Length; i++)
        {
            if (sql[i] != ';')
            {
                continue;
            }

            string statement = sql[start..(i + 1)].Trim();
            if (!string.IsNullOrWhiteSpace(statement))
            {
                result.Add(statement);
            }

            start = i + 1;
        }

        if (start < sql.Length)
        {
            string tail = sql[start..].Trim();
            if (!string.IsNullOrWhiteSpace(tail))
            {
                result.Add(tail);
            }
        }

        return result;
    }

    private static List<string> SplitByBeginEnd(string sql)
    {
        List<string> result = [];
        MatchCollection matches = SqlBeginEndRegex().Matches(sql);
        if (matches.Count == 0)
        {
            return result;
        }

        int depth = 0;
        int segmentStart = 0;
        foreach (Match match in matches)
        {
            bool isBegin = string.Equals(match.Value, "BEGIN", StringComparison.OrdinalIgnoreCase);
            if (isBegin)
            {
                if (depth == 0)
                {
                    segmentStart = match.Index;
                }

                depth++;
                continue;
            }

            if (depth == 0)
            {
                continue;
            }

            depth--;
            if (depth == 0)
            {
                int end = match.Index + match.Length;
                string segment = sql[segmentStart..end].Trim();
                if (!string.IsNullOrWhiteSpace(segment))
                {
                    result.Add(segment);
                }
            }
        }

        return result;
    }

    private static IReadOnlyList<string> NormalizeRecursive(IEnumerable<string> inputs)
    {
        List<string> output = [];
        foreach (string input in inputs)
        {
            if (ChunkingSafety.IsWithinTokenLimit(input))
            {
                output.Add(input);
                continue;
            }

            foreach (string nested in SplitSqlRecursively(input))
            {
                output.Add(nested);
            }
        }

        return output;
    }

    private static string BuildScope(string schemaName, string objectName)
    {
        return string.Concat("database|", schemaName, "|", objectName);
    }

    [GeneratedRegex(@"(?im)^\s*GO\s*$", RegexOptions.Compiled)]
    private static partial Regex SqlGoSplitRegex();

    [GeneratedRegex(@"(?is)\bCREATE\s+(?:OR\s+ALTER\s+)?(?<type>TABLE|VIEW|PROCEDURE|FUNCTION)\s+(?:(?:\[(?<schema>[^\]]+)\]|(?<schema>[A-Za-z_][A-Za-z0-9_]*))\s*\.\s*)?(?:\[(?<name>[^\]]+)\]|(?<name>[A-Za-z_][A-Za-z0-9_]*))", RegexOptions.Compiled)]
    private static partial Regex SqlDdlRegex();

    [GeneratedRegex(@"\b(BEGIN|END)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex SqlBeginEndRegex();
}
