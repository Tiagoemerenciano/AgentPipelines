namespace AgentPipelines.CodeIndexer.Core;

public sealed record ChunkingUnit(
    string SymbolName,
    string Scope,
    string Content);
