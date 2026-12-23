using System.Buffers;
using DBI.CommLab.Mqtt;

namespace CommLab.Tests;

public sealed class MqttInspectorFeedTests
{
    private readonly MqttInbox _inbox = new();
    private MqttEvent Send(string topic) => _inbox.Append(topic, new ReadOnlySequence<byte>("1450"u8.ToArray()), 1, false, false);

    [Fact]
    public void SegmentsKeepEmptyLevelsParentsAndSelectionAcrossSearchAndCollapse()
    {
        var feed = new InspectorFeed(_inbox);
        foreach (string name in new[] { "lab", "lab//speed", "lab/", "Lab", "/A/", "lab/motor/speed" }) Send(name);
        feed.Drain();
        var tree = feed.Tree;
        var rows = tree.Visible;
        Assert.Equal(new[] { "", "/A", "/A/", "Lab", "lab", "lab/", "lab//speed", "lab/motor", "lab/motor/speed" },
            rows.Select(x => x.Path));
        Assert.Equal(2, rows[6].Depth);
        Assert.True(rows[4].Branch && rows[4].Value && rows[5].Value);
        Assert.False(rows[0].Value);
        Assert.Equal("", rows[5].Segment);
        feed.Select("lab/");
        tree.Toggle("lab");
        Assert.Equal(5, tree.Visible.Count);
        tree.Search = "SpEEd";
        Assert.Equal(new[] { "lab//speed", "lab/motor/speed" }, tree.Visible.Select(x => x.Path));
        Assert.Equal("lab/", feed.Current!.Topic);
        tree.Search = "";
        Assert.Equal(5, tree.Visible.Count);
        tree.Toggle("lab");
        Assert.Equal(9, tree.Visible.Count);
    }

    [Fact]
    public void ChoosingAGroupingLevelCannotLeaveAnOldPublishTargetSelected()
    {
        var feed = new InspectorFeed(_inbox);
        Send("lab/motor/speed");
        feed.Drain();
        feed.Select("lab/motor/speed");
        feed.Pin(1);
        feed.Select("lab");
        Assert.Null(feed.Selected);
        Assert.Null(feed.Pinned);
        Assert.Null(feed.Current);
    }

    [Fact]
    public void RepeatUpdatesOnlyHistoryAndPreservesPinnedSequence()
    {
        var feed = new InspectorFeed(_inbox);
        var first = Send("lab");
        feed.Drain();
        var rows = feed.Tree.Visible;
        feed.Select("lab");
        feed.Pin(first.Sequence);
        var second = Send("lab");
        feed.Drain();
        Assert.Same(rows, feed.Tree.Visible);
        Assert.Same(first, feed.Current);
        feed.Pin(null);
        Assert.Same(second, feed.Current);
        feed.Pin(first.Sequence);
        for (int i = 0; i < MqttLimits.PerTopic; i++) Send("lab");
        feed.Drain();
        Assert.Null(feed.Current);
        Assert.Equal("lab", feed.Selected);
        Assert.Equal(first.Sequence, feed.Pinned);
        Assert.Equal(2, feed.History.Evicted);
        feed.Pin(null);
        Assert.NotNull(feed.Current);
    }

    [Fact]
    public void PrunesOnlyUnusedBranchesWhenParentOrChildExpires()
    {
        var feed = new InspectorFeed(_inbox);
        Send("a");
        Send("a/b/c");
        Send("a/b");
        for (int i = 0; i < MqttLimits.Topics - 2; i++) Send("z/" + i);
        while (feed.Backlog > 0) feed.Drain();
        Assert.False(feed.Tree.Visible.Single(x => x.Path == "a").Value);
        Assert.True(feed.Tree.Visible.Single(x => x.Path == "a/b").Branch);
        Send("next");
        feed.Drain();
        Assert.False(feed.Tree.Visible.Single(x => x.Path == "a/b").Branch);
        Send("next2");
        feed.Drain();
        Assert.DoesNotContain(feed.Tree.Visible, x => x.Path == "a");
    }

    [Fact]
    public void PauseTracksExactMissedCountAndGenerationResetAndClearSkipsTail()
    {
        _inbox.Begin(1);
        var feed = new InspectorFeed(_inbox);
        Send("a");
        feed.Drain();
        feed.Select("a");
        feed.Paused = true;
        for (int i = 0; i < MqttLimits.Events + 3; i++) Send("b");
        feed.Drain();
        Assert.Single(feed.Tree.Visible);
        Assert.Equal(MqttLimits.Events + 3, feed.Backlog);
        feed.Paused = false;
        feed.Drain();
        Assert.Equal(3, feed.Gaps);
        Assert.Equal(MqttLimits.Events - MqttLimits.BatchCount, feed.Backlog);
        _inbox.Begin(2);
        Send("c");
        feed.Drain();
        Assert.Equal(3 + MqttLimits.Events - MqttLimits.BatchCount, feed.Gaps);
        Assert.Equal(1, feed.Resets);
        Assert.Equal(1, feed.Current!.Cursor.Generation);
        Send("b");
        feed.Clear();
        Assert.Null(feed.Selected);
        Assert.Empty(feed.Tree.Visible);
        Assert.Equal(0, feed.Backlog);
        Assert.Equal(0, feed.History.Count);
        Assert.Equal(0, feed.Gaps);
        Send("b");
        feed.Drain();
        Assert.Equal("b", Assert.Single(feed.Tree.Visible).Path);
    }

