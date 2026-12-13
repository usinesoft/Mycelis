using System.Text;
using Mycelis.Mesh;

namespace Mycelis.Config.Tests;

public class ResolverTests
{
    private static ConfigResolver Resolver(params (string Name, long Version, string Json)[] documents) =>
        new(name => documents.Where(d => d.Name == name).Select(d =>
            new CollectionSnapshot(d.Version, [.. ConfigDocument.Split(d.Json).Select(i => new DataEntry(i.Key!, d.Version, i))])).FirstOrDefault());

    private static string Json(System.Text.Json.Nodes.JsonNode? node) => Encoding.UTF8.GetString(ConfigResolver.ToJson(node, indented: false));

    [Test]
    public void References_keep_the_type_of_a_whole_value_and_become_text_inside_a_string()
    {
        var resolver = Resolver(
            ("app", 3, """
                {
                  "port": "{{ db.port }}",
                  "url": "postgres://{{ db.host }}:{{ db.port }}/{{ ['my db'].name }}",
                  "hosts": "{{ db.hosts }}",
                  "second": "{{ db.hosts[1] }}",
                  "inline": "hosts={{ db.hosts }} none={{ db.none }}",
                  "plain": "no reference",
                  "list": [ "{{ db.port }}", { "deep": "{{ db.host }}" } ]
                }
                """),
            ("db", 7, """{ "host": "h", "port": 5432, "hosts": ["a", "b"], "none": null }"""),
            ("my db", 1, """{ "name": "shop" }"""),
            ("unused", 2, "{}"));

        var document = resolver.ResolveCollection("app");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Json(document), Is.EqualTo(
                """{"port":5432,"url":"postgres://h:5432/shop","hosts":["a","b"],"second":"b","inline":"hosts=[\"a\",\"b\"] none=","plain":"no reference","list":[5432,{"deep":"h"}]}"""));
            Assert.That(resolver.Errors, Is.Empty);
            Assert.That(resolver.Versions, Is.EquivalentTo(new Dictionary<string, long> { ["app"] = 3, ["db"] = 7, ["my db"] = 1 }), "only the collections read");
        }
    }

    [Test]
    public void References_chain_go_through_references_and_point_inside_their_own_value()
    {
        var resolver = Resolver(
            ("a", 1, """{ "db": "{{ b.db }}", "self": { "host": "x", "url": "//{{ a.self.host }}" } }"""),
            ("b", 1, """{ "db": "{{ c.db }}" }"""),
            ("c", 1, """{ "db": { "host": "h" } }"""),
            ("d", 1, """{ "host": "{{ a.db.host }}" }"""));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Json(resolver.ResolveKey("d", "host")), Is.EqualTo("\"h\""), "a.db is a reference: the path goes through it");
            Assert.That(Json(resolver.ResolveKey("a", "self")), Is.EqualTo("""{"host":"x","url":"//x"}"""), "a value may refer inside itself");
            Assert.That(resolver.Errors, Is.Empty);
        }
    }

    [Test]
    public void Every_problem_is_reported_with_where_it_is()
    {
        var resolver = Resolver(
            ("app", 1, """
                {
                  "a": "{{ nope.x }}",
                  "b": "{{ app.missing }}",
                  "c": "{{ app.d.x.y }}",
                  "d": { "x": 1 },
                  "e": "{{ app.f }}",
                  "f": "-{{ app.e }}",
                  "g": "{{ app.d.list[3] }}"
                }
                """));

        var document = resolver.ResolveCollection("app");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolver.Errors, Is.EqualTo(new[]
            {
                "app.a: no collection 'nope'",
                "app.b: 'app' has no key 'missing'",
                "app.c: 'app.d.x.y' does not exist",
                "app.f: 'app.e' refers back to itself",
                "app.g: 'app.d.list[3]' does not exist",
            }));
            Assert.That(Json(document!["a"]), Is.EqualTo("null"), "a value that can not be resolved is null");
            Assert.That(resolver.ResolveCollection("none"), Is.Null);
        }
    }
}
