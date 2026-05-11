using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.SemanticKernel.Embeddings;

namespace AgentPipelines.CodeIndexer.Core;

public sealed partial class EmbeddingService(
    ITextEmbeddingGenerationService embeddingGenerationService,
    IOptions<GitHubModelsOptions> gitHubModelsOptions,
    ILogger<EmbeddingService> logger) : IEmbeddingService
{
    private readonly ITextEmbeddingGenerationService _embeddingGenerationService = embeddingGenerationService;
    private readonly int _requestTimeoutSeconds = gitHubModelsOptions.Value.RequestTimeoutSeconds > 0
        ? gitHubModelsOptions.Value.RequestTimeoutSeconds
        : 45;
    private readonly ILogger<EmbeddingService> _logger = logger;

    public async Task<ReadOnlyMemory<float>> GenerateAsync(string content, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return ReadOnlyMemory<float>.Empty;
        }

        using CancellationTokenSource timeoutCts = new(TimeSpan.FromSeconds(_requestTimeoutSeconds));
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            return await _embeddingGenerationService
                .GenerateEmbeddingAsync(content, cancellationToken: linkedCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            string message = $"Timeout ao gerar embedding unitario apos {_requestTimeoutSeconds}s. Operacao abortada (fail-fast).";
            _logger.LogError(ex, message);
            throw new TimeoutException(message, ex);
        }
        catch (Exception ex) when (IsDailyRateLimit(ex, out string resetInfo))
        {
            string message = string.Concat(
                "Rate limit diario de embeddings atingido. Execucao encerrada em fail-fast. ",
                resetInfo);

            _logger.LogError(ex, message);
            throw new InvalidOperationException(message, ex);
        }
    }

    public async Task<IReadOnlyList<ReadOnlyMemory<float>>> GenerateBatchAsync(
        IList<string> contents,
        CancellationToken cancellationToken = default)
    {
        if (contents.Count == 0)
        {
            return [];
        }

        IList<string> nonEmptyContents = contents
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .ToList();

        if (nonEmptyContents.Count == 0)
        {
            return new List<ReadOnlyMemory<float>>(contents.Count);
        }

        using CancellationTokenSource timeoutCts = new(TimeSpan.FromSeconds(_requestTimeoutSeconds));
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        IList<ReadOnlyMemory<float>> result;
        try
        {
            result = await _embeddingGenerationService
                .GenerateEmbeddingsAsync(nonEmptyContents, cancellationToken: linkedCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            string message = $"Timeout ao gerar embeddings em lote apos {_requestTimeoutSeconds}s. Operacao abortada (fail-fast).";
            _logger.LogError(ex, message);
            throw new TimeoutException(message, ex);
        }
        catch (Exception ex) when (IsDailyRateLimit(ex, out string resetInfo))
        {
            string message = string.Concat(
                "Rate limit diario de embeddings atingido. Execucao encerrada em fail-fast. ",
                resetInfo);

            _logger.LogError(ex, message);
            throw new InvalidOperationException(message, ex);
        }

        return (IReadOnlyList<ReadOnlyMemory<float>>)result;
    }

    private static bool IsDailyRateLimit(Exception ex, out string resetInfo)
    {
        string text = ex.ToString();

        bool isDailyLimit = text.Contains("RateLimitReached", StringComparison.OrdinalIgnoreCase)
            && text.Contains("per 86400s exceeded", StringComparison.OrdinalIgnoreCase);

        if (!isDailyLimit)
        {
            resetInfo = string.Empty;
            return false;
        }

        Match waitMatch = WaitSecondsRegex().Match(text);
        if (waitMatch.Success && int.TryParse(waitMatch.Groups[1].Value, out int waitSeconds) && waitSeconds > 0)
        {
            DateTimeOffset utcReset = DateTimeOffset.UtcNow.AddSeconds(waitSeconds);
            DateTimeOffset localReset = utcReset.ToLocalTime();
            resetInfo = $"Reset estimado em {waitSeconds}s (UTC: {utcReset:yyyy-MM-dd HH:mm:ss}, Local: {localReset:yyyy-MM-dd HH:mm:ss zzz}).";
            return true;
        }

        resetInfo = "Nao foi possivel extrair o tempo de reset do rate limit na resposta do provedor.";
        return true;
    }

    [GeneratedRegex(@"Please wait\s+(\d+)\s+seconds", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex WaitSecondsRegex();
}
