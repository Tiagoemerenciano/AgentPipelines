using AgentPipelines.CodeIndexer.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

// Definir o ambiente ANTES de criar o builder
// O CreateApplicationBuilder lerá ASPNETCORE_ENVIRONMENT para carregar appsettings.{env}.json
string environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
    ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
    ?? "Development";

Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", environment);

HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);

// O CreateApplicationBuilder já carrega automaticamente:
// - appsettings.json
// - appsettings.{ASPNETCORE_ENVIRONMENT}.json
// - variáveis de ambiente
// Não precisamos fazer override manualmente, pois ele já faz corretamente.

builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options =>
{
    options.TimestampFormat = "HH:mm:ss ";
    options.SingleLine = true;
});

builder.Services.AddCodeIndexer(builder.Configuration);

using IHost host = builder.Build();

IConfiguration configuration = host.Services.GetRequiredService<IConfiguration>();

// Debug: listar todas as configurações de CodeIndexer
var codeIndexerConfig = configuration.GetSection("CodeIndexer");
System.Console.WriteLine($"DEBUG - Environment variable ASPNETCORE_ENVIRONMENT: {Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")}");
System.Console.WriteLine($"DEBUG - CodeIndexer section values:");
foreach (var item in codeIndexerConfig.AsEnumerable())
{
    System.Console.WriteLine($"  {item.Key} = {item.Value}");
}

// Validar que as configurações obrigatórias estão presentes
CodeIndexerOptions codeIndexerOptions = configuration.GetSection(CodeIndexerOptions.SectionName)
    .Get<CodeIndexerOptions>()
    ?? throw new InvalidOperationException("Configuração obrigatória ausente: CodeIndexer");

if (string.IsNullOrWhiteSpace(codeIndexerOptions.CollectionName))
{
    throw new InvalidOperationException("Configuração obrigatória ausente: CodeIndexer:CollectionName");
}

if (codeIndexerOptions.ChannelCapacity <= 0)
{
    throw new InvalidOperationException("Configuração inválida: CodeIndexer:ChannelCapacity deve ser maior que 0");
}

if (codeIndexerOptions.WorkerCount <= 0)
{
    throw new InvalidOperationException("Configuração inválida: CodeIndexer:WorkerCount deve ser maior que 0");
}

ISourceCodeProcessor sourceCodeProcessor = host.Services.GetRequiredService<ISourceCodeProcessor>();
ILoggerFactory loggerFactory = host.Services.GetRequiredService<ILoggerFactory>();
ILogger logger = loggerFactory.CreateLogger("CodeIndexerCLI");

logger.LogInformation("Ambiente: {Environment}", environment);
logger.LogInformation("Coleção Qdrant: {CollectionName}", codeIndexerOptions.CollectionName);
logger.LogInformation("Workers: {WorkerCount}, Capacidade do canal: {ChannelCapacity}", 
    codeIndexerOptions.WorkerCount, codeIndexerOptions.ChannelCapacity);

bool forceFullScan = args.Length > 0 && args[0].Equals("--full-scan", StringComparison.OrdinalIgnoreCase);

logger.LogInformation("Iniciando indexação de múltiplas fontes configuradas");
int indexedCount = await sourceCodeProcessor.ProcessAndIngestAsync(forceFullScan);
logger.LogInformation("Indexação finalizada. Total persistido: {Count} chunks", indexedCount);
