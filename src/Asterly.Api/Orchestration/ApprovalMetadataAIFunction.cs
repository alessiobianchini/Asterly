using System.Collections.ObjectModel;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Orchestration;

internal sealed class ApprovalMetadataAIFunction : DelegatingAIFunction
{
    public const string MetadataProperty = "mafbot.approval";

    private readonly IReadOnlyDictionary<string, object?> _additionalProperties;
    private readonly bool _suppressApproval;

    public ApprovalMetadataAIFunction(AIFunction innerFunction, ApprovalToolMetadata metadata, bool suppressApproval = false)
        : base(innerFunction)
    {
        _suppressApproval = suppressApproval;
        var properties = innerFunction.AdditionalProperties?.ToDictionary(
            pair => pair.Key,
            pair => pair.Value) ?? new Dictionary<string, object?>();
        properties[MetadataProperty] = metadata;
        _additionalProperties = new ReadOnlyDictionary<string, object?>(properties);
    }

    public override IReadOnlyDictionary<string, object?> AdditionalProperties => _additionalProperties;

    public override object? GetService(Type serviceType, object? serviceKey = null) =>
        _suppressApproval && serviceType == typeof(ApprovalRequiredAIFunction)
            ? null
            : base.GetService(serviceType, serviceKey);
}
