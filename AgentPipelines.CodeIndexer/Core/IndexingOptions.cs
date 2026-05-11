namespace AgentPipelines.CodeIndexer.Core;

public sealed class IndexingOptions
{
    public const string SectionName = "Indexing";

    /// <summary>
    /// Lista de padrões de caminho/arquivo a serem excluídos da indexação.
    /// </summary>
    public List<string> ExcludePatterns { get; set; } =
    [
        ".git",
        ".vs",
        ".vscode",
        "bin",
        "obj",
        "dist",
        "out",
        "build",
        "node_modules",
        "bower_components",
        "packages",
        ".exe",
        ".dll",
        ".pdb",
        ".map",
        ".log",
        "package-lock.json",
        "yarn.lock"
    ];

    /// <summary>
    /// Lista de fontes de código a serem indexadas.
    /// Cada fonte define seu caminho, layer (Backend, Frontend, Testing, Database) e linguagem.
    /// </summary>
    public List<SourceConfig> Sources { get; set; } = [];
}
