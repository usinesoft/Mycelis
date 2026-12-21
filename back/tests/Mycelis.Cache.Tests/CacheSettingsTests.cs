namespace Mycelis.Cache.Tests;

public class CacheSettingsTests
{
    private static readonly CacheSettings Defaults = new(3);

    [TestCase(null, 3)]
    [TestCase("  ", 3)]
    [TestCase("{}", 3)]
    [TestCase("{\"keys\": 5}", 5)]
    [TestCase("{ \"keys\" : 64 }", 64)]
    public void Missing_settings_take_the_defaults(string? json, int keys) =>
        Assert.That(CacheSettings.Parse(json, Defaults), Is.EqualTo(new CacheSettings(keys)));

    [TestCase("[]")]
    [TestCase("3")]
    [TestCase("{\"keys\": 0}")]
    [TestCase("{\"keys\": 65}")]
    [TestCase("{\"keys\": 2.5}")]
    [TestCase("{\"keys\": \"2\"}")]
    [TestCase("{\"Keys\": 2}")]
    [TestCase("{\"keys\": 2, \"ttl\": 10}")]
    [TestCase("{\"keys\": 2} {}")]
    [TestCase("{\"keys\": 2")]
    [TestCase("{\"keys\": []}")]
    [TestCase("{\"keys\": [\"id\", 2]}")]
    [TestCase("{\"keys\": [\"id\", \"ID\"]}")]
    [TestCase("{\"keys\": [\"id\", \"order date\"]}")]
    [TestCase("{\"keys\": [\"1st\"]}")]
    [TestCase("{\"keys\": [\"\"]}")]
    public void Invalid_settings_are_refused(string json) =>
        Assert.That(() => CacheSettings.Parse(json, Defaults), Throws.InstanceOf<FormatException>());

    [Test]
    public void Settings_are_kept_as_compact_json_that_reads_back() =>
        Assert.That(CacheSettings.Parse(new CacheSettings(7).ToJson(), Defaults), Is.EqualTo(new CacheSettings(7)));

    [Test]
    public void Keys_may_be_named_and_the_names_read_back()
    {
        var named = CacheSettings.Parse("{\"keys\": [\"id\", \"customer\", \"_date2\"]}", Defaults);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(named, Is.EqualTo(CacheSettings.Named("id", "customer", "_date2")));
            Assert.That(named.Keys, Is.EqualTo(3));
            Assert.That(named.ToJson(), Is.EqualTo("{\"keys\":[\"id\",\"customer\",\"_date2\"]}"));
            Assert.That(CacheSettings.Parse(named.ToJson(), Defaults), Is.EqualTo(named));
            Assert.That((named.IndexOf("CUSTOMER"), named.IndexOf("nope"), new CacheSettings(3).IndexOf("id")), Is.EqualTo(((int?)1, (int?)null, (int?)null)));
            Assert.That(CacheSettings.Parse("{\"keys\": 3}", named), Is.EqualTo(new CacheSettings(3)), "a count drops the default names");
            Assert.That(CacheSettings.Parse("{}", named), Is.EqualTo(named));
            Assert.That(named, Is.Not.EqualTo(new CacheSettings(3)));
            Assert.That(named.SameKeys(new CacheSettings(3)) && new CacheSettings(3).SameKeys(named), Is.True, "no names to compare");
            Assert.That(named.SameKeys(CacheSettings.Named("ID", "Customer", "_DATE2")), Is.True, "case ignored");
            Assert.That(named.SameKeys(CacheSettings.Named("id", "client", "_date2")) || named.SameKeys(new CacheSettings(2)), Is.False);
            Assert.That(() => CacheSettings.Named("id", "a b"), Throws.ArgumentException);
        }
    }
}
