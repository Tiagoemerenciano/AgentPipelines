namespace AgentPipelines.Shared.Contracts;

public sealed record AnalysisRequest(
    string Query,
    string? Language = null,
    int Top = 5,
    bool AnalyzePlanningConsistency = false);

public sealed record AnalysisResponse(
    string Answer,
    bool HasConflict,
    IReadOnlyList<SourceReference> Sources);

public sealed record SourceReference(
    string FilePath,
    LayerEnum Layer,
    double Relevance);