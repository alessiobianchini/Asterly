using System.Text.RegularExpressions;
using System.Xml.Linq;
using Asterly.Api.Orchestration;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 1004: the Group Policy templates in <c>installer/policy</c> are the administrator's way to write
/// <c>HKLM\SOFTWARE\Policies\Asterly</c>, so they are pinned to the code that reads it. A template that names a value
/// the code rejects locks the whole source closed; one that writes a value of the wrong type is silently a
/// malformed policy. The tests derive the expected value names and types from <see cref="MachinePolicy"/> itself,
/// never from a hand-copied list, and check that no value the templates can write is one the code calls malformed.
/// </summary>
public sealed class AdmxTemplatesTests
{
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/GroupPolicy/2006/07/PolicyDefinitions";

    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Asterly.sln")))
        {
            dir = dir.Parent;
        }

        return Path.Combine([dir?.FullName ?? throw new FileNotFoundException("Asterly.sln was not found above the test binaries."), .. parts]);
    }

    private static XDocument Admx() => XDocument.Load(RepoFile("installer", "policy", "Asterly.admx"));

    private static XDocument Adml() => XDocument.Load(RepoFile("installer", "policy", "en-US", "Asterly.adml"));

    private sealed record Written(string ValueName, MachinePolicy.RegistryValue Value, string Policy);

    private static IEnumerable<XElement> Policies() => Admx().Root!.Element(Ns + "policies")!.Elements(Ns + "policy");

    private static MachinePolicy.RegistryValue Literal(XElement valueElement)
    {
        var decimalValue = valueElement.Element(Ns + "decimal");
        if (decimalValue is not null)
        {
            return new(MachinePolicy.RegistryValueType.DWord, int.Parse((string)decimalValue.Attribute("value")!));
        }

        var stringValue = valueElement.Element(Ns + "string");
        return stringValue is not null
            ? new(MachinePolicy.RegistryValueType.String, stringValue.Value)
            : throw new InvalidOperationException($"{valueElement} is neither decimal nor string.");
    }

    /// <summary>Every (value name, typed value) the templates can write, whichever way the administrator sets a policy.</summary>
    private static List<Written> WritableValues()
    {
        var written = new List<Written>();
        foreach (var policy in Policies())
        {
            var name = (string)policy.Attribute("name")!;
            if ((string?)policy.Attribute("valueName") is { } valueName)
            {
                foreach (var tag in new[] { "enabledValue", "disabledValue" })
                {
                    if (policy.Element(Ns + tag) is { } element)
                    {
                        written.Add(new(valueName, Literal(element), name));
                    }
                }
            }

            foreach (var element in policy.Element(Ns + "elements")?.Elements() ?? [])
            {
                var elementValueName = (string)element.Attribute("valueName")!;
                switch (element.Name.LocalName)
                {
                    case "enum":
                        foreach (var item in element.Elements(Ns + "item"))
                        {
                            written.Add(new(elementValueName, Literal(item.Element(Ns + "value")!), name));
                        }

                        break;
                    case "multiText":
                        // The administrator types the entries; the type is what the template decides.
                        written.Add(new(elementValueName, new(MachinePolicy.RegistryValueType.MultiString, new[] { "example" }), name));
                        written.Add(new(elementValueName, new(MachinePolicy.RegistryValueType.MultiString, Array.Empty<string>()), name));
                        break;
                    default:
                        throw new InvalidOperationException(
                            $"Policy {name} uses a <{element.Name.LocalName}> element; teach this test what it writes before using it.");
                }
            }
        }

        return written;
    }

    private static MachinePolicy.RegistryOutcome Apply(string name, MachinePolicy.RegistryValue value) =>
        MachinePolicy.ApplyRegistry(
            new Microsoft.Extensions.Configuration.ConfigurationManager(),
            new Dictionary<string, MachinePolicy.RegistryValue>(StringComparer.OrdinalIgnoreCase) { [name] = value });

    [Fact]
    public void TheTemplatesCoverExactlyTheValuesTheCodeAccepts()
    {
        var templateNames = WritableValues().Select(w => w.ValueName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var declaredNames = Policies()
            .SelectMany(p => new[] { (string?)p.Attribute("valueName") }
                .Concat(p.Element(Ns + "elements")?.Elements().Select(e => (string?)e.Attribute("valueName")) ?? []))
            .Where(n => n is not null)
            .Select(n => n!)
            .ToArray();

        Assert.Equal(
            MachinePolicy.AllowedKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase),
            declaredNames.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
        Assert.Equal(declaredNames.Length, declaredNames.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Subset(MachinePolicy.AllowedKeys.ToHashSet(StringComparer.OrdinalIgnoreCase), templateNames.ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void EveryPolicyIsMachineClassUnderTheAsterlyPolicyKey()
    {
        Assert.Equal(@"SOFTWARE\Policies\Asterly", MachinePolicy.RegistryKeyPath);
        foreach (var policy in Policies())
        {
            var name = (string)policy.Attribute("name")!;
            Assert.True("Machine" == (string?)policy.Attribute("class"), $"{name} is not machine class.");
            Assert.True(MachinePolicy.RegistryKeyPath == (string?)policy.Attribute("key"), $"{name} does not write to {MachinePolicy.RegistryKeyPath}.");
        }
    }

    [Fact]
    public void TheTypesTheTemplatesWriteAreTheTypesTheCodeAccepts()
    {
        // The accepted type of each key is discovered from the code: the kinds for which some plausible value is not malformed.
        var probes = new[]
        {
            new MachinePolicy.RegistryValue(MachinePolicy.RegistryValueType.DWord, 0),
            new MachinePolicy.RegistryValue(MachinePolicy.RegistryValueType.DWord, 1),
            new MachinePolicy.RegistryValue(MachinePolicy.RegistryValueType.String, "Always"),
            new MachinePolicy.RegistryValue(MachinePolicy.RegistryValueType.MultiString, new[] { "example" }),
        };

        foreach (var key in MachinePolicy.AllowedKeys)
        {
            var accepted = probes
                .Where(probe => Apply(key, probe).Result == MachinePolicy.RegistryStatus.Applied)
                .Select(probe => probe.Kind)
                .Distinct()
                .ToArray();
            Assert.True(accepted.Length == 1, $"{key} should accept exactly one registry type, accepted: {string.Join(", ", accepted)}.");

            foreach (var written in WritableValues().Where(w => string.Equals(w.ValueName, key, StringComparison.OrdinalIgnoreCase)))
            {
                Assert.True(accepted[0] == written.Value.Kind, $"{written.Policy} writes {key} as {written.Value.Kind}, the code accepts {accepted[0]}.");
            }
        }
    }

    [Fact]
    public void NoValueTheTemplatesCanWriteIsOneTheCodeCallsMalformed()
    {
        var all = WritableValues();
        Assert.NotEmpty(all);
        foreach (var written in all)
        {
            var outcome = Apply(written.ValueName, written.Value);
            Assert.True(
                outcome.Result == MachinePolicy.RegistryStatus.Applied,
                $"{written.Policy} can write {written.ValueName} = {written.Value.Kind}:{written.Value.Value}, which the code reports as {outcome.Result}.");
        }
    }

    [Fact]
    public void PoliciesThatCannotBeSetToEveryValueNeverWriteTheOneTheCodeRefuses()
    {
        // The three that hold only in one direction: "Disabled" must delete the value, never write the other number.
        foreach (var key in new[] { "Access:AllowRemote", "Audit:EventLog:Enabled" })
        {
            var policy = Policies().Single(p => string.Equals((string?)p.Attribute("valueName"), key, StringComparison.OrdinalIgnoreCase));
            Assert.Null(policy.Element(Ns + "disabledValue"));
            Assert.NotNull(policy.Element(Ns + "enabledValue"));
        }

        var remote = Policies().Single(p => (string?)p.Attribute("valueName") == "Access:AllowRemote");
        Assert.Equal(0, (int)remote.Element(Ns + "enabledValue")!.Element(Ns + "decimal")!.Attribute("value")!);
        var audit = Policies().Single(p => (string?)p.Attribute("valueName") == "Audit:EventLog:Enabled");
        Assert.Equal(1, (int)audit.Element(Ns + "enabledValue")!.Element(Ns + "decimal")!.Attribute("value")!);
    }

    [Fact]
    public void EveryStringAndPresentationReferenceResolves()
    {
        var admx = Admx();
        var adml = Adml();
        var strings = adml.Descendants(Ns + "string").ToDictionary(s => (string)s.Attribute("id")!, s => s.Value);
        var presentations = adml.Descendants(Ns + "presentation").ToDictionary(p => (string)p.Attribute("id")!);
        Assert.Equal(strings.Count, adml.Descendants(Ns + "string").Count());

        var reference = new Regex(@"\$\((?<kind>string|presentation)\.(?<id>[^)]+)\)");
        var attributes = admx.Descendants().SelectMany(e => e.Attributes()).Where(a => reference.IsMatch(a.Value)).ToArray();
        Assert.NotEmpty(attributes);
        foreach (var attribute in attributes)
        {
            var match = reference.Match(attribute.Value);
            var id = match.Groups["id"].Value;
            if (match.Groups["kind"].Value == "string")
            {
                Assert.True(strings.TryGetValue(id, out var text) && !string.IsNullOrWhiteSpace(text), $"$(string.{id}) does not resolve to text in the ADML.");
            }
            else
            {
                Assert.True(presentations.ContainsKey(id), $"$(presentation.{id}) does not resolve in the ADML.");
            }
        }

        // Every string the ADML defines is used, so a stale string cannot hide a renamed policy.
        var used = attributes.Select(a => reference.Match(a.Value).Groups["id"].Value).ToHashSet();
        foreach (var id in strings.Keys.Where(id => !used.Contains(id)))
        {
            Assert.Fail($"The ADML string '{id}' is not referenced by the ADMX.");
        }
    }

    [Fact]
    public void EveryElementHasAMatchingControlInItsPresentation()
    {
        var adml = Adml();
        var presentations = adml.Descendants(Ns + "presentation").ToDictionary(p => (string)p.Attribute("id")!);
        foreach (var policy in Policies())
        {
            var elements = policy.Element(Ns + "elements")?.Elements().ToArray() ?? [];
            var presentationRef = (string?)policy.Attribute("presentation");
            if (elements.Length == 0)
            {
                Assert.Null(presentationRef);
                continue;
            }

            var id = Regex.Match(presentationRef!, @"\$\(presentation\.(?<id>[^)]+)\)").Groups["id"].Value;
            var controls = presentations[id].Elements().Select(e => (string?)e.Attribute("refId")).Where(r => r is not null).ToHashSet();
            foreach (var element in elements)
            {
                Assert.True(controls.Contains((string)element.Attribute("id")!), $"{policy.Attribute("name")} element {element.Attribute("id")} has no control in presentation {id}.");
            }
        }
    }

    [Fact]
    public void EveryHelpTextSaysWhatHappensWhenThePolicyIsNotConfigured()
    {
        var strings = Adml().Descendants(Ns + "string").ToDictionary(s => (string)s.Attribute("id")!, s => s.Value);
        foreach (var policy in Policies())
        {
            var explain = Regex.Match((string)policy.Attribute("explainText")!, @"\$\(string\.(?<id>[^)]+)\)").Groups["id"].Value;
            Assert.Contains("Not configured", strings[explain]);
        }
    }

    [Fact]
    public void EveryPolicyHasASupportedOnDefinitionAndACategory()
    {
        var admx = Admx();
        var categories = admx.Descendants(Ns + "category").Select(c => (string)c.Attribute("name")!).ToHashSet();
        var supported = admx.Descendants(Ns + "definition").Select(c => (string)c.Attribute("name")!).ToHashSet();
        foreach (var policy in Policies())
        {
            Assert.Contains((string)policy.Element(Ns + "parentCategory")!.Attribute("ref")!, categories);
            Assert.Contains((string)policy.Element(Ns + "supportedOn")!.Attribute("ref")!, supported);
        }
    }
}
