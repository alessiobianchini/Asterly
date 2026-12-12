using Asterly.Api.Data;

namespace Asterly.Api.Agents;

/// <summary>
/// Metadata describing a supported LLM provider for API clients and UI forms.
/// </summary>
public sealed record LlmProviderDescriptor(
    LlmProviderKind Id,
    string DisplayName,
    string DefaultBaseUrl,
    bool RequiresApiKey,
    bool RequiresApiVersion,
    string? DefaultApiVersion,
    string ModelIdLabel,
    string DefaultModelPlaceholder,
    bool SupportsModelDiscovery);

/// <summary>
/// Authoritative catalog of supported LLM providers and their defaults.
/// </summary>
public static class LlmProviderCatalog
{
    public static IReadOnlyList<LlmProviderDescriptor> All { get; } =
    [
        new(
            LlmProviderKind.OpenAiCompatible,
            "OpenAI / Compatible",
            "https://api.openai.com/v1",
            RequiresApiKey: true,
            RequiresApiVersion: false,
            DefaultApiVersion: null,
            ModelIdLabel: "Model ID",
            DefaultModelPlaceholder: "gpt-4o-mini",
            SupportsModelDiscovery: true),
        new(
            LlmProviderKind.AzureOpenAI,
            "Azure OpenAI",
            "https://your-resource.openai.azure.com",
            RequiresApiKey: true,
            RequiresApiVersion: true,
            DefaultApiVersion: "2024-10-21",
            ModelIdLabel: "Deployment Name",
            DefaultModelPlaceholder: "gpt-4o",
            SupportsModelDiscovery: true),
        new(
            LlmProviderKind.Anthropic,
            "Anthropic (Claude)",
            "https://api.anthropic.com",
            RequiresApiKey: true,
            RequiresApiVersion: false,
            DefaultApiVersion: null,
            ModelIdLabel: "Model ID",
            DefaultModelPlaceholder: "claude-sonnet-4-20250514",
            SupportsModelDiscovery: true),
        new(
            LlmProviderKind.GoogleGemini,
            "Google Gemini",
            "https://generativelanguage.googleapis.com",
            RequiresApiKey: true,
            RequiresApiVersion: false,
            DefaultApiVersion: null,
            ModelIdLabel: "Model ID",
            DefaultModelPlaceholder: "gemini-2.5-flash",
            SupportsModelDiscovery: true),
        new(
            LlmProviderKind.Ollama,
            "Ollama (Native)",
            "http://localhost:11434",
            RequiresApiKey: false,
            RequiresApiVersion: false,
            DefaultApiVersion: null,
            ModelIdLabel: "Model Name",
            DefaultModelPlaceholder: "llama3.2",
            SupportsModelDiscovery: true)
    ];

    public static LlmProviderDescriptor GetDescriptor(LlmProviderKind kind) =>
        All.FirstOrDefault(p => p.Id == kind) ?? All[0];
}
