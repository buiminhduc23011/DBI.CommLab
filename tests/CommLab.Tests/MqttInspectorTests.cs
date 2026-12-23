using System.Buffers;
using System.Text;
using System.Text.Json;
using CommLab.Fixtures;
using DBI.CommLab.Mqtt;
using static CommLab.Tests.MqttProtocolTests;

namespace CommLab.Tests;

public sealed class MqttInspectorTests
{
    private static MqttEvent Received(byte[] data)
    {
        var inbox = new MqttInbox();
        inbox.Begin(1);
        return inbox.Append("lab/motor/speed", new ReadOnlySequence<byte>(data), 1, true, false);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("<script>alert(42)</script>", "<script>alert(42)</script>")]
    [InlineData("Niêm phong 🔐", "Niêm phong 🔐")]
    [InlineData("foo\0bar", @"foo\u0000bar")]
    [InlineData("A\u202Ebc", @"A\u202Ebc")]
    public void TextIsData(string raw, string expected)
    {
        var data = Encoding.UTF8.GetBytes(raw);
        var page = PayloadCodec.View(Received(data), PayloadMode.Text);
        Assert.Null(page.Error);
        Assert.Equal(expected, page.Text);
        Assert.Equal(data, PayloadCodec.Encode(PayloadMode.Text, raw));
    }

    [Fact]
    public void DestinationIsUnambiguousEvenWhenDistinctUtf8NamesRenderIdentically()
    {
        foreach (var code in new[] { 0x200B, 0xFEFF, 0x2060, 0x200D, 0x034F, 0x115F, 0x3164, 0xFE0F, 0xE0123 })
        {
            var raw = "lab/motor/" + char.ConvertFromUtf32(code) + "speed";
            Assert.Null(TopicRules.NameError(raw));
            var shown = PayloadCodec.Visible(raw, true);
            Assert.NotEqual(raw, shown);
            Assert.NotEqual(shown, PayloadCodec.Visible(shown, true));
        }
        Assert.Equal(@"lab/\u200Bspeed", PayloadCodec.Visible("lab/\u200Bspeed", true));
        Assert.Equal(@"lab/\\u200Bspeed", PayloadCodec.Visible(@"lab/\u200Bspeed", true));
        const string unicode = "lab/Động cơ/🔧";
        Assert.Equal(unicode, PayloadCodec.Visible(unicode, true));
    }

