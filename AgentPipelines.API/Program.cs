using System.ClientModel;
using AgentPipelines.CodeIndexer.Core;
using AgentPipelines.CodeIndexer.Models;
using AgentPipelines.Orchestrator.Services;
using AgentPipelines.Shared.Contracts;
using AgentPipelines.Tools.Search;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.VectorData;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.OpenAI;
using OpenAI;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

string[] appSettingsCandidates =
[
    Path.Combine(builder.Environment.ContentRootPath, "appsettings.json"),
    Path.Combine(builder.Environment.ContentRootPath, "..", "appsettings.json"),
    Path.Combine(AppContext.BaseDirectory, "appsettings.json"),
    Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "appsettings.json")
];

string? appSettingsPath = appSettingsCandidates
    .Select(Path.GetFullPath)
    .FirstOrDefault(File.Exists);

if (appSettingsPath is null)
{
    throw new FileNotFoundException(
        $"No appsettings.json file was found. Checked: {string.Join("; ", appSettingsCandidates.Select(Path.GetFullPath))}");
}

builder.Configuration.AddJsonFile(appSettingsPath, optional: false, reloadOnChange: true);

builder.Services
    .AddOptions<GitHubModelsOptions>()
    .Bind(builder.Configuration.GetSection(GitHubModelsOptions.SectionName))
    .Validate(opts => !string.IsNullOrWhiteSpace(opts.ApiKey), "GitHubModels:ApiKey is required")
    .Validate(opts => !string.IsNullOrWhiteSpace(opts.EmbeddingModelId), "GitHubModels:EmbeddingModelId is required")
    .ValidateOnStart();

GitHubModelsOptions gitHubModelsOptions = builder.Configuration
    .GetSection(GitHubModelsOptions.SectionName)
    .Get<GitHubModelsOptions>()
    ?? throw new InvalidOperationException("Configuration section GitHubModels is required.");

Uri githubEndpoint = new(gitHubModelsOptions.Endpoint);
OpenAIClientOptions clientOptions = new()
{
    Endpoint = githubEndpoint,
    OrganizationId = gitHubModelsOptions.OrganizationId
};

OpenAIClient openAiClient = new(new ApiKeyCredential(gitHubModelsOptions.ApiKey), clientOptions);

builder.Services.AddOpenAITextEmbeddingGeneration(
    gitHubModelsOptions.EmbeddingModelId,
    openAiClient,
    serviceId: null,
    dimensions: gitHubModelsOptions.Dimensions);

string chatModelId = builder.Configuration["GitHubModels:ChatModelId"] ?? "gpt-4.1";
builder.Services.AddOpenAIChatCompletion(chatModelId, openAiClient);

string qdrantEndpoint = builder.Configuration["Qdrant:Endpoint"]
    ?? throw new InvalidOperationException("Configuration Qdrant:Endpoint is required.");

string? qdrantApiKey = builder.Configuration["Qdrant:ApiKey"];
Uri qdrantUri = new(qdrantEndpoint);
bool qdrantUseHttps = string.Equals(qdrantUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
int qdrantGrpcPort = builder.Configuration.GetValue<int?>("Qdrant:GrpcPort")
    ?? (qdrantUri.Port == 6333 ? 6334 : qdrantUri.Port);

builder.Services.AddQdrantVectorStore(qdrantUri.Host, qdrantGrpcPort, qdrantUseHttps, qdrantApiKey, options: null, serviceId: null);

builder.Services.AddSingleton(static serviceProvider =>
{
    IVectorStore vectorStore = serviceProvider.GetRequiredService<IVectorStore>();
    IConfiguration configuration = serviceProvider.GetRequiredService<IConfiguration>();

    string collectionName = configuration["CodeIndexer:CollectionName"]
        ?? throw new InvalidOperationException("Configuration CodeIndexer:CollectionName is required.");

    return vectorStore.GetCollection<Guid, CodeSnippet>(collectionName);
});

builder.Services.AddSingleton<CodeSearchTool>();

builder.Services.AddSingleton(static serviceProvider =>
{
    IChatCompletionService chatCompletion = serviceProvider.GetRequiredService<IChatCompletionService>();
    IKernelBuilder kernelBuilder = Kernel.CreateBuilder();
    kernelBuilder.Services.AddSingleton(chatCompletion);

    Kernel kernel = kernelBuilder.Build();
    kernel.Plugins.AddFromObject(serviceProvider.GetRequiredService<CodeSearchTool>(), "CodeSearchTool");
    return kernel;
});

builder.Services.AddSingleton<BusinessRuleInspector>();

builder.Services.AddEndpointsApiExplorer();

WebApplication app = builder.Build();

app.MapPost("/api/inspect-rule", async (
    AnalysisRequest request,
    BusinessRuleInspector inspector,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(request.Query))
    {
        return Results.BadRequest(new { error = "Query is required." });
    }

    AnalysisResponse response = await inspector
        .InspectAsync(request, cancellationToken)
        .ConfigureAwait(false);

    return Results.Ok(response);
});

app.Run();