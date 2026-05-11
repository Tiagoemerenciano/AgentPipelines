namespace AgentPipelines.CodeIndexer.Core;

public interface ISourceCodeProcessor
{
    /// <summary>
    /// Processa e ingesta arquivos de código de múltiplas fontes configuradas no armazenamento vetorial.
    /// </summary>
    /// <param name="forceFullScan">Se true, realiza varredura completa ignorando Delta Indexing. Se false, usa Delta Indexing.</param>
    /// <param name="cancellationToken">Token de cancelamento.</param>
    /// <returns>Número de chunks persistidos.</returns>
    Task<int> ProcessAndIngestAsync(bool forceFullScan = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Processa e ingesta arquivos de código de um diretório específico no armazenamento vetorial.
    /// Mantém compatibilidade com versão anterior.
    /// </summary>
    /// <param name="rootPath">Caminho raiz dos arquivos a indexar.</param>
    /// <param name="forceFullScan">Se true, realiza varredura completa ignorando Delta Indexing. Se false, usa Delta Indexing.</param>
    /// <param name="cancellationToken">Token de cancelamento.</param>
    /// <returns>Número de chunks persistidos.</returns>
    Task<int> ProcessAndIngestAsync(string rootPath, bool forceFullScan = false, CancellationToken cancellationToken = default);
}
