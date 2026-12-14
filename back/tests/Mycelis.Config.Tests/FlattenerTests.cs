using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Mycelis.Extensions.Configuration;

namespace Mycelis.Config.Tests;

/// <summary>The provider's keys are exactly those the .NET JSON file provider gives for the same document.</summary>
public class FlattenerTests
{
    [TestCase("""{ "a": 1, "b": "text", "c": true, "d": false, "e": null }""")]
    [TestCase("""{ "n": { "deep": { "er": 1.50, "exp": 1e3, "neg": -7 } } }""")]
    [TestCase("""{ "list": [ 1, "two", { "three": 3 }, [ 4, 5 ] ] }""")]
    [TestCase("""{ "emptyObject": {}, "emptyArray": [], "nested": { "inner": {} } }""")]
    [TestCase("""{ "with space": "é ü 中", "Mixed": { "Case": "x" }, "colon:key": "y" }""")]
    [TestCase("""{}""")]
    public void Keys_match_the_json_file_provider(string json)
    {
        var expected = new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();
        using var document = JsonDocument.Parse(json);
        var actual = new ConfigurationBuilder().AddInMemoryCollection(JsonConfigurationFlattener.Flatten(document.RootElement)).Build();

        Assert.That(Sorted(actual), Is.EqualTo(Sorted(expected)));
    }

    [Test]
    public void Keys_differing_only_by_case_are_refused()
    {
        using var document = JsonDocument.Parse("""{ "Port": 1, "port": 2 }""");

        Assert.That(() => JsonConfigurationFlattener.Flatten(document.RootElement),
            Throws.TypeOf<FormatException>().With.Message.Contains("'port' appears twice"));
    }

    private static List<KeyValuePair<string, string?>> Sorted(IConfiguration configuration) =>
        [.. configuration.AsEnumerable().OrderBy(p => p.Key, StringComparer.Ordinal)];
}
