using System.ComponentModel;
using System.Text;
using AgentPipelines.CodeIndexer.Models;
using AgentPipelines.Shared.Contracts;
using Microsoft.Extensions.VectorData;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.Embeddings;

namespace AgentPipelines.Tools.Search;

public sealed class CodeSearchTool(
    IVectorStoreRecordCollection<Guid, CodeSnippet> snippetCollection,
    ITextEmbeddingGenerationService embeddingGenerationService)
{
    private readonly IVectorStoreRecordCollection<Guid, CodeSnippet> _snippetCollection = snippetCollection;
    private readonly ITextEmbeddingGenerationService _embeddingGenerationService = embeddingGenerationService;

    [KernelFunction("search_code")]
    [Description("Searches indexed source code snippets using semantic similarity and strict metadata filters. Returns formatted chunks with file path, layer, and snippet content to support business-rule inspection workflows.")]
    public async Task<string> SearchCodeAsync(
        [Description("Natural language query describing the business rule or implementation behavior to inspect.")] string query,
        [Description("Optional architecture layer filter. When provided, only snippets tagged with this exact layer are returned.")] LayerEnum? layer = null,
        [Description("Optional source language filter (for example: CSharp, TypeScript, Tsx, SqlServer, Markdown). Applied as an exact metadata match.")] string? language = null,
        [Description("Maximum number of snippets returned. Accepted range is 1 to 20.")] int top = 5,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<CodeSearchHit> hits = await SearchDetailedAsync(query, layer, language, top, cancellationToken).ConfigureAwait(false);

        if (hits.Count == 0)
        {
            return "No matching chunks were found for the given query and filters.";
        }

        StringBuilder builder = new();
        foreach (CodeSearchHit hit in hits)
        {
            builder.AppendLine("--- START CHUNK ---");
            builder.Append("FilePath: ").AppendLine(hit.FilePath);
            builder.Append("Layer: ").AppendLine(hit.Layer.ToString());
            builder.Append("Relevance: ").AppendLine(hit.Relevance.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture));
            builder.AppendLine("Content:");
            builder.AppendLine(hit.Content);
            builder.AppendLine("--- END CHUNK ---");
            builder.AppendLine();
        }

        return builder.ToString().TrimEnd();
    }

    public async Task<IReadOnlyList<CodeSearchHit>> SearchDetailedAsync(
        string query,
        LayerEnum? layer,
        string? language,
        int top,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        int safeTop = Math.Clamp(top, 1, 20);
        ReadOnlyMemory<float> queryEmbedding = await _embeddingGenerationService
            .GenerateEmbeddingAsync(query, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        VectorSearchFilter? filter = BuildStrictFilter(layer, language);
        VectorSearchOptions options = new()
        {
            Top = safeTop,
            Filter = filter
        };

        VectorSearchResults<CodeSnippet> searchResults = await _snippetCollection
            .VectorizedSearchAsync(queryEmbedding, options, cancellationToken)
            .ConfigureAwait(false);

        List<CodeSearchHit> hits = [];
        await foreach (VectorSearchResult<CodeSnippet> result in searchResults.Results.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (result.Record is null)
            {
                continue;
            }

            LayerEnum parsedLayer = Enum.TryParse<LayerEnum>(result.Record.Layer, out LayerEnum layerValue)
                ? layerValue
                : LayerEnum.Backend;

            hits.Add(new CodeSearchHit(
                result.Record.FilePath,
                parsedLayer,
                result.Record.Content,
                result.Score ?? 0));
        }

        return hits;
    }

    private static VectorSearchFilter? BuildStrictFilter(LayerEnum? layer, string? language)
    {
        VectorSearchFilter? filter = null;

        if (layer.HasValue)
        {
            filter ??= new VectorSearchFilter();
            filter.EqualTo(nameof(CodeSnippet.TagLayer), layer.Value.ToString());
        }

        if (!string.IsNullOrWhiteSpace(language))
        {
            filter ??= new VectorSearchFilter();
            filter.EqualTo(nameof(CodeSnippet.TagLanguage), language.Trim());
        }

        return filter;
    }
}

public sealed record CodeSearchHit(
    string FilePath,
    LayerEnum Layer,
    string Content,
    double Relevance);