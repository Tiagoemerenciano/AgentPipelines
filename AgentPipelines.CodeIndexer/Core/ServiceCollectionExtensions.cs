using System.ClientModel;
using AgentPipelines.CodeIndexer.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.VectorData;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.Connectors.Qdrant;
using Microsoft.SemanticKernel.Embeddings;
using OpenAI;
using Polly;
using Polly.Retry;

namespace AgentPipelines.CodeIndexer.Core;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddCodeIndexer(this IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<GitHubModelsOptions>()
            .Bind(configuration.GetSection(GitHubModelsOptions.SectionName));

        services
            .AddOptions<CodeIndexerOptions>()
            .Bind(configuration.GetSection(CodeIndexerOptions.SectionName))
            .Validate(opts => !string.IsNullOrWhiteSpace(opts.CollectionName), "CodeIndexer:CollectionName é obrigatório")
            .Validate(opts => opts.ChannelCapacity > 0, "CodeIndexer:ChannelCapacity deve ser maior que 0")
            .Validate(opts => opts.WorkerCount > 0, "CodeIndexer:WorkerCount deve ser maior que 0");

        services
            .AddOptions<IndexingOptions>()
            .Bind(configuration.GetSection(IndexingOptions.SectionName));

        GitHubModelsOptions gitHubModelsOptions = configuration
            .GetSection(GitHubModelsOptions.SectionName)
            .Get<GitHubModelsOptions>()
            ?? throw new InvalidOperationException("Configuracao obrigatoria ausente: GitHubModels");

        if (string.IsNullOrWhiteSpace(gitHubModelsOptions.ApiKey))
        {
            throw new InvalidOperationException("Configuracao obrigatoria ausente: GitHubModels:ApiKey");
        }

        if (string.IsNullOrWhiteSpace(gitHubModelsOptions.EmbeddingModelId))
        {
            throw new InvalidOperationException("Configuracao obrigatoria ausente: GitHubModels:EmbeddingModelId");
        }

        Uri gitHubModelsEndpoint = new(gitHubModelsOptions.Endpoint);
        OpenAIClientOptions openAIClientOptions = new()
        {
            Endpoint = gitHubModelsEndpoint,
            OrganizationId = gitHubModelsOptions.OrganizationId
        };
        OpenAIClient openAIClient = new(new ApiKeyCredential(gitHubModelsOptions.ApiKey), openAIClientOptions);

        services.AddOpenAITextEmbeddingGeneration(
            gitHubModelsOptions.EmbeddingModelId,
            openAIClient,
            serviceId: null,
            dimensions: gitHubModelsOptions.Dimensions);

        string qdrantEndpoint = configuration["Qdrant:Endpoint"]
            ?? throw new InvalidOperationException("Configuracao obrigatoria ausente: Qdrant:Endpoint");

        string? qdrantApiKey = configuration["Qdrant:ApiKey"];
        Uri endpointUri = new(qdrantEndpoint);
        bool useHttps = string.Equals(endpointUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        int qdrantGrpcPort = configuration.GetValue<int?>("Qdrant:GrpcPort")
            ?? (endpointUri.Port == 6333 ? 6334 : endpointUri.Port);

        services.AddQdrantVectorStore(endpointUri.Host, qdrantGrpcPort, useHttps, qdrantApiKey, options: null, serviceId: null);

        services.AddSingleton<ICodeChunker, CSharpChunker>();
        services.AddSingleton<ICodeChunker, ReactChunker>();
        services.AddSingleton<ICodeChunker, SqlChunker>();
        services.AddSingleton<IContentProcessor, MultiLanguageContentProcessor>();
        services.AddSingleton<IEmbeddingService, EmbeddingService>();

        // Register Polly retry policy for embedding generation with exponential backoff
        IAsyncPolicy<IReadOnlyList<ReadOnlyMemory<float>>> embeddingRetryPolicy = Policy
            .Handle<HttpRequestException>(ex => ex.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            .OrResult<IReadOnlyList<ReadOnlyMemory<float>>>(r => r.Count == 0)
            .WaitAndRetryAsync(
                retryCount: 3,
                sleepDurationProvider: retryAttempt =>
                {
                    // Exponential backoff: 2s, 4s, 8s
                    return TimeSpan.FromSeconds(Math.Pow(2, retryAttempt));
                },
                onRetry: (outcome, timespan, retryCount, context) =>
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"Retry {retryCount} after {timespan.TotalSeconds}s due to: {outcome.Exception?.Message ?? outcome.Result?.Count.ToString()}");
                });

        services.AddSingleton(embeddingRetryPolicy);

        // Register file state repository for Delta Indexing
        services.AddSingleton<IFileStateRepository>(static serviceProvider =>
        {
            string stateDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "AgentPipelines",
                "CodeIndexer"
            );

            string stateFilePath = Path.Combine(stateDirectory, "indexing-state.json");
            ILogger<FileStateRepository> logger = serviceProvider.GetRequiredService<ILogger<FileStateRepository>>();

            return new FileStateRepository(stateFilePath, logger);
        });

        services.AddSingleton(static serviceProvider =>
        {
            IVectorStore vectorStore = serviceProvider.GetRequiredService<IVectorStore>();
            string collectionName = serviceProvider.GetRequiredService<IOptions<CodeIndexerOptions>>().Value.CollectionName;
            return vectorStore.GetCollection<Guid, CodeSnippet>(collectionName);
        });

        services.AddSingleton<ISourceCodeProcessor, SourceCodeProcessor>();
        services.AddSingleton<IndexingPipeline>();

        return services;
    }
}