    [Fact]
    public void ConnectionTransitionsCountEvenWithoutReadsAndIgnoreSkippedAttempts()
    {
        var feed = new InspectorFeed(_inbox);
        _inbox.Begin(2);
        Send("a");
        feed.Drain();
        Assert.Equal(0, feed.Resets);
        feed.Paused = true;
        _inbox.Begin(3);
        _inbox.Begin(5);
        _inbox.Begin(9);
        feed.Paused = false;
        feed.Drain();
        Assert.Equal(3, feed.Resets);
        Assert.Equal(0, feed.Gaps);
        _inbox.Begin(12);
        feed.Clear();
        Assert.Equal(0, feed.Resets);
        _inbox.Begin(17);
        _inbox.Begin(18);
        feed.RefreshVisible();
        Assert.Equal(2, feed.Resets);
        Assert.Equal(0, feed.Gaps);
    }

    [Fact]
    public void LatestRemainsHistoricalOnReconnectUntilThatTopicPublishesAgain()
    {
        _inbox.Begin(1);
        var feed = new InspectorFeed(_inbox);
        Send("lab/value");
        feed.Drain();
        feed.Select("lab/value");
        Assert.False(feed.PreviousSession);
        feed.Paused = true;
        _inbox.Begin(2);
        Assert.True(feed.PreviousSession);
        Send("other");
        feed.Paused = false;
        feed.Drain();
        Assert.True(feed.PreviousSession);
        Send("lab/value");
        feed.Drain();
        Assert.False(feed.PreviousSession);
        feed.Pin(1);
        Assert.True(feed.PreviousSession);
        feed.Clear();
        Assert.False(feed.PreviousSession);
    }

    [Fact]
    public void VisibleFeedCatchesUpToBoundedSnapshotEvenWhenSeveralBatchesBehind()
    {
        var feed = new InspectorFeed(_inbox) { Paused = true };
        for (int i = 0; i < MqttLimits.Events + 37; i++) Send("lab/" + (i % MqttLimits.Topics));
        feed.RefreshVisible();
        Assert.Equal(MqttLimits.Events + 37, feed.Backlog);
        feed.Paused = false;
        feed.RefreshVisible();
        Assert.Equal(37, feed.Gaps);
        Assert.Equal(0, feed.Backlog);
        Assert.Equal(MqttLimits.Events, feed.History.Count);
        Assert.Equal(MqttLimits.Topics, feed.History.Topics.Count);
        var bytes = new ReadOnlySequence<byte>(new byte[MqttLimits.PayloadBytes]);
        for (int i = 0; i < 18; i++) _inbox.Append("heavy/" + i, bytes, 0, false, false);
        feed.RefreshVisible();
        Assert.Equal(0, feed.Backlog);
        Assert.Equal(MqttLimits.Events + 37 + 18, feed.History.Latest("heavy/17")!.Sequence);
        Assert.InRange(feed.History.Bytes, 1, MqttLimits.StoreBytes);
    }

    [Fact]
    public void EvictionChangesHistoryLengthEvenIfTotalAndLatestStayTheSame()
    {
        var feed = new InspectorFeed(_inbox);
        Send("value");
        var newest = Send("value");
        for (int i = 0; i < MqttLimits.Events - 2; i++) Send("z/" + i % 40);
        while (feed.Backlog != 0) feed.Drain();
        Assert.Equal(2, feed.History.CountFor("value"));
        Send("other");
        feed.Drain();
        Assert.Equal(MqttLimits.Events, feed.History.Count);
        Assert.Equal(newest, feed.History.Latest("value"));
        Assert.Equal(1, feed.History.CountFor("value"));
    }

    [Fact]
    public void MaximumLengthTopicDoesNotCreateUnboundedVisualDepthOrLoseSuffix()
    {
        var name = new string('/', 65534) + "A";
        var feed = new InspectorFeed(_inbox);
        Send(name);
        Send(name[..^1] + "B");
        feed.Drain();
        Assert.InRange(feed.Tree.Visible.Count, 2, 20);
        Assert.Equal(2, feed.Tree.Visible.Count(x => x.Value));
        Assert.Contains(feed.Tree.Visible, x => x.Path == name && x.Value);
        feed.Tree.Search = "A";
        Assert.Equal(name, Assert.Single(feed.Tree.Visible).Path);
        feed.Clear();
        Assert.Empty(feed.Tree.Visible);
    }
}
