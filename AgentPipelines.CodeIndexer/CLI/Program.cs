using AgentPipelines.CodeIndexer.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options =>
{
    options.TimestampFormat = "HH:mm:ss ";
    options.SingleLine = true;
});

builder.Services.AddCodeIndexer(builder.Configuration);

using IHost host = builder.Build();

IConfiguration configuration = host.Services.GetRequiredService<IConfiguration>();
ISourceCodeProcessor sourceCodeProcessor = host.Services.GetRequiredService<ISourceCodeProcessor>();
ILoggerFactory loggerFactory = host.Services.GetRequiredService<ILoggerFactory>();
ILogger logger = loggerFactory.CreateLogger("CodeIndexerCLI");

bool forceFullScan = args.Length > 0 && args[0].Equals("--full-scan", StringComparison.OrdinalIgnoreCase);

logger.LogInformation("Iniciando indexação de múltiplas fontes configuradas");
int indexedCount = await sourceCodeProcessor.ProcessAndIngestAsync(forceFullScan);
logger.LogInformation("Indexação finalizada. Total persistido: {Count} chunks", indexedCount);
