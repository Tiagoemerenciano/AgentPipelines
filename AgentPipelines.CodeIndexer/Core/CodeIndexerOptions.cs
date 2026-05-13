namespace AgentPipelines.CodeIndexer.Core;

/// <summary>
/// Opções de configuração do indexador de código.
/// Todos os valores devem ser carregados do appsettings - não há valores padrão hardcoded.
/// </summary>
public sealed class CodeIndexerOptions
{
    public const string SectionName = "CodeIndexer";

    /// <summary>
    /// Nome da coleção no Qdrant onde os snippets serão armazenados.
    /// </summary>
    public required string CollectionName { get; set; }

    /// <summary>
    /// Capacidade do canal de processamento (buffer size).
    /// </summary>
    public required int ChannelCapacity { get; set; }

    /// <summary>
    /// Número de workers para processamento paralelo.
    /// </summary>
    public required int WorkerCount { get; set; }

    /// <summary>
    /// Diretório raiz para busca de código-fonte (pode ser sobrescrito por linha de comando).
    /// </summary>
    public string? SourceRoot { get; set; }
}
