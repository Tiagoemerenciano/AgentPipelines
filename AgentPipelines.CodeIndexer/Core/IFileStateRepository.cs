namespace AgentPipelines.CodeIndexer.Core;

/// <summary>
/// Interface para persistência e recuperação de estado de indexação de arquivos.
/// Armazena hash SHA256 de arquivos para suportar Delta Indexing.
/// </summary>
public interface IFileStateRepository
{
    /// <summary>
    /// Carrega o mapa de FilePath → Hash SHA256 do armazenamento persistente.
    /// </summary>
    /// <param name="cancellationToken">Token de cancelamento.</param>
    /// <returns>Dicionário de FilePath → Hash SHA256.</returns>
    Task<Dictionary<string, string>> LoadStateAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Salva o mapa de FilePath → Hash SHA256 no armazenamento persistente.
    /// </summary>
    /// <param name="fileHashes">Dicionário de FilePath → Hash SHA256.</param>
    /// <param name="cancellationToken">Token de cancelamento.</param>
    Task SaveStateAsync(Dictionary<string, string> fileHashes, CancellationToken cancellationToken = default);

    /// <summary>
    /// Calcula o hash SHA256 de um arquivo a partir de seu conteúdo.
    /// </summary>
    /// <param name="content">Conteúdo do arquivo.</param>
    /// <returns>Hash SHA256 em formato hexadecimal lowercase.</returns>
    string ComputeHash(string content);

    /// <summary>
    /// Remove uma entrada de arquivo do estado armazenado.
    /// </summary>
    /// <param name="filePath">Caminho do arquivo.</param>
    /// <param name="cancellationToken">Token de cancelamento.</param>
    Task RemoveFileStateAsync(string filePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Carrega o índice de chunks por arquivo (FilePath -> lista de IDs de chunks persistidos).
    /// </summary>
    Task<Dictionary<string, List<Guid>>> LoadChunkIndexAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Salva o índice de chunks por arquivo (FilePath -> lista de IDs de chunks persistidos).
    /// </summary>
    Task SaveChunkIndexAsync(Dictionary<string, List<Guid>> chunkIndex, CancellationToken cancellationToken = default);

    /// <summary>
    /// Carrega o mapa de FilePath → Layer para detecção de mudanças de classificação semântica.
    /// </summary>
    /// <param name="cancellationToken">Token de cancelamento.</param>
    /// <returns>Dicionário de FilePath → LayerEnum (como string).</returns>
    Task<Dictionary<string, string>> LoadLayerStateAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Salva o mapa de FilePath → Layer no armazenamento persistente.
    /// </summary>
    /// <param name="layerMapping">Dicionário de FilePath → LayerEnum (como string).</param>
    /// <param name="cancellationToken">Token de cancelamento.</param>
    Task SaveLayerStateAsync(Dictionary<string, string> layerMapping, CancellationToken cancellationToken = default);
}
