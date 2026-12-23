using System.Text;
using System.Text.Json;
using CommLab.Fixtures;
using DBI.CommLab.Mqtt;

namespace CommLab.Tests;

public sealed class MqttProtocolTests
{
    [Theory]
    [InlineData("lab/+/speed", "lab/a/speed", true)]
    [InlineData("lab/+/speed", "lab//speed", true)]
    [InlineData("lab/+/speed", "lab/a/b/speed", false)]
    [InlineData("lab/#", "lab", true)]
    [InlineData("lab/#", "lab/", true)]
    [InlineData("lab/+", "lab", false)]
    [InlineData("lab/+", "lab/", true)]
    [InlineData("+/+", "/", true)]
    [InlineData("+", "/", false)]
    [InlineData("#", "$SYS/broker", false)]
    [InlineData("+/a", "$SYS/a", false)]
    [InlineData("$SYS/#", "$SYS/a", true)]
    [InlineData("/#", "/$SYS", true)]
    [InlineData("Δ/Trạm/+", "Δ/Trạm/🔧", true)]
    [InlineData("Δ/Trạm/+", "δ/Trạm/🔧", false)]
    [InlineData("é", "e\u0301", false)]
    [InlineData(" plant ", " plant ", true)]
    [InlineData("$share/reader/lab/#", "lab/motor", true)]
    public void PreservesOasisLevels(string filter, string topic, bool match) =>
        Assert.Equal(match, TopicRules.Matches(filter, topic));

    [Theory]
    [InlineData("")]
    [InlineData("a\0b")]
    [InlineData("#b")]
    [InlineData("lab/#/speed")]
    [InlineData("lab/+1")]
    [InlineData("lab/val+")]
    [InlineData("##")]
    [InlineData("a#/")]
    [InlineData("$share//a")]
    [InlineData("$share/+/a")]
    [InlineData("$share/g/")]
    public void MalformedFiltersRejected(string filter) => Assert.NotNull(TopicRules.FilterError(filter));

    [Fact]
    public void UTF8BoundaryIsBytesNotCharacters()
    {
        var at = new string('Đ', 32767) + "a";
        Assert.Equal(65535, Encoding.UTF8.GetByteCount(at));
        foreach (var s in new[] { at[..^1], at, " ", "//", "/end/", "$SYS" })
        {
            Assert.Null(TopicRules.FilterError(s));
            Assert.Null(TopicRules.NameError(s));
        }
        foreach (var s in new[] { "", "\0", at + "a", new string((char)0xd800, 1) })
        {
            Assert.NotNull(TopicRules.FilterError(s));
            Assert.NotNull(TopicRules.NameError(s));
        }
        foreach (var s in new[] { "#", "lab/+", "+/+" }) Assert.NotNull(TopicRules.NameError(s));
    }

    internal static BrokerProfile Profile(MqttBroker broker, string version = "5.0", string id = "brokerA",
        bool retry = false, bool tls = false) => new()
    {
        Id = id, Name = "Lab " + id, Host = "127.0.0.1", Port = broker.Port, Version = version, ClientId = "dbi-" + id,
        Reconnect = retry, Tls = tls
    };

    [Fact]
    public void RefusesInvalidBrokerParameters()
    {
        var valid = new BrokerProfile { Name = "A", Host = "localhost", Port = 8883, Tls = true };
        Assert.Null(valid.Error);
        Assert.Null((valid with { Host = "::1" }).Error);
        Assert.Null((valid with { Host = "broker.example.test" }).Error);
        foreach (var bad in new[] { valid with { Port = 65536 }, valid with { Port = -1 }, valid with { Version = "3.1" },
            valid with { ClientId = "" }, valid with { ClientId = "\0" }, valid with { ClientId = "x\nz" },
            valid with { Host = "mqtt://a" }, valid with { Host = "1.2.3" }, valid with { Host = "010.0.0.1" },
            valid with { Host = "x@y" }, valid with { Host = "a/b" }, valid with { Name = "  " },
            valid with { Filters = [new("a/#/b", 0)] }, valid with { Filters = [new("a", 0), new("a", 1)] } })
            Assert.NotNull(bad.Error);
        Assert.DoesNotContain("password", JsonSerializer.Serialize(valid), StringComparison.OrdinalIgnoreCase);
    }
}
