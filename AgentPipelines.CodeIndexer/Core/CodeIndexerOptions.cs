namespace AgentPipelines.CodeIndexer.Core;

public sealed class CodeIndexerOptions
{
    public const string SectionName = "CodeIndexer";

    public string CollectionName { get; set; } = "code-snippets";

    public int ChannelCapacity { get; set; } = 256;

    public int WorkerCount { get; set; } = Math.Max(2, Environment.ProcessorCount / 2);
}
