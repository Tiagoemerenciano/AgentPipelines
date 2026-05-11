using Microsoft.Extensions.VectorData;

namespace AgentPipelines.CodeIndexer.Models;

public sealed record CodeSnippet
{
    [VectorStoreRecordKey]
    public Guid Id { get; init; }

    [VectorStoreRecordData]
    public string FilePath { get; init; } = string.Empty;

    [VectorStoreRecordData]
    public string Layer { get; init; } = string.Empty;

    [VectorStoreRecordData]
    public string Language { get; init; } = string.Empty;

    [VectorStoreRecordData]
    public string SymbolName { get; init; } = string.Empty;

    [VectorStoreRecordData]
    public string NamespaceName { get; init; } = string.Empty;

    [VectorStoreRecordData]
    public string TagLanguage { get; init; } = string.Empty;

    [VectorStoreRecordData]
    public string TagLayer { get; init; } = string.Empty;

    [VectorStoreRecordData]
    public string TagFilePath { get; init; } = string.Empty;

    [VectorStoreRecordData]
    public string TagSymbolName { get; init; } = string.Empty;

    [VectorStoreRecordData]
    public string Content { get; init; } = string.Empty;

    [VectorStoreRecordVector(Dimensions: 1536)]
    public ReadOnlyMemory<float> Embedding { get; init; }
}
