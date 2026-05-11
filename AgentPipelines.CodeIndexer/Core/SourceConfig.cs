namespace AgentPipelines.CodeIndexer.Core;

/// <summary>
/// Configuração de uma fonte de código a ser indexada.
/// Define o caminho, layer, e linguagem para um projeto ou diretório específico.
/// </summary>
public sealed record SourceConfig(
    string Name,
    string Path,
    string Layer,
    string Language)
{
    /// <summary>
    /// Valida se a configuração é válida.
    /// </summary>
    /// <returns>True se válida, false caso contrário.</returns>
    public bool IsValid()
    {
        return !string.IsNullOrWhiteSpace(Name)
            && !string.IsNullOrWhiteSpace(Path)
            && !string.IsNullOrWhiteSpace(Layer)
            && !string.IsNullOrWhiteSpace(Language)
            && System.IO.Directory.Exists(Path);
    }
}
