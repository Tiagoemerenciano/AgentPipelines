namespace AgentPipelines.Shared.Contracts;

public static class SupportedFileExtensions
{
    public const string CSharp = ".cs";
    public const string TypeScript = ".ts";
    public const string Tsx = ".tsx";
    public const string Sql = ".sql";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        CSharp,
        TypeScript,
        Tsx,
        Sql
    };
}
