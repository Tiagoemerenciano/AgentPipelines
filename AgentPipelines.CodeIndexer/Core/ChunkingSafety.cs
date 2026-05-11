using System.Text;

namespace AgentPipelines.CodeIndexer.Core;

internal static class ChunkingSafety
{
    public const int MaxTokensPerChunk = 6000;
    private const int ApproxCharsPerToken = 4;
    private const int MaxCharsPerChunk = MaxTokensPerChunk * ApproxCharsPerToken;

    public static bool IsWithinTokenLimit(string content)
    {
        return EstimateTokens(content) <= MaxTokensPerChunk;
    }

    public static int EstimateTokens(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return 0;
        }

        return Math.Max(1, content.Length / ApproxCharsPerToken);
    }

    public static IReadOnlyList<string> SplitByMaxSize(string content)
    {
        if (string.IsNullOrWhiteSpace(content) || content.Length <= MaxCharsPerChunk)
        {
            return [content];
        }

        List<string> chunks = [];
        int start = 0;

        while (start < content.Length)
        {
            int remaining = content.Length - start;
            if (remaining <= MaxCharsPerChunk)
            {
                string tail = content[start..].Trim();
                if (!string.IsNullOrWhiteSpace(tail))
                {
                    chunks.Add(tail);
                }

                break;
            }

            int targetEnd = start + MaxCharsPerChunk;
            int splitPoint = FindNearestSplitPoint(content, start, targetEnd);
            if (splitPoint <= start)
            {
                splitPoint = targetEnd;
            }

            string piece = content[start..splitPoint].Trim();
            if (!string.IsNullOrWhiteSpace(piece))
            {
                chunks.Add(piece);
            }

            start = splitPoint;
        }

        return chunks;
    }

    public static IReadOnlyList<string> PrefixWithHeader(string header, IEnumerable<string> parts)
    {
        string normalizedHeader = string.IsNullOrWhiteSpace(header) ? string.Empty : header.TrimEnd() + Environment.NewLine + Environment.NewLine;
        List<string> result = [];

        foreach (string part in parts)
        {
            if (string.IsNullOrWhiteSpace(part))
            {
                continue;
            }

            string candidate = string.Concat(normalizedHeader, part.Trim());
            if (IsWithinTokenLimit(candidate))
            {
                result.Add(candidate);
                continue;
            }

            foreach (string fallback in SplitByMaxSize(candidate))
            {
                if (!string.IsNullOrWhiteSpace(fallback))
                {
                    result.Add(fallback);
                }
            }
        }

        return result;
    }

    private static int FindNearestSplitPoint(string text, int start, int targetEnd)
    {
        int searchStart = Math.Max(start, targetEnd - 400);
        for (int index = targetEnd; index >= searchStart; index--)
        {
            char current = text[index - 1];
            if (current == '\n' || current == ';' || current == '}' || current == ')')
            {
                return index;
            }
        }

        return targetEnd;
    }
}
