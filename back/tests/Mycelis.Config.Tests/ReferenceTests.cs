namespace Mycelis.Config.Tests;

public class ReferenceTests
{
    [TestCase("db.host", "db.host")]
    [TestCase("['my app'].key[0].x", "['my app'].key[0].x")]
    [TestCase("[\"app\"][ 'port' ]", "app.port")]
    [TestCase("a.b.c-d_e", "a.b.c-d_e")]
    public void Paths_parse_to_their_canonical_form(string text, string canonical)
    {
        Assert.That(ReferencePath.Parse(text).Text, Is.EqualTo(canonical));
    }

    [Test]
    public void Segments_name_the_collection_the_key_and_the_steps()
    {
        var path = ReferencePath.Parse("['my app'].servers[2].name");

        using (Assert.EnterMultipleScope())
        {
            Assert.That((path.Collection, path.Key), Is.EqualTo(("my app", "servers")));
            Assert.That(path.Segments.Skip(2), Is.EqualTo(new[] { PathSegment.Element(2), PathSegment.Property("name") }));
        }
    }

    [TestCase("app")]
    [TestCase("[0].b")]
    [TestCase("a.[0]")]
    [TestCase("a..b")]
    [TestCase("a.b[")]
    [TestCase("a.b['x")]
    [TestCase("a.b[x]")]
    [TestCase("a b")]
    [TestCase("a.b.")]
    public void Invalid_paths_are_refused(string text)
    {
        Assert.That(() => ReferencePath.Parse(text), Throws.InstanceOf<FormatException>());
    }

    [Test]
    public void Templates_split_text_and_references()
    {
        var parts = ConfigTemplate.Parse("postgres://{{ db.host }}:{{db.port}}/app")!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(parts.Select(p => p.Literal ?? "@" + p.Reference!.Text), Is.EqualTo(new[] { "postgres://", "@db.host", ":", "@db.port", "/app" }));
            Assert.That(ConfigTemplate.WholeReference(parts), Is.Null);
            Assert.That(ConfigTemplate.WholeReference(ConfigTemplate.Parse("  {{ db.port }} ")!)?.Text, Is.EqualTo("db.port"));
            Assert.That(ConfigTemplate.Parse("no reference }} here"), Is.Null);
            Assert.That(() => ConfigTemplate.Parse("{{ db.host"), Throws.InstanceOf<FormatException>());
            Assert.That(() => ConfigTemplate.Parse("x {{  }} y"), Throws.InstanceOf<FormatException>());
            Assert.That(() => ConfigTemplate.Parse("{{ db }}"), Throws.InstanceOf<FormatException>(), "a key is needed");
        }
    }
}
