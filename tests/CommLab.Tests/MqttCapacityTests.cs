using System.Buffers;
using DBI.CommLab.Mqtt;

namespace CommLab.Tests;

public sealed class MqttCapacityTests
{
    private static MqttEvent Insert(MqttInbox queue, string topic, int data = 0) =>
        queue.Append(topic, new ReadOnlySequence<byte>(new byte[data]), 1, true, false);

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void QueueLimitAndGapByCount(int delta)
    {
        var queue = new MqttInbox();
        queue.Begin(1);
        var cursor = queue.Read(default).Next;
        int n = MqttLimits.Events + delta;
        for (int i = 0; i < n; i++) Insert(queue, "lab", 4);
        var page = queue.Read(cursor);
        Assert.Equal(Math.Max(0, delta), page.Missing);
        Assert.Equal(Math.Min(n, MqttLimits.Events), queue.Stats.Count);
        Assert.Equal(Math.Max(0, delta), queue.Stats.Evicted);
        Assert.Equal(4 * Math.Max(0, delta), queue.Stats.EvictedPayloadBytes);
        Assert.Equal(page.Missing + 1, page.Items[0].Sequence);
        Assert.Equal(MqttLimits.BatchCount, page.Items.Count);
        Assert.Equal(n - page.Next.Sequence, page.Backlog);
        Assert.Equal(MqttLimits.BatchCount + 1 + page.Missing, queue.Read(page.Next).Items[0].Sequence);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void DataAndHistoryByteBudget(int delta)
    {
        var queue = new MqttInbox();
        queue.Begin(1);
        var cache = new MqttHistory();
        int per = MqttLimits.StoreBytes / 32;
        int metadata = MqttLimits.EventCost + 2;
        for (int i = 1; i <= 32; i++) cache.Add(Insert(queue, "a", per - metadata + (i == 32 ? delta : 0)));
        int expected = MqttLimits.StoreBytes + delta - (delta == 1 ? per : 0);
        Assert.Equal(expected, queue.Stats.Bytes);
        Assert.Equal(expected, cache.Bytes);
        Assert.Equal(delta == 1 ? 31 : 32, cache.Count);
        Assert.Equal(cache.Count, queue.Stats.Count);
        Assert.Equal(delta == 1 ? 1 : 0, cache.Evicted);
        Assert.Equal(delta == 1 ? 1 : 0, queue.Read(default).Missing);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void PayloadMetadataNeverRepresentsTruncationAsComplete(int delta)
    {
        var queue = new MqttInbox();
        queue.Begin(1);
        int n = MqttLimits.PayloadBytes + delta;
        var data = new byte[n];
        data[n - 1] = 247;
        var item = queue.Append("📐/a", new ReadOnlySequence<byte>(data), 2, true, true);
        data[n - 1] = 0;
        Assert.Equal(n, item.Length);
        Assert.Equal(2, item.Qos);
        Assert.True(item.Retain && item.Dup);
        Assert.Equal(delta <= 0, item.Complete);
        if (item.Complete)
        {
            Assert.Equal(247, item.Payload.Span[^1]);
            Assert.Equal(n, item.Payload.Length);
        }
        else Assert.Empty(item.Payload.ToArray());
        Assert.Equal(delta > 0 ? 1 : 0, queue.Stats.Oversize);
        Assert.Equal(n, queue.Stats.ReceivedBytes);
        Assert.Equal(item.Cost, queue.Stats.Bytes);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void BatchLimits(int delta)
    {
        var queue = new MqttInbox();
        queue.Begin(1);
        for (int i = 0; i < MqttLimits.BatchCount + delta; i++) Insert(queue, "x");
        Assert.Equal(Math.Min(MqttLimits.BatchCount, MqttLimits.BatchCount + delta), queue.Read(default).Items.Count);
        queue.Begin(2);
        int per = MqttLimits.BatchBytes / 16;
        for (int i = 1; i <= 16; i++)
            Insert(queue, "x", per - MqttLimits.EventCost - 2 + (i == 16 ? delta : 0));
        var batch = queue.Read(default);
        Assert.Equal(delta > 0 ? 15 : 16, batch.Items.Count);
        Assert.Equal(Math.Max(delta, 0), batch.Backlog);
        Assert.True(batch.Items.Sum(x => x.Cost) <= MqttLimits.BatchBytes);
    }

    [Fact]
    public void GenerationAndIdentityFenceStaleCursors()
    {
        var a = new MqttInbox();
        var b = new MqttInbox();
        a.Begin(1);
        b.Begin(1);
        Insert(a, "a");
        var old = a.Read(default).Next;
        Insert(a, "a");
        Insert(b, "b");
        var foreign = b.Read(old);
        Assert.True(foreign.Reset);
        Assert.Equal("b", foreign.Items.Single().Topic);
        a.Begin(2);
        Insert(a, "new");
        var next = a.Read(old);
        Assert.Equal(1, next.Missing);
        Assert.True(next.Reset);
        Assert.Equal("new", Assert.Single(next.Items).Topic);
        Assert.Equal(2, next.Next.Generation);
        Assert.Empty(a.Read(next.Next).Items);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void LruTopicPerTopicHistoryAndTotalEventLimits(int delta)
    {
        var queue = new MqttInbox();
        queue.Begin(1);
        var cache = new MqttHistory();
        for (int i = 0; i < MqttLimits.Topics - 1; i++) cache.Add(Insert(queue, "T" + i));
        cache.Add(Insert(queue, "T0"));
        for (int i = 0; i < 1 + delta; i++) cache.Add(Insert(queue, "new" + i));
        Assert.Equal(MqttLimits.Topics + Math.Min(0, delta), cache.Topics.Count);
        Assert.NotNull(cache.Latest("T0"));
        Assert.Equal(delta == 1, cache.Latest("T1") == null);
        Assert.Equal(Math.Max(0, delta), cache.EvictedTopics);
        cache.Clear();
        for (int i = 0; i < MqttLimits.PerTopic + delta; i++) cache.Add(Insert(queue, "a"));
        Assert.Equal(MqttLimits.PerTopic + Math.Min(0, delta), cache.For("a").Count());
        Assert.Equal(cache.Latest("a"), cache.For("a").First());
        Assert.Equal(Math.Max(0, delta), cache.Evicted);
        cache.Clear();
        for (int i = 0; i < MqttLimits.Events + delta; i++) cache.Add(Insert(queue, "t" + (i % 32)));
        Assert.Equal(MqttLimits.Events + Math.Min(0, delta), cache.Count);
        Assert.Equal(Math.Max(0, delta), cache.Evicted);
        cache.Clear();
        Assert.Empty(cache.Topics);
        Assert.Equal(0, cache.Bytes);
        Assert.Equal(0, cache.Evicted);
    }

    [Fact]
    public void LogFilterRemovesOnlyEvictedVisibleRows()
    {
        var log = new OutputBuffer();
        var shown = new Queue<string>();
        for (int i = 0; i < 5000; i++)
        {
            var kind = i % 5 == 0 ? "PLC" : "Traffic";
            var item = log.Add(kind, i + new string('x', i % 1800), (old, value) =>
            {
                if (old == "PLC") Assert.Equal(shown.Dequeue(), value);
            });
            if (kind == "PLC") shown.Enqueue(item);
        }
        Assert.True(log.Dropped > MqttLimits.LogLines);
        Assert.Equal(log.Lines.Where(v => v.Kind == "PLC").Select(v => v.Line), shown);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void LogLimits(int delta)
    {
        var log = new OutputBuffer();
        int n = MqttLimits.LogLineBytes / 2 + delta;
        string text = new('Đ', n);
        var saved = log.Add("PLC", text);
        Assert.Equal(delta > 0, saved.EndsWith('…'));
        Assert.True(saved.Length * 2 <= MqttLimits.LogLineBytes);
        if (delta <= 0) Assert.Equal(text, saved);
        var bounded = new OutputBuffer();
        for (int i = 0; i < MqttLimits.LogLines + delta; i++) bounded.Add("PLC", "test");
        Assert.Equal(Math.Max(delta, 0), bounded.Dropped);
        Assert.True(bounded.Lines.Count <= MqttLimits.LogLines);
        var bytes = new OutputBuffer();
        int per = MqttLimits.LogBytes / 512;
        for (int i = 1; i <= 512; i++) bytes.Add("Traffic", new string('a', per / 2 + (i == 512 ? delta : 0)));
        Assert.Equal(Math.Max(delta, 0), bytes.Dropped);
        Assert.Equal(MqttLimits.LogBytes + 2 * delta - (delta > 0 ? per : 0), bytes.Bytes);
    }
}
