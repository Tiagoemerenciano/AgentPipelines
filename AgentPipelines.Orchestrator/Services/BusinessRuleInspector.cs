using System.Text;
using AgentPipelines.Shared.Contracts;
using AgentPipelines.Tools.Search;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.Connectors.OpenAI;

namespace AgentPipelines.Orchestrator.Services;

public sealed class BusinessRuleInspector(Kernel kernel, CodeSearchTool codeSearchTool)
{
    private readonly Kernel _kernel = kernel;
    private readonly CodeSearchTool _codeSearchTool = codeSearchTool;
    private const int MaxQueryLength = 600;
    private const int MaxPlanningHits = 4;
    private const int MaxTechnicalHits = 8;
    private const int MaxPlanningChunkChars = 900;
    private const int MaxTechnicalChunkChars = 700;
    private const int MaxPlanningEvidenceChars = 6_000;
    private const int MaxTechnicalEvidenceChars = 10_000;
    private static readonly LayerEnum[] TechnicalLayers =
    [
        LayerEnum.Backend,
        LayerEnum.Frontend,
        LayerEnum.Database,
        LayerEnum.Testing
    ];

    public async Task<AnalysisResponse> InspectAsync(AnalysisRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Query))
        {
            throw new ArgumentException("Query must not be empty.", nameof(request));
        }

        string normalizedQuery = request.Query.Trim();
        if (normalizedQuery.Length > MaxQueryLength)
        {
            normalizedQuery = normalizedQuery[..MaxQueryLength];
        }

        int requestedTop = Math.Clamp(request.Top, 1, 5);
        int technicalTopPerLayer = Math.Min(requestedTop, 3);
        bool analyzePlanningConsistency = request.AnalyzePlanningConsistency;

        RegisterCodeSearchToolPlugin();

        List<CodeSearchHit> planningHits = [];
        if (analyzePlanningConsistency)
        {
            planningHits =
            [
                .. await _codeSearchTool.SearchDetailedAsync(
                    normalizedQuery,
                    LayerEnum.Planning,
                    request.Language,
                    requestedTop,
                    cancellationToken).ConfigureAwait(false)
            ];
        }

        List<CodeSearchHit> technicalHits = [];
        foreach (LayerEnum layer in TechnicalLayers)
        {
            IReadOnlyList<CodeSearchHit> layerHits = await _codeSearchTool
                .SearchDetailedAsync(normalizedQuery, layer, request.Language, technicalTopPerLayer, cancellationToken)
                .ConfigureAwait(false);

            technicalHits.AddRange(layerHits);
        }

        IReadOnlyList<CodeSearchHit> selectedPlanningHits =
        [
            .. planningHits
                .OrderByDescending(hit => hit.Relevance)
                .Take(MaxPlanningHits)
        ];

        IReadOnlyList<CodeSearchHit> selectedTechnicalHits =
        [
            .. technicalHits
                .OrderByDescending(hit => hit.Relevance)
                .GroupBy(hit => new { hit.FilePath, hit.Layer, hit.Content })
                .Select(group => group.First())
                .Take(MaxTechnicalHits)
        ];

        string answer = await BuildFunctionalAnswerAsync(
            normalizedQuery,
            analyzePlanningConsistency,
            selectedPlanningHits,
            selectedTechnicalHits,
            cancellationToken).ConfigureAwait(false);

        bool hasConflict = analyzePlanningConsistency
            && answer.Contains("CONFLICT: YES", StringComparison.OrdinalIgnoreCase);
        string normalizedAnswer = NormalizeAnswer(answer);

        IReadOnlyList<SourceReference> sources =
        [
            .. selectedPlanningHits
                .Concat(selectedTechnicalHits)
                .GroupBy(hit => new { hit.FilePath, hit.Layer })
                .Select(group => new SourceReference(
                    group.Key.FilePath,
                    group.Key.Layer,
                    group.Max(item => item.Relevance)))
                .OrderByDescending(source => source.Relevance)
        ];

        return new AnalysisResponse(normalizedAnswer, hasConflict, sources);
    }

    private async Task<string> BuildFunctionalAnswerAsync(
        string query,
        bool analyzePlanningConsistency,
        IReadOnlyList<CodeSearchHit> planningHits,
        IReadOnlyList<CodeSearchHit> technicalHits,
        CancellationToken cancellationToken)
    {
        string planningEvidence = FormatEvidence(planningHits, MaxPlanningChunkChars, MaxPlanningEvidenceChars);
        string technicalEvidence = FormatEvidence(technicalHits, MaxTechnicalChunkChars, MaxTechnicalEvidenceChars);

        string prompt = analyzePlanningConsistency
            ?
            "You are a business-rule inspector for Product Owners.\n" +
            "Use planning evidence as the source of intended behavior, then validate implementation evidence across technical layers.\n" +
            "If implementation diverges from planning intent, mark a conflict.\n\n" +
            "Question:\n{{$query}}\n\n" +
            "Planning evidence:\n{{$planning}}\n\n" +
            "Technical evidence:\n{{$technical}}\n\n" +
            "Respond in Portuguese (pt-BR) using exactly this format:\n" +
            "CONFLICT: YES|NO\n" +
            "ANSWER: <functional explanation for the PO with evidence-based reasoning>"
            :
            "You are a business-rule inspector for Product Owners.\n" +
            "Answer using only technical evidence from the indexed codebase.\n" +
            "Do not infer inconsistencies against planning because planning validation was not requested.\n\n" +
            "Question:\n{{$query}}\n\n" +
            "Technical evidence:\n{{$technical}}\n\n" +
            "Respond in Portuguese (pt-BR) using exactly this format:\n" +
            "CONFLICT: NO\n" +
            "ANSWER: <functional explanation for the PO with evidence-based reasoning>";

        OpenAIPromptExecutionSettings settings = new()
        {
            Temperature = 0,
            MaxTokens = 700
        };

        KernelArguments arguments = new(settings)
        {
            ["query"] = query,
            ["planning"] = planningEvidence,
            ["technical"] = technicalEvidence
        };

        FunctionResult result = await _kernel
            .InvokePromptAsync(prompt, arguments)
            .ConfigureAwait(false);

        return result.GetValue<string>() ?? string.Empty;
    }

    private void RegisterCodeSearchToolPlugin()
    {
        const string pluginName = "CodeSearchTool";
        bool alreadyRegistered = _kernel.Plugins.Any(plugin =>
            string.Equals(plugin.Name, pluginName, StringComparison.Ordinal));

        if (!alreadyRegistered)
        {
            _kernel.Plugins.AddFromObject(_codeSearchTool, pluginName);
        }
    }

    private static string FormatEvidence(
        IReadOnlyList<CodeSearchHit> hits,
        int maxChunkChars,
        int maxTotalChars)
    {
        if (hits.Count == 0)
        {
            return "No evidence found.";
        }

        StringBuilder builder = new();
        int totalChars = 0;

        foreach (CodeSearchHit hit in hits)
        {
            string safeContent = Truncate(hit.Content, maxChunkChars);
            StringBuilder block = new();
            block.AppendLine("--- START CHUNK ---");
            block.Append("FilePath: ").AppendLine(hit.FilePath);
            block.Append("Layer: ").AppendLine(hit.Layer.ToString());
            block.Append("Relevance: ").AppendLine(hit.Relevance.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture));
            block.AppendLine("Content:");
            block.AppendLine(safeContent);
            block.AppendLine("--- END CHUNK ---");
            block.AppendLine();

            if ((totalChars + block.Length) > maxTotalChars)
            {
                builder.AppendLine("[EVIDENCE TRUNCATED: prompt budget reached]");
                break;
            }

            builder.Append(block);
            totalChars += block.Length;
        }

        return builder.ToString().TrimEnd();
    }

    private static string Truncate(string value, int maxChars)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxChars)
        {
            return value;
        }

        return string.Concat(value.AsSpan(0, maxChars), "\n[TRUNCATED]");
    }

    private static string NormalizeAnswer(string rawAnswer)
    {
        if (string.IsNullOrWhiteSpace(rawAnswer))
        {
            return "Nao foi possivel gerar uma analise com as evidencias disponiveis.";
        }

        const string answerPrefix = "ANSWER:";
        int answerIndex = rawAnswer.IndexOf(answerPrefix, StringComparison.OrdinalIgnoreCase);
        if (answerIndex < 0)
        {
            return rawAnswer.Trim();
        }

        return rawAnswer[(answerIndex + answerPrefix.Length)..].Trim();
    }
}