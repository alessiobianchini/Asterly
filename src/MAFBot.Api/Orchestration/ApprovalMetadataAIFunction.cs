using System.Collections.ObjectModel;
using Microsoft.Extensions.AI;

namespace MAFBot.Api.Orchestration;

internal sealed class ApprovalMetadataAIFunction : DelegatingAIFunction
{
    public const string MetadataProperty = "mafbot.approval";

    private readonly IReadOnlyDictionary<string, object?> _additionalProperties;

    public ApprovalMetadataAIFunction(AIFunction innerFunction, ApprovalToolMetadata metadata)
        : base(innerFunction)
    {
        var properties = innerFunction.AdditionalProperties?.ToDictionary(
            pair => pair.Key,
            pair => pair.Value) ?? new Dictionary<string, object?>();
        properties[MetadataProperty] = metadata;
        _additionalProperties = new ReadOnlyDictionary<string, object?>(properties);
    }

    public override IReadOnlyDictionary<string, object?> AdditionalProperties => _additionalProperties;
}
