namespace AgentPipelines.CodeIndexer.Core;

public sealed class GitHubModelsOptions
{
    public const string SectionName = "GitHubModels";

    public string Endpoint { get; set; } = "https://models.inference.ai.azure.com";

    public string ApiKey { get; set; } = string.Empty;

    public string EmbeddingModelId { get; set; } = "text-embedding-3-small";

    public int Dimensions { get; set; } = 1536;

    public string? OrganizationId { get; set; }

    public int RequestTimeoutSeconds { get; set; } = 45;
}
