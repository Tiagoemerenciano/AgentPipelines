using AgentPipelines.Shared.Contracts;

namespace AgentPipelines.CodeIndexer.Core;

public sealed record CodeChunk(
    string FilePath,
    LayerEnum Layer,
    SourceLanguage Language,
    string SymbolName,
    string NamespaceName,
    string Content);
