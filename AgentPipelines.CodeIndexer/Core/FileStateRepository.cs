using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace AgentPipelines.CodeIndexer.Core;

/// <summary>
/// Implementação de repositório de estado com persistência em arquivo JSON.
/// Armazena mapa de FilePath → Hash SHA256 para suporte a Delta Indexing.
/// </summary>
public sealed class FileStateRepository(
    string stateFilePath,
    ILogger<FileStateRepository> logger) : IFileStateRepository
{
    private readonly string _stateFilePath = stateFilePath;
    private readonly string _chunkIndexFilePath = Path.Combine(
        Path.GetDirectoryName(stateFilePath) ?? string.Empty,
        "chunk-index.json");
    private readonly string _layerStateFilePath = Path.Combine(
        Path.GetDirectoryName(stateFilePath) ?? string.Empty,
        "layer-state.json");
    private readonly ILogger<FileStateRepository> _logger = logger;
    private readonly object _lockObj = new();

    public async Task<Dictionary<string, string>> LoadStateAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_stateFilePath))
        {
            _logger.LogInformation("Arquivo de estado nao encontrado: {StatePath}. Iniciando indexacao completa.", _stateFilePath);
            return new Dictionary<string, string>();
        }

        try
        {
            lock (_lockObj)
            {
                string json = File.ReadAllText(_stateFilePath);
                Dictionary<string, string>? state = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                return state ?? new Dictionary<string, string>();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Erro ao carregar arquivo de estado: {StatePath}. Iniciando indexacao completa.", _stateFilePath);
            return new Dictionary<string, string>();
        }
    }

    public async Task SaveStateAsync(Dictionary<string, string> fileHashes, CancellationToken cancellationToken = default)
    {
        try
        {
            string? directory = Path.GetDirectoryName(_stateFilePath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            lock (_lockObj)
            {
                string json = JsonSerializer.Serialize(fileHashes, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(_stateFilePath, json);
            }

            _logger.LogDebug("Estado de indexacao salvo: {Count} entradas em {StatePath}", fileHashes.Count, _stateFilePath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Erro ao salvar arquivo de estado: {StatePath}", _stateFilePath);
            throw;
        }
    }

    public string ComputeHash(string content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return string.Empty;
        }

        using (SHA256 sha256 = SHA256.Create())
        {
            byte[] hashedBytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(content));
            return Convert.ToHexString(hashedBytes).ToLowerInvariant();
        }
    }

    public async Task RemoveFileStateAsync(string filePath, CancellationToken cancellationToken = default)
    {
        try
        {
            Dictionary<string, string> state = await LoadStateAsync(cancellationToken).ConfigureAwait(false);

            if (state.Remove(filePath))
            {
                await SaveStateAsync(state, cancellationToken).ConfigureAwait(false);
                _logger.LogDebug("Arquivo removido do estado: {FilePath}", filePath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Erro ao remover arquivo do estado: {FilePath}", filePath);
        }
    }

    public async Task<Dictionary<string, List<Guid>>> LoadChunkIndexAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_chunkIndexFilePath))
        {
            return new Dictionary<string, List<Guid>>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            lock (_lockObj)
            {
                string json = File.ReadAllText(_chunkIndexFilePath);
                Dictionary<string, List<Guid>>? index = JsonSerializer.Deserialize<Dictionary<string, List<Guid>>>(json);
                return index ?? new Dictionary<string, List<Guid>>(StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Erro ao carregar indice de chunks. Um novo indice sera criado.");
            return new Dictionary<string, List<Guid>>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public async Task SaveChunkIndexAsync(Dictionary<string, List<Guid>> chunkIndex, CancellationToken cancellationToken = default)
    {
        try
        {
            string? directory = Path.GetDirectoryName(_chunkIndexFilePath);
            if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            lock (_lockObj)
            {
                string json = JsonSerializer.Serialize(chunkIndex, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(_chunkIndexFilePath, json);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Erro ao salvar indice de chunks em {ChunkIndexPath}", _chunkIndexFilePath);
            throw;
        }
    }

    public async Task<Dictionary<string, string>> LoadLayerStateAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_layerStateFilePath))
        {
            _logger.LogDebug("Arquivo de estado de layer nao encontrado. Iniciando com mapa vazio.");
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            lock (_lockObj)
            {
                string json = File.ReadAllText(_layerStateFilePath);
                Dictionary<string, string>? layerState = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                return layerState ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Erro ao carregar estado de layer. Um novo mapa sera criado.");
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public async Task SaveLayerStateAsync(Dictionary<string, string> layerMapping, CancellationToken cancellationToken = default)
    {
        try
        {
            string? directory = Path.GetDirectoryName(_layerStateFilePath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            lock (_lockObj)
            {
                string json = JsonSerializer.Serialize(layerMapping, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(_layerStateFilePath, json);
            }

            _logger.LogDebug("Estado de layer salvo: {Count} entradas em {LayerStatePath}", layerMapping.Count, _layerStateFilePath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Erro ao salvar arquivo de estado de layer: {LayerStatePath}", _layerStateFilePath);
            throw;
        }
    }
}
