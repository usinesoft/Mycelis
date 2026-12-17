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
    public void Invalid_settings_are_refused(string json) =>
        Assert.That(() => CacheSettings.Parse(json, Defaults), Throws.InstanceOf<FormatException>());

    [Test]
    public void Settings_are_kept_as_compact_json_that_reads_back() =>
        Assert.That(CacheSettings.Parse(new CacheSettings(7).ToJson(), Defaults), Is.EqualTo(new CacheSettings(7)));
}
