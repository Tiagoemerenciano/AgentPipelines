using System.Collections.Concurrent;
using System.Threading.Channels;
using AgentPipelines.CodeIndexer.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.VectorData;

namespace AgentPipelines.CodeIndexer.Core;

public sealed class IndexingPipeline(
    IContentProcessor contentProcessor,
    IEmbeddingService embeddingService,
    IVectorStoreRecordCollection<Guid, CodeSnippet> snippetCollection,
    IOptions<CodeIndexerOptions> options,
    ILogger<IndexingPipeline> logger)
{
    private readonly IContentProcessor _contentProcessor = contentProcessor;
    private readonly IEmbeddingService _embeddingService = embeddingService;
    private readonly IVectorStoreRecordCollection<Guid, CodeSnippet> _snippetCollection = snippetCollection;
    private readonly CodeIndexerOptions _options = options.Value;
    private readonly ILogger<IndexingPipeline> _logger = logger;

    public async Task<int> IndexRepositoryAsync(string rootPath, CancellationToken cancellationToken = default)
    {
        await _snippetCollection.CreateCollectionIfNotExistsAsync(cancellationToken).ConfigureAwait(false);

        BoundedChannelOptions channelOptions = new(_options.ChannelCapacity)
        {
            SingleWriter = true,
            SingleReader = false,
            FullMode = BoundedChannelFullMode.Wait
        };

        Channel<CodeChunk> channel = Channel.CreateBounded<CodeChunk>(channelOptions);
        ConcurrentQueue<Exception> failures = new();
        int indexedCount = 0;

        Task producer = ProduceChunksAsync(channel.Writer, rootPath, cancellationToken);

        List<Task> workers = Enumerable
            .Range(0, _options.WorkerCount)
            .Select(index => ConsumeChunksAsync(index, channel.Reader, failures, () => Interlocked.Increment(ref indexedCount), cancellationToken))
            .ToList();

        await producer.ConfigureAwait(false);
        await Task.WhenAll(workers).ConfigureAwait(false);

        if (failures.TryDequeue(out Exception? failure))
        {
            throw new AggregateException("Erros durante a indexacao", failures.Prepend(failure));
        }

        _logger.LogInformation("Indexacao concluida. Total de chunks persistidos: {Count}", indexedCount);
        return indexedCount;
    }

    private async Task ProduceChunksAsync(ChannelWriter<CodeChunk> writer, string rootPath, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (CodeChunk chunk in _contentProcessor.ProcessAsync(rootPath, cancellationToken))
            {
                await writer.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            writer.TryComplete();
        }
    }

    private async Task ConsumeChunksAsync(
        int workerId,
        ChannelReader<CodeChunk> reader,
        ConcurrentQueue<Exception> failures,
        Action onIndexed,
        CancellationToken cancellationToken)
    {
        try
        {
            while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (reader.TryRead(out CodeChunk? chunk))
                {
                    ReadOnlyMemory<float> embedding = await _embeddingService.GenerateAsync(chunk.Content, cancellationToken).ConfigureAwait(false);
                    CodeSnippet snippet = new()
                    {
                        Id = Guid.NewGuid(),
                        FilePath = chunk.FilePath,
                        Layer = chunk.Layer.ToString(),
                        Language = chunk.Language.ToString(),
                        SymbolName = chunk.SymbolName,
                        NamespaceName = chunk.NamespaceName,
                        Content = chunk.Content,
                        Embedding = embedding
                    };

                    await _snippetCollection.UpsertAsync(snippet, options: null, cancellationToken).ConfigureAwait(false);
                    onIndexed();
                }
            }

            _logger.LogDebug("Worker {WorkerId} finalizado.", workerId);
        }
        catch (Exception ex)
        {
            failures.Enqueue(ex);
            _logger.LogError(ex, "Falha no worker {WorkerId}.", workerId);
        }
    }
}
