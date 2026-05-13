using AgentPipelines.CodeIndexer.Models;
using AgentPipelines.Shared.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.VectorData;
using Polly;

namespace AgentPipelines.CodeIndexer.Core;

public sealed class SourceCodeProcessor(
    IEnumerable<ICodeChunker> chunkers,
    IEmbeddingService embeddingService,
    IVectorStoreRecordCollection<Guid, CodeSnippet> snippetCollection,
    IAsyncPolicy<IReadOnlyList<ReadOnlyMemory<float>>> embeddingRetryPolicy,
    IFileStateRepository fileStateRepository,
    IOptions<IndexingOptions> indexingOptions,
    ILogger<SourceCodeProcessor> logger) : ISourceCodeProcessor
{
    private const int BatchSize = 10;
    private const int DelayBetweenBatchesMs = 4000; // 4 seconds for 15 RPM compliance
    private const int CSharpSafetyTokenThreshold = 7000;
    private const int CSharpSafetyCharsPerToken = 3;
    private const int FallbackSplitTargetTokens = 4000;
    private const int FallbackSplitOverlapChars = 200;
    private const int MinifiedLineThreshold = 1000;

    private readonly IReadOnlyList<ICodeChunker> _chunkers = chunkers.ToList();
    private readonly IEmbeddingService _embeddingService = embeddingService;
    private readonly IVectorStoreRecordCollection<Guid, CodeSnippet> _snippetCollection = snippetCollection;
    private readonly IAsyncPolicy<IReadOnlyList<ReadOnlyMemory<float>>> _embeddingRetryPolicy = embeddingRetryPolicy;
    private readonly IFileStateRepository _fileStateRepository = fileStateRepository;
    private readonly IndexingOptions _indexingOptions = indexingOptions.Value;
    private readonly HashSet<string> _excludePatterns = indexingOptions.Value.ExcludePatterns
        .Where(static pattern => !string.IsNullOrWhiteSpace(pattern))
        .Select(static pattern => pattern.Trim().ToLowerInvariant())
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger<SourceCodeProcessor> _logger = logger;

    /// <summary>
    /// Processa e ingesta arquivos de múltiplas fontes configuradas.
    /// </summary>
    public async Task<int> ProcessAndIngestAsync(bool forceFullScan = false, CancellationToken cancellationToken = default)
    {
        if (_indexingOptions.Sources.Count == 0)
        {
            _logger.LogWarning("Nenhuma fonte configurada em Indexing:Sources. Nenhum arquivo será indexado.");
            return 0;
        }

        await _snippetCollection.CreateCollectionIfNotExistsAsync(cancellationToken).ConfigureAwait(false);

        int totalIndexed = 0;
        List<SourceConfig> validSources = _indexingOptions.Sources.Where(s => s.IsValid()).ToList();

        if (validSources.Count == 0)
        {
            _logger.LogError("Nenhuma fonte configurada validamente. Verifique Indexing:Sources no appsettings.json");
            return 0;
        }

        _logger.LogInformation("Iniciando processamento de {SourceCount} fontes de código", validSources.Count);

        foreach (SourceConfig source in validSources)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                _logger.LogInformation("Processando fonte: {SourceName} em {SourcePath} (Layer: {Layer}, Language: {Language})",
                    source.Name, source.Path, source.Layer, source.Language);

                int sourceIndexed = await ProcessSingleSourceAsync(source, forceFullScan, cancellationToken).ConfigureAwait(false);
                totalIndexed += sourceIndexed;

                _logger.LogInformation("Fonte {SourceName} finalizada. Chunks indexados: {Count}", source.Name, sourceIndexed);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro ao processar fonte {SourceName}. O processamento continuará para as próximas fontes.", source.Name);
            }
        }

        _logger.LogInformation("Processamento de todas as fontes concluído. Total de chunks indexados: {Total}", totalIndexed);
        return totalIndexed;
    }

    /// <summary>
    /// Compatibilidade com versão anterior - processa um diretório específico.
    /// </summary>
    public async Task<int> ProcessAndIngestAsync(string rootPath, bool forceFullScan = false, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(rootPath))
        {
            return 0;
        }

        // Criar uma SourceConfig para compatibilidade
        SourceLanguage language = SourceLanguage.CSharp; // default
        SourceConfig sourceConfig = new(
            Name: "legacy-single-source",
            Path: rootPath,
            Layer: LayerEnum.Backend.ToString(),
            Language: language.ToString()
        );

        return await ProcessSingleSourceAsync(sourceConfig, forceFullScan, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Processa uma única fonte de código.
    /// </summary>
    private async Task<int> ProcessSingleSourceAsync(SourceConfig source, bool forceFullScan, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(source.Path))
        {
            _logger.LogWarning("Caminho de fonte não existe: {Path}", source.Path);
            return 0;
        }

        await _snippetCollection.CreateCollectionIfNotExistsAsync(cancellationToken).ConfigureAwait(false);

        // Parse source language and layer
        SourceLanguage sourceLanguage = ParseSourceLanguage(source.Language);
        LayerEnum sourceLayer = ParseSourceLayer(source.Layer);

        // Load current state (file hashes and layer classifications)
        Dictionary<string, string> currentState = forceFullScan
            ? new()
            : await _fileStateRepository.LoadStateAsync(cancellationToken).ConfigureAwait(false);
        Dictionary<string, string> previousLayerState = forceFullScan
            ? new()
            : await _fileStateRepository.LoadLayerStateAsync(cancellationToken).ConfigureAwait(false);
        Dictionary<string, List<Guid>> chunkIndex = forceFullScan
            ? new Dictionary<string, List<Guid>>(StringComparer.OrdinalIgnoreCase)
            : await _fileStateRepository.LoadChunkIndexAsync(cancellationToken).ConfigureAwait(false);

        IReadOnlyList<string> files = EnumerateIncludedFiles(source.Path);

        int totalFiles = files.Count();
        int skippedFiles = 0;
        int processedFiles = 0;
        int reclassifiedFiles = 0;

        List<ChunkMetadata> allChunks = [];
        Dictionary<string, string> newState = new(currentState);
        Dictionary<string, string> pendingHashes = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> pendingLayerState = new(previousLayerState, StringComparer.OrdinalIgnoreCase);

        // Phase 1: Collect chunks only from changed/new files (Delta Indexing) + Layer change detection
        foreach (string filePath in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (IsExcludedPath(filePath, isDirectory: false))
                {
                    _logger.LogDebug("Arquivo ignorado por padrao de exclusao: {FilePath}", filePath);
                    continue;
                }

                string fileExtension = Path.GetExtension(filePath);
                ICodeChunker? chunker = _chunkers.FirstOrDefault(chunk => chunk.CanHandle(fileExtension));

                if (chunker is null)
                {
                    continue;
                }

                string fileContent = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);

                if (HasExtremelyLongLine(fileContent, MinifiedLineThreshold))
                {
                    skippedFiles++;
                    _logger.LogInformation(
                        "Arquivo ignorado por linha extremamente longa (possivelmente minificado/binario): {FilePath}",
                        filePath);
                    continue;
                }

                string currentHash = _fileStateRepository.ComputeHash(fileContent);
                string sourceLayerStr = sourceLayer.ToString();

                // Check if Layer has changed (semantic re-indexing trigger)
                bool layerChanged = false;
                if (previousLayerState.TryGetValue(filePath, out string? previousLayerStr))
                {
                    if (previousLayerStr != sourceLayerStr)
                    {
                        layerChanged = true;
                        reclassifiedFiles++;
                        _logger.LogWarning(
                            "Arquivo reclassificado de Layer {OldLayer} para {NewLayer}: {FilePath}",
                            previousLayerStr,
                            sourceLayerStr,
                            filePath);
                    }
                }

                // Check if file has changed (Delta Indexing logic)
                bool fileChanged = !currentState.TryGetValue(filePath, out string? storedHash) || storedHash != currentHash;

                if (!fileChanged && !layerChanged)
                {
                    skippedFiles++;
                    _logger.LogDebug("Arquivo ignorado por hash inalterado e layer consistente: {FilePath}", filePath);
                    continue;
                }

                _logger.LogInformation(
                    "Processando arquivo: {FilePath} (novo/alterado{LayerMarker}) - Fonte: {SourceName}",
                    filePath,
                    layerChanged ? " - LAYER MUDOU" : string.Empty,
                    source.Name);

                // Remove old chunks from this file (before re-indexing)
                await RemoveFileChunksAsync(filePath, chunkIndex, cancellationToken).ConfigureAwait(false);

                IReadOnlyList<ChunkingUnit> chunks = chunker.Chunk(filePath, fileContent);
                int fileChunkCount = 0;

                foreach (ChunkingUnit chunk in chunks)
                {
                    if (string.IsNullOrWhiteSpace(chunk.Content))
                    {
                        continue;
                    }

                    IReadOnlyList<ChunkingUnit> safeUnits = EnsureGranularSafety(chunk, sourceLanguage);
                    foreach (ChunkingUnit safeUnit in safeUnits)
                    {
                        allChunks.Add(new ChunkMetadata(
                            ChunkingUnit: safeUnit,
                            FilePath: filePath,
                            Layer: sourceLayer,
                            Language: sourceLanguage
                        ));
                        fileChunkCount++;
                    }
                }

                if (fileChunkCount > 0)
                {
                    processedFiles++;
                    pendingHashes[filePath] = currentHash;
                    pendingLayerState[filePath] = sourceLayerStr;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Falha ao processar arquivo {FilePath}. O indexador continuara para os proximos arquivos.", filePath);
            }
        }

        // Run orphan cleanup only after scan completion to avoid accidental deletions.
        // IMPORTANT: scopeRootPath restricts orphan detection to the current source only,
        // preventing files from other sources (e.g., Frontend) from being misidentified as orphans.
        await CleanupOrphanedFilesAsync(files, newState, chunkIndex, source.Path, cancellationToken).ConfigureAwait(false);

        // Phase 2: Process chunks in batches with resilience and rate limiting
        BatchProcessingResult batchResult = await ProcessChunksInBatchesAsync(
            allChunks,
            chunkIndex,
            pendingHashes,
            newState,
            cancellationToken).ConfigureAwait(false);
        int indexedCount = batchResult.IndexedCount;

        // Phase 3: Persist updated state (hashes, chunks, layers)
        await _fileStateRepository.SaveStateAsync(newState, cancellationToken).ConfigureAwait(false);
        await _fileStateRepository.SaveChunkIndexAsync(chunkIndex, cancellationToken).ConfigureAwait(false);
        await _fileStateRepository.SaveLayerStateAsync(pendingLayerState, cancellationToken).ConfigureAwait(false);

        double deltaEfficiency = totalFiles == 0
            ? 0
            : (double)skippedFiles / totalFiles * 100;

        string telemetrySummary = string.Join(Environment.NewLine,
            $"===== Delta Telemetry [{source.Name}] =====",
            string.Concat("TotalFiles: ", totalFiles),
            string.Concat("SkippedFiles: ", skippedFiles),
            string.Concat("ProcessedFiles: ", processedFiles),
            string.Concat("ReclassifiedFiles: ", reclassifiedFiles),
            string.Concat("Delta Efficiency: ", deltaEfficiency.ToString("F2"), "%"),
            "===========================");

        Console.WriteLine(telemetrySummary);
        _logger.LogInformation(
            "Delta Telemetry [{SourceName}] => TotalFiles: {TotalFiles}, SkippedFiles: {SkippedFiles}, ProcessedFiles: {ProcessedFiles}, ReclassifiedFiles: {ReclassifiedFiles}, DeltaEfficiency: {DeltaEfficiency:F2}%",
            source.Name,
            totalFiles,
            skippedFiles,
            processedFiles,
            reclassifiedFiles,
            deltaEfficiency);

        if (batchResult.FailedItems.Count > 0)
        {
            _logger.LogError("===== Relatorio de Falhas de Indexacao [{SourceName}] =====", source.Name);
            foreach (FailedChunk failed in batchResult.FailedItems)
            {
                _logger.LogError(
                    "Arquivo: {FilePath} | Simbolo: {SymbolName} | Erro: {Error}",
                    failed.FilePath,
                    failed.SymbolName,
                    failed.Error);
            }

            _logger.LogError("===== Total de Falhas: {Count} =====", batchResult.FailedItems.Count);
        }

        _logger.LogInformation("Ingestao da fonte {SourceName} concluida. Chunks persistidos: {Count}. Delta Indexing ativo.", source.Name, indexedCount);
        return indexedCount;
    }

    private IReadOnlyList<string> EnumerateIncludedFiles(string rootPath)
    {
        List<string> result = [];
        Stack<string> pendingDirectories = new();
        pendingDirectories.Push(rootPath);

        while (pendingDirectories.Count > 0)
        {
            string currentDirectory = pendingDirectories.Pop();

            IEnumerable<string> childDirectories;
            IEnumerable<string> childFiles;

            try
            {
                childDirectories = Directory.EnumerateDirectories(currentDirectory);
                childFiles = Directory.EnumerateFiles(currentDirectory);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Falha ao enumerar diretorio {Directory}. O scan continuara.", currentDirectory);
                continue;
            }

            foreach (string childDirectory in childDirectories)
            {
                if (IsExcludedPath(childDirectory, isDirectory: true))
                {
                    continue;
                }

                pendingDirectories.Push(childDirectory);
            }

            foreach (string filePath in childFiles)
            {
                if (IsExcludedPath(filePath, isDirectory: false))
                {
                    continue;
                }

                if (!SupportedFileExtensions.All.Contains(Path.GetExtension(filePath), StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                result.Add(filePath);
            }
        }

        return result;
    }

    private bool IsExcludedPath(string path, bool isDirectory)
    {
        if (_excludePatterns.Count == 0)
        {
            return false;
        }

        string normalizedPath = path.Replace('\\', '/').ToLowerInvariant();
        string fileName = Path.GetFileName(path).ToLowerInvariant();
        string extension = Path.GetExtension(path).ToLowerInvariant();
        string[] pathSegments = normalizedPath
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (string pattern in _excludePatterns)
        {
            string normalizedPattern = pattern.Replace('\\', '/').Trim('/');
            if (string.IsNullOrWhiteSpace(normalizedPattern))
            {
                continue;
            }

            if (normalizedPattern.Contains('/'))
            {
                if (normalizedPath.Contains(normalizedPattern, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                continue;
            }

            if (!isDirectory && string.Equals(fileName, normalizedPattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!isDirectory && normalizedPattern.StartsWith('.') && string.Equals(extension, normalizedPattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (pathSegments.Contains(normalizedPattern, StringComparer.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasExtremelyLongLine(string content, int threshold)
    {
        int currentLineLength = 0;
        foreach (char character in content)
        {
            if (character == '\n' || character == '\r')
            {
                currentLineLength = 0;
                continue;
            }

            currentLineLength++;
            if (currentLineLength > threshold)
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<ChunkingUnit> EnsureGranularSafety(ChunkingUnit chunk, SourceLanguage language)
    {
        if (language != SourceLanguage.CSharp)
        {
            return [chunk];
        }

        if (EstimateTokensForCSharp(chunk.Content) <= CSharpSafetyTokenThreshold)
        {
            return [chunk];
        }

        IReadOnlyList<string> parts = SplitContentRecursively(
            chunk.Content,
            maxTokens: CSharpSafetyTokenThreshold,
            targetTokens: FallbackSplitTargetTokens,
            overlapChars: FallbackSplitOverlapChars);

        List<ChunkingUnit> output = [];
        for (int index = 0; index < parts.Count; index++)
        {
            output.Add(new ChunkingUnit(
                SymbolName: string.Concat(chunk.SymbolName, "_part", index + 1),
                Scope: chunk.Scope,
                Content: parts[index]));
        }

        return output;
    }

    private static int EstimateTokensForCSharp(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return 0;
        }

        return Math.Max(1, content.Length / CSharpSafetyCharsPerToken);
    }

    private static IReadOnlyList<string> SplitContentRecursively(string content, int maxTokens, int targetTokens, int overlapChars)
    {
        if (EstimateTokensForCSharp(content) <= maxTokens)
        {
            return [content];
        }

        int targetChars = targetTokens * CSharpSafetyCharsPerToken;
        if (content.Length <= targetChars)
        {
            int midpoint = content.Length / 2;
            int overlap = Math.Min(overlapChars, Math.Min(midpoint, content.Length - midpoint));

            string left = content[..Math.Min(content.Length, midpoint + overlap)];
            string right = content[Math.Max(0, midpoint - overlap)..];

            List<string> splitByHalf = [];
            splitByHalf.AddRange(SplitContentRecursively(left, maxTokens, targetTokens, overlapChars));
            splitByHalf.AddRange(SplitContentRecursively(right, maxTokens, targetTokens, overlapChars));
            return splitByHalf;
        }

        List<string> chunks = [];
        int start = 0;
        while (start < content.Length)
        {
            int endExclusive = Math.Min(content.Length, start + targetChars);
            string piece = content[start..endExclusive];

            if (!string.IsNullOrWhiteSpace(piece))
            {
                if (EstimateTokensForCSharp(piece) <= maxTokens)
                {
                    chunks.Add(piece);
                }
                else
                {
                    chunks.AddRange(SplitContentRecursively(piece, maxTokens, targetTokens, overlapChars));
                }
            }

            if (endExclusive >= content.Length)
            {
                break;
            }

            start = Math.Max(0, endExclusive - overlapChars);
        }

        return chunks;
    }

    private async Task<BatchProcessingResult> ProcessChunksInBatchesAsync(
        List<ChunkMetadata> chunks,
        Dictionary<string, List<Guid>> chunkIndex,
        Dictionary<string, string> pendingHashes,
        Dictionary<string, string> state,
        CancellationToken cancellationToken)
    {
        int indexedCount = 0;
        List<FailedChunk> failedItems = [];
        Dictionary<string, int> expectedChunksByFile = chunks
            .GroupBy(static chunk => chunk.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.Count(), StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> persistedChunksByFile = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> syncedFiles = new(state.Keys, StringComparer.OrdinalIgnoreCase);

        int totalBatches = (chunks.Count + BatchSize - 1) / BatchSize;

        // Process chunks in batches
        for (int i = 0; i < chunks.Count; i += BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();

            List<ChunkMetadata> batch = chunks.Skip(i).Take(BatchSize).ToList();
            List<string> batchContents = batch.Select(m => m.ChunkingUnit.Content).ToList();
            List<(ChunkMetadata Metadata, ReadOnlyMemory<float> Embedding)> batchPairs = [];

            int currentBatchNumber = i / BatchSize + 1;
            _logger.LogInformation("Processando lote {CurrentBatch}/{TotalBatches} com {ChunkCount} chunks", currentBatchNumber, totalBatches, batch.Count);

            try
            {
                // Call embedding service with Polly retry policy
                IReadOnlyList<ReadOnlyMemory<float>> embeddings = await _embeddingRetryPolicy.ExecuteAsync(
                    async () =>
                    {
                        return await _embeddingService.GenerateBatchAsync(batchContents, cancellationToken)
                            .ConfigureAwait(false);
                    }).ConfigureAwait(false);

                // Pair embeddings with chunk metadata
                int pairCount = Math.Min(batch.Count, embeddings.Count);
                for (int j = 0; j < pairCount; j++)
                {
                    batchPairs.Add((batch[j], embeddings[j]));
                }

                if (embeddings.Count < batch.Count)
                {
                    for (int j = embeddings.Count; j < batch.Count; j++)
                    {
                        ChunkMetadata missingItem = batch[j];
                        string error = "Embedding ausente no retorno do lote.";
                        failedItems.Add(new FailedChunk(missingItem.FilePath, missingItem.ChunkingUnit.SymbolName, error));
                        _logger.LogError(
                            "Falha no item do lote. Arquivo culpado: {FilePath} | Simbolo: {SymbolName} | Erro: {Error}",
                            missingItem.FilePath,
                            missingItem.ChunkingUnit.SymbolName,
                            error);
                    }
                }

                // Rate limiting: delay between batches (4 seconds for 15 RPM compliance)
                if (i + BatchSize < chunks.Count)
                {
                    _logger.LogInformation("Aguardando {DelayMs}ms antes do proximo lote", DelayBetweenBatchesMs);
                    await Task.Delay(DelayBetweenBatchesMs, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                int failedBatchNumber = i / BatchSize + 1;
                _logger.LogWarning(ex, "Erro ao processar lote {CurrentBatch}/{TotalBatches}. Iniciando fallback por item.", failedBatchNumber, totalBatches);

                foreach (ChunkMetadata item in batch)
                {
                    try
                    {
                        ReadOnlyMemory<float> embedding = await _embeddingService
                            .GenerateAsync(item.ChunkingUnit.Content, cancellationToken)
                            .ConfigureAwait(false);

                        if (embedding.IsEmpty)
                        {
                            string emptyError = "Embedding vazio no fallback por item.";
                            failedItems.Add(new FailedChunk(item.FilePath, item.ChunkingUnit.SymbolName, emptyError));
                            _logger.LogError(
                                "Falha no fallback por item. Arquivo culpado: {FilePath} | Simbolo: {SymbolName} | Erro: {Error}",
                                item.FilePath,
                                item.ChunkingUnit.SymbolName,
                                emptyError);
                            continue;
                        }

                        batchPairs.Add((item, embedding));
                    }
                    catch (Exception itemEx)
                    {
                        failedItems.Add(new FailedChunk(item.FilePath, item.ChunkingUnit.SymbolName, itemEx.Message));
                        _logger.LogError(
                            itemEx,
                            "Falha no fallback por item. Arquivo culpado: {FilePath} | Simbolo: {SymbolName}",
                            item.FilePath,
                            item.ChunkingUnit.SymbolName);
                    }
                }
            }

            bool batchHasUpsertError = false;
            int persistedPointsInBatch = 0;
            HashSet<string> candidateFilesForSync = new(StringComparer.OrdinalIgnoreCase);

            foreach ((ChunkMetadata metadata, ReadOnlyMemory<float> embedding) in batchPairs)
            {
                try
                {
                    CodeSnippet record = new()
                    {
                        Id = Guid.NewGuid(),
                        FilePath = metadata.FilePath,
                        Layer = metadata.Layer.ToString(),
                        Language = metadata.Language.ToString(),
                        SymbolName = metadata.ChunkingUnit.SymbolName,
                        NamespaceName = metadata.ChunkingUnit.Scope,
                        TagLanguage = metadata.Language.ToString(),
                        TagLayer = metadata.Layer.ToString(),
                        TagFilePath = metadata.FilePath,
                        TagSymbolName = metadata.ChunkingUnit.SymbolName,
                        Content = metadata.ChunkingUnit.Content,
                        Embedding = embedding
                    };

                    await _snippetCollection.UpsertAsync(record, options: null, cancellationToken).ConfigureAwait(false);

                    if (!chunkIndex.TryGetValue(metadata.FilePath, out List<Guid>? ids))
                    {
                        ids = [];
                        chunkIndex[metadata.FilePath] = ids;
                    }

                    ids.Add(record.Id);
                    persistedPointsInBatch++;
                    indexedCount++;

                    int persistedForFile = persistedChunksByFile.TryGetValue(metadata.FilePath, out int alreadyPersisted)
                        ? alreadyPersisted + 1
                        : 1;

                    persistedChunksByFile[metadata.FilePath] = persistedForFile;
                    candidateFilesForSync.Add(metadata.FilePath);
                }
                catch (Exception upsertEx)
                {
                    batchHasUpsertError = true;
                    failedItems.Add(new FailedChunk(metadata.FilePath, metadata.ChunkingUnit.SymbolName, upsertEx.Message));
                    _logger.LogError(
                        upsertEx,
                        "Falha no upsert do lote {CurrentBatch}/{TotalBatches}. Arquivo culpado: {FilePath} | Simbolo: {SymbolName}",
                        currentBatchNumber,
                        totalBatches,
                        metadata.FilePath,
                        metadata.ChunkingUnit.SymbolName);
                }
            }

            if (batchHasUpsertError)
            {
                _logger.LogWarning("Lote {CurrentBatch}/{TotalBatches} registrou falhas de upsert. Itens validos foram mantidos.", currentBatchNumber, totalBatches);
            }

            List<string> filesConfirmedThisBatch = [];
            foreach (string filePath in candidateFilesForSync)
            {
                if (!pendingHashes.ContainsKey(filePath) || syncedFiles.Contains(filePath))
                {
                    continue;
                }

                int expected = expectedChunksByFile.TryGetValue(filePath, out int expectedCount) ? expectedCount : 0;
                int persisted = persistedChunksByFile.TryGetValue(filePath, out int persistedCount) ? persistedCount : 0;

                if (expected > 0 && persisted >= expected)
                {
                    state[filePath] = pendingHashes[filePath];
                    syncedFiles.Add(filePath);
                    filesConfirmedThisBatch.Add(filePath);
                }
            }

            if (persistedPointsInBatch > 0 || filesConfirmedThisBatch.Count > 0)
            {
                await _fileStateRepository.SaveStateAsync(state, cancellationToken).ConfigureAwait(false);
                await _fileStateRepository.SaveChunkIndexAsync(chunkIndex, cancellationToken).ConfigureAwait(false);

                _logger.LogInformation(
                    "Lote {CurrentBatch}/{TotalBatches}: {PointCount} pontos persistidos com sucesso no Qdrant e sincronizados no Delta Store",
                    currentBatchNumber,
                    totalBatches,
                    persistedPointsInBatch);
            }

            // Rate limiting: delay between batches (4 seconds for 15 RPM compliance)
            if (i + BatchSize < chunks.Count)
            {
                _logger.LogInformation("Aguardando {DelayMs}ms antes do proximo lote", DelayBetweenBatchesMs);
                await Task.Delay(DelayBetweenBatchesMs, cancellationToken).ConfigureAwait(false);
            }
        }

        return new BatchProcessingResult(indexedCount, failedItems);
    }

    /// <summary>
    /// Remove chunks de um arquivo específico do vector store para re-indexação.
    /// </summary>
    private async Task RemoveFileChunksAsync(
        string filePath,
        Dictionary<string, List<Guid>> chunkIndex,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!chunkIndex.TryGetValue(filePath, out List<Guid>? ids) || ids.Count == 0)
            {
                return;
            }

            foreach (Guid id in ids)
            {
                await _snippetCollection.DeleteAsync(id, options: null, cancellationToken).ConfigureAwait(false);
            }

            chunkIndex.Remove(filePath);
            _logger.LogInformation("Chunks antigos removidos para reindexacao de {FilePath}: {Count}", filePath, ids.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Aviso ao remover chunks antigos: {FilePath}", filePath);
        }
    }

    /// <summary>
    /// Remove arquivos orfãos (que não existem mais no sistema de arquivos) do vector store e do estado.
    /// O parâmetro <paramref name="scopeRootPath"/> restringe a detecção de órfãos à fonte atual,
    /// evitando que arquivos de outras fontes (ex: Frontend) sejam removidos indevidamente.
    /// </summary>
    private async Task CleanupOrphanedFilesAsync(
        IEnumerable<string> currentFiles,
        Dictionary<string, string> currentState,
        Dictionary<string, List<Guid>> chunkIndex,
        string scopeRootPath,
        CancellationToken cancellationToken)
    {
        HashSet<string> currentFileSet = new(currentFiles, StringComparer.OrdinalIgnoreCase);
        string normalizedScopeRoot = Path.GetFullPath(scopeRootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        List<string> orphanedFiles = [];

        foreach (string storedFilePath in currentState.Keys)
        {
            // Only consider files that belong to the current source scope.
            // Files from other sources (different root paths) must not be touched.
            string normalizedStoredPath = Path.GetFullPath(storedFilePath);
            bool isInScope = normalizedStoredPath.StartsWith(
                normalizedScopeRoot + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);

            if (!isInScope)
            {
                continue;
            }

            if (!currentFileSet.Contains(storedFilePath))
            {
                orphanedFiles.Add(storedFilePath);
            }
        }

        if (orphanedFiles.Count == 0)
        {
            return;
        }

        _logger.LogInformation("Limpando {Count} arquivos orfaos do estado e vector store", orphanedFiles.Count);

        foreach (string orphanedFile in orphanedFiles)
        {
            try
            {
                if (chunkIndex.TryGetValue(orphanedFile, out List<Guid>? idsToDelete))
                {
                    foreach (Guid id in idsToDelete)
                    {
                        await _snippetCollection.DeleteAsync(id, options: null, cancellationToken).ConfigureAwait(false);
                    }

                    chunkIndex.Remove(orphanedFile);
                }

                currentState.Remove(orphanedFile);

                _logger.LogInformation("Arquivo orfao removido do estado e vector store: {FilePath}", orphanedFile);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Erro ao remover arquivo orfao: {FilePath}", orphanedFile);
            }
        }
    }

    private sealed record ChunkMetadata(
        ChunkingUnit ChunkingUnit,
        string FilePath,
        LayerEnum Layer,
        SourceLanguage Language);

    private sealed record FailedChunk(string FilePath, string SymbolName, string Error);

    private sealed record BatchProcessingResult(int IndexedCount, IReadOnlyList<FailedChunk> FailedItems);

    private static SourceLanguage ParseSourceLanguage(string languageStr)
    {
        return languageStr switch
        {
            "CSharp" or "C#" => SourceLanguage.CSharp,
            "TypeScript" or "TS" => SourceLanguage.TypeScript,
            "Tsx" or "TSX" => SourceLanguage.Tsx,
            "SqlServer" or "SQL" => SourceLanguage.SqlServer,
            _ => SourceLanguage.CSharp
        };
    }

    private static LayerEnum ParseSourceLayer(string layerStr)
    {
        return layerStr switch
        {
            "Planning" => LayerEnum.Planning,
            "Backend" => LayerEnum.Backend,
            "Frontend" => LayerEnum.Frontend,
            "Database" => LayerEnum.Database,
            "Testing" => LayerEnum.Testing,
            _ => LayerEnum.Backend
        };
    }
}