    [Theory]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(80)]
    [InlineData(2048)]
    [InlineData(MqttLimits.PayloadBytes / 2)]
    public void BalancedJsonWithinByteBudgetIsValidEvenWhenDeep(int depth)
    {
        var json = new string('[', depth) + new string(']', depth);
        var bytes = Encoding.UTF8.GetBytes(json);
        var item = Received(bytes);
        var page = PayloadCodec.View(item, PayloadMode.JSON);
        Assert.Null(page.Error);
        Assert.StartsWith("[", page.Text);
        if (depth >= 64) Assert.Equal(json[..Math.Min(json.Length, PayloadCodec.PageBytes)], page.Text);
        Assert.Equal(bytes, PayloadCodec.Encode(PayloadMode.JSON, json));
        Assert.Throws<ArgumentException>(() => PayloadCodec.Encode(PayloadMode.JSON, json[..^1]));
        Assert.Contains("Invalid JSON", PayloadCodec.View(Received(bytes[..^1]), PayloadMode.JSON).Error);
    }

    [Theory]
    [InlineData("đ")]
    [InlineData("箱")]
    [InlineData("🔧")]
    public void FinalScalarCrossingPageDoesNotCreateAnEmptyTextPage(string scalar)
    {
        foreach (int n in new[] { 1, 2, 3 })
        foreach (int prefix in Enumerable.Range(1, Encoding.UTF8.GetByteCount(scalar) - 1))
        foreach (string suffix in new[] { "", "Z" })
        {
            var text = new string('a', PayloadCodec.PageBytes * n - prefix) + scalar + suffix;
            var item = Received(Encoding.UTF8.GetBytes(text));
            var last = PayloadCodec.View(item, PayloadMode.Text, int.MaxValue);
            Assert.Equal(n + suffix.Length, last.Count);
            Assert.Equal(last.Count - 1, last.Index);
            Assert.NotEmpty(last.Text);
            Assert.Equal(text, string.Concat(Enumerable.Range(0, last.Count)
                .Select(i => PayloadCodec.View(item, PayloadMode.Text, i).Text)));
            Assert.Equal(n + 1, PayloadCodec.View(item, PayloadMode.HEX).Count);
        }
    }

    [Fact]
    public void JsonVerifiesSyntaxAndPreservesSourceBytesForSending()
    {
        const string json = " { \"đèn\": [false, {\"object\": null, \"n\": 1.2000e1}],\"x\":2,\"x\":3 }\n";
        var bytes = Encoding.UTF8.GetBytes(json);
        var page = PayloadCodec.View(Received(bytes), PayloadMode.JSON);
        Assert.Null(page.Error);
        using var doc = JsonDocument.Parse(page.Text);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("đèn")[1].GetProperty("object").ValueKind);
        Assert.Equal(3, doc.RootElement.EnumerateObject().Count());
        Assert.Equal(bytes, PayloadCodec.Encode(PayloadMode.JSON, json));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("")]
    [InlineData("[1,]")]
    [InlineData("{x:1}")]
    [InlineData("[true] [false]")]
    [InlineData("\"\\uD800\"")]
    public void BadJsonNoSend(string invalid)
    {
        var page = PayloadCodec.View(Received(Encoding.UTF8.GetBytes(invalid)), PayloadMode.JSON);
        Assert.Contains("JSON", page.Error);
        Assert.Throws<ArgumentException>(() => PayloadCodec.Encode(PayloadMode.JSON, invalid));
    }

    [Fact]
    public void BinaryNeverShowsReplacementText()
    {
        var data = Received([0, 0xc3, 0x28, 255]);
        foreach (var mode in new[] { PayloadMode.Text, PayloadMode.JSON })
        {
            var page = PayloadCodec.View(data, mode);
            Assert.Equal("", page.Text);
            Assert.Contains("UTF-8", page.Error);
        }
        var hex = PayloadCodec.View(data, PayloadMode.HEX);
        Assert.Equal("00 C3 28 FF", hex.Text);
        foreach (var input in new[] { hex.Text, "00c328ff", "  00c3\t28\r\nFF  " })
            Assert.Equal(data.Payload.ToArray(), PayloadCodec.Encode(PayloadMode.HEX, input));
        Assert.Empty(PayloadCodec.Encode(PayloadMode.HEX, ""));
        Assert.Throws<ArgumentException>(() => PayloadCodec.Encode(PayloadMode.Text, new string((char)0xdfff, 1)));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("A B")]
    [InlineData("0xff")]
    [InlineData("00xx")]
    [InlineData("GG")]
    [InlineData("00,11")]
    [InlineData("00 1 F")]
    public void HexRequiresWholeBytes(string invalid) =>
        Assert.Throws<ArgumentException>(() => PayloadCodec.Encode(PayloadMode.HEX, invalid));

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void PagedHexRoundTripsWithoutTruncation(int delta)
    {
        int n = PayloadCodec.PageBytes + delta;
        var data = Received(Enumerable.Range(0, n).Select(i => (byte)i).ToArray());
        var page = PayloadCodec.View(data, PayloadMode.HEX);
        Assert.Equal(delta > 0 ? 2 : 1, page.Count);
        Assert.True(page.Text.Length <= PayloadCodec.PageBytes * 3);
        var restored = Enumerable.Range(0, page.Count)
            .SelectMany(p => PayloadCodec.Encode(PayloadMode.HEX, PayloadCodec.View(data, PayloadMode.HEX, p).Text));
        Assert.Equal(data.Payload.ToArray(), restored);
    }

    [Fact]
    public void PagesPreserveMultibyteCharactersAndRejectBadUtf8AtEnd()
    {
        var text = new string('a', PayloadCodec.PageBytes - 1) + "📟" + new string('đ', PayloadCodec.PageBytes);
        var bytes = Encoding.UTF8.GetBytes(text);
        var data = Received(bytes);
        var page = PayloadCodec.View(data, PayloadMode.Text);
        Assert.True(page.Count >= 2);
        var actual = string.Concat(Enumerable.Range(0, page.Count).Select(p => PayloadCodec.View(data, PayloadMode.Text, p).Text));
        Assert.Equal(text, actual);
        bytes[^1] = 0xff;
        Assert.Contains("UTF-8", PayloadCodec.View(Received(bytes), PayloadMode.Text).Error);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void SenderAndViewerRespectPayloadLimit(int delta)
    {
        int n = MqttLimits.PayloadBytes + delta;
        var text = new string('A', n);
        foreach (var mode in new[] { PayloadMode.Text, PayloadMode.HEX })
        {
            var encoded = mode == PayloadMode.Text ? text : new string('F', n * 2);
            if (delta > 0) Assert.Throws<ArgumentException>(() => PayloadCodec.Encode(mode, encoded));
            else Assert.Equal(n, PayloadCodec.Encode(mode, encoded).Length);
        }
        var page = PayloadCodec.View(Received(Encoding.UTF8.GetBytes(text)), PayloadMode.Text);
        if (delta == 1)
        {
            Assert.Contains("not stored", page.Error);
            Assert.Equal("", page.Text);
        }
        else Assert.Equal(PayloadCodec.PageBytes, page.Text.Length);
    }

    [Fact]
    public async Task ExactDestinationGenerationDraftAndSingleUseAreRequired()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = limit.Token;
        await using var broker = await MqttBroker.StartAsync();
        var profile = Profile(broker);
        await using var a = new MqttSession(profile);
        await using var b = new MqttSession(Profile(broker, id: "other"));
        Assert.True((await a.ConnectAsync(ct)).Success);
        Assert.True((await b.ConnectAsync(ct)).Success);
        var draft = new PublishDraft("lab/test/echo", "00 FF", PayloadMode.HEX, 1, false);
        var request = PublishRequest.Prepare(a, profile, draft);
        Assert.False((await request.SendAsync(b, profile, draft, false, ct)).Success);
        Assert.False((await request.SendAsync(a, profile, draft, false, ct)).Success);
        foreach (var changed in new[] { draft with { Topic = "other" }, draft with { Retain = true },
            draft with { Qos = 0 }, draft with { Mode = PayloadMode.Text }, draft with { Input = "00" } })
        {
            var pending = PublishRequest.Prepare(a, profile, draft);
            Assert.False((await pending.SendAsync(a, profile, changed, true, ct)).Success);
        }
        Assert.False((await PublishRequest.Prepare(a, profile, draft)
            .SendAsync(a, profile with { Host = "localhost" }, draft, false, ct)).Success);
        var clear = draft with { Retain = true, Input = "" };
        Assert.True(PublishRequest.Prepare(a, profile, clear).DeletesRetained);
        Assert.False((await PublishRequest.Prepare(a, profile, clear).SendAsync(a, profile, clear, false, ct)).Success);
        var late = PublishRequest.Prepare(a, profile, draft);
        await a.DisconnectAsync();
        Assert.True((await a.ConnectAsync(ct)).Success);
        Assert.False((await late.SendAsync(a, profile, draft, false, ct)).Success);
        Assert.Empty(broker.Sends);
        var valid = PublishRequest.Prepare(a, profile, draft);
        Assert.True((await valid.SendAsync(a, profile, draft, false, ct)).Success);
        Assert.False((await valid.SendAsync(a, profile, draft, false, ct)).Success);
        Assert.Equal((profile.ClientId, draft.Topic, 2L, 1, false), Assert.Single(broker.Sends));
    }
}
