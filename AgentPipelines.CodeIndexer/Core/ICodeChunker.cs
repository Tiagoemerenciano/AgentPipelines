using AgentPipelines.Shared.Contracts;

namespace AgentPipelines.CodeIndexer.Core;

public interface ICodeChunker
{
    SourceLanguage Language { get; }

    bool CanHandle(string fileExtension);

    IReadOnlyList<ChunkingUnit> Chunk(string filePath, string content);
}
