using System.Text;
using Mycelis.Mesh;

namespace Mycelis.Config.Tests;

public class DocumentTests
{
    private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    [Test]
    public void A_document_splits_into_one_compact_item_per_property_in_order()
    {
        var items = ConfigDocument.Split("""
            {
              "name": "shop",
              "db": { "host": "h",   "ports": [1, 2] },
              "debug": false
            }
            """);

        Assert.That(items.Select(i => (i.Key, i.Indexes.Single(), Text(i.Value))), Is.EqualTo(new[]
        {
            ("name", 0L, "\"shop\""),
            ("db", 1L, """{"host":"h","ports":[1,2]}"""),
            ("debug", 2L, "false"),
        }));
    }

    [TestCase("[1, 2]", "not Array")]
    [TestCase("""{ "a": 1, "a": 2 }""", "'a' is given twice")]
    [TestCase("""{ "a": { "b": 1, "b": 2 } }""", "'a.b' is given twice")]
    [TestCase("""{ "a": [ "{{ x" ] }""", "'a[0]': '{{' without '}}'")]
    [TestCase("""{ "a": 1, }""", "Not valid JSON")]
    [TestCase("""{ "a": 1 } // note""", "Not valid JSON")]
    public void Invalid_documents_are_refused(string json, string message)
    {
        Assert.That(() => ConfigDocument.Split(json), Throws.InstanceOf<FormatException>().With.Message.Contains(message));
    }

    [Test]
    public void A_document_is_rebuilt_in_order_without_markers()
    {
        List<DataEntry> entries =
        [
            new("late", 9, new DataItem("late", [], "1"u8.ToArray())),
            new("b", 2, new DataItem("b", [1], """{"x":[1,2]}"""u8.ToArray())),
            new("gone", 5, null),
            new("earlier", 4, new DataItem("earlier", [], "\"e\""u8.ToArray())),
            new("a", 7, new DataItem("a", [0], "true"u8.ToArray())),
        ];

        var json = ConfigDocument.Join(entries);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(json.ReplaceLineEndings("\n"), Is.EqualTo("""
                {
                  "a": true,
                  "b": {
                    "x": [
                      1,
                      2
                    ]
                  },
                  "earlier": "e",
                  "late": 1
                }

                """));
            Assert.That(ConfigDocument.Split(json).Select(i => i.Key), Is.EqualTo(new[] { "a", "b", "earlier", "late" }), "exported documents import back");
        }
    }

    [TestCase("8080", "8080")]
    [TestCase("true", "true")]
    [TestCase("hello world", "\"hello world\"")]
    [TestCase("\"quoted\"", "\"quoted\"")]
    [TestCase("""{ "a" : [ 1 ] }""", """{"a":[1]}""")]
    [TestCase("{{ db.host }}", "\"{{ db.host }}\"")]
    public void Typed_values_are_json_or_strings(string text, string json)
    {
        Assert.That(Text(ConfigDocument.ParseValue(text)), Is.EqualTo(json));
    }

    [TestCase("{bad")]
    [TestCase("[1,")]
    [TestCase("\"open")]
    [TestCase("{{ db")]
    public void Typed_values_that_look_like_json_must_be_valid(string text)
    {
        Assert.That(() => ConfigDocument.ParseValue(text), Throws.InstanceOf<FormatException>());
    }

    [Test]
    public void Stored_values_are_checked()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ConfigDocument.CheckValue("""{"a":"{{ b.c }}"}"""u8), Is.Null);
            Assert.That(ConfigDocument.CheckValue("1 2"u8), Does.StartWith("Not valid JSON"));
            Assert.That(ConfigDocument.CheckValue("not json"u8), Does.StartWith("Not valid JSON"));
            Assert.That(ConfigDocument.CheckValue("""["{{ b }}"]"""u8), Does.StartWith("'[0]': Reference 'b' must name a collection and a key"));
        }
    }
}
