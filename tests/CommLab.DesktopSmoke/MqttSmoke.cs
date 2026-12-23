using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Automation;
using CommLab.Fixtures;
using DBI.CommLab.Mqtt;
using DBI.CommLab.Storage;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using MQTTnet.Server;
using static DesktopApp;
using static PlcSmoke;
using static CommLab.Fixtures.MqttBroker;

internal static class MqttSmoke
{
    private const string Speed = "lab/motor/speed", Echo = "lab/test/echo";
    private const MqttProtocolVersion V5 = MqttProtocolVersion.V500;
    internal static BrokerProfile Profile(MqttBroker peer, string id = "A") => new()
    {
        Id = id, Name = "Plant " + id, ClientId = "CommLab" + id, Port = peer.Port
    };

    private static void Contains(DesktopApp app, string id, string value) =>
        app.Wait(() => app.TextOf(id)?.Contains(value, StringComparison.Ordinal) == true, $"Expected {id} to contain {value}");

    internal static void Select(DesktopApp app, string id, string name)
    {
        AutomationElement? item = null;
        var control = app.Find(id);
        var expand = control.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var p) ? (ExpandCollapsePattern)p : null;
        if (expand?.Current.ExpandCollapseState == ExpandCollapseState.Collapsed) expand.Expand();
        app.Wait(() =>
        {
            var list = app.Maybe(id);
            if (list == null) return false;
            if (expand?.Current.ExpandCollapseState == ExpandCollapseState.Collapsed) expand.Expand();
            item = list.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                new PropertyCondition(AutomationElement.NameProperty, name)));
            return item != null;
        }, $"Missing item '{name}' in {id}");
        ((SelectionItemPattern)item!.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        if (expand != null)
        {
            if (expand.Current.ExpandCollapseState == ExpandCollapseState.Expanded) expand.Collapse();
            app.Wait(() => expand.Current.ExpandCollapseState == ExpandCollapseState.Collapsed,
                "Dropdown still open " + id);
        }
        Console.WriteLine("Selected " + name + " in " + id);
    }

    private static void Toggle(DesktopApp app, string id)
    {
        var pattern = (TogglePattern)app.Find(id).GetCurrentPattern(TogglePattern.Pattern);
        Require(pattern.Current.ToggleState == ToggleState.Off, "Unexpected on by default " + id);
        pattern.Toggle();
    }

    private static void Save(DesktopApp app)
    {
        app.Invoke("Save");
        app.Wait(() => app.Window.Current.IsEnabled && string.IsNullOrEmpty(app.TextOf("SaveState")), "Save failed");
    }

    internal static void Connect(DesktopApp app, BrokerProfile profile, string? filter = null)
    {
        string id = profile.Id;
        app.RequireName("BrokerState:" + id, "Disconnected");
        app.Invoke("Connect:" + id);
        Contains(app, "DialogMessage", profile.Endpoint);
        Contains(app, "DialogMessage", profile.ClientId);
        app.Invoke("Accept");
        app.WaitGone("Modal");
        app.RequireName("BrokerState:" + id, "Connected");
        if (filter != null) Subscribe(app, id, filter);
    }

    internal static void Subscribe(DesktopApp app, string id, string filter)
    {
        app.SetText("Filter:" + id, filter);
        Select(app, "FilterQos:" + id, "2");
        app.Invoke("Subscribe:" + id);
        Contains(app, "Result:" + id, "SUBACK · QoS 2");
        Contains(app, "ActiveFilters:" + id, filter);
    }

    internal static void ExpectPayload(DesktopApp app, string id, string value) =>
        app.Wait(() => app.Maybe("Payload:" + id) is { } box && Value(box) == value, $"Expected {id} payload {value}");

    private sealed record Received(string Topic, byte[] Data, int Qos, bool Retain);

    private static async Task<ConcurrentQueue<Received>> Listen(IMqttClient subscriber, CancellationToken token)
    {
        var received = new ConcurrentQueue<Received>();
        subscriber.ApplicationMessageReceivedAsync += e =>
        {
            var message = e.ApplicationMessage;
            received.Enqueue(new(message.Topic, message.Payload.ToArray(), (int)message.QualityOfServiceLevel, message.Retain));
            return Task.CompletedTask;
        };
        var result = await subscriber.SubscribeAsync(new MqttClientSubscribeOptionsBuilder().WithTopicFilter(Echo,
            MqttQualityOfServiceLevel.ExactlyOnce).Build(), token);
        Require(result.Items.Single().ResultCode == MqttClientSubscribeResultCode.GrantedQoS2, "Subscriber was rejected");
        return received;
    }

    private static void Prepare(DesktopApp app, BrokerProfile broker, string input, string mode, int qos, bool retained = false)
    {
        app.Invoke("Publish:" + broker.Id);
        try { Contains(app, "DialogMessage", broker.Name); }
        catch
        {
            Console.WriteLine("Publish dialog probe · " + app.TextOf("BrokerState:" + broker.Id) +
                " · " + app.TextOf("Result:" + broker.Id));
            app.Capture("mqtt-dialog-probe");
            throw;
        }
        Contains(app, "DialogMessage", broker.Endpoint);
        Contains(app, "DialogMessage", broker.ClientId);
        app.SetText("PublishTopic", Echo);
        Select(app, "PublishMode", mode);
        Select(app, "PublishQos", qos.ToString());
        app.SetText("PublishText", input);
        if (retained) Toggle(app, "PublishRetain");
        else Require(((TogglePattern)app.Find("PublishRetain").GetCurrentPattern(TogglePattern.Pattern))
            .Current.ToggleState == ToggleState.Off, "Retain must default to off");
    }

    private static void Check(DesktopApp app, ConcurrentQueue<Received> received, int count, int qos, byte[] bytes)
    {
        app.Wait(() => received.Count >= count, "No independent delivery " + count);
        var seen = received.Last();
        Require(received.Count == count && seen.Qos == qos && seen.Topic == Echo && seen.Data.SequenceEqual(bytes),
            "Wrong target, QoS, duplicate or bytes on the wire");
    }

    public static async Task Targets(string executable)
    {
        await using var server = await StartAsync();
        using var app = new DesktopApp(executable);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        var profile = Profile(server) with { Name = "Đèn · 👩‍🔧 ⚙️", ClientId = "Pump-⚙️-می‌سنجد" };
        var store = new WorkspaceStore(app.Root);
        store.Save(new() { Brokers = [profile] });
        app.Open();
        app.Invoke("Open:A");
        app.Invoke("BrokerSettings");
        Require(Value(app.Find("BrokerClient")) == profile.ClientId && Value(app.Find("BrokerName")) == profile.Name,
            "Unicode configuration lost in editor");
        app.SetText("BrokerName", profile.Name + " A");
        app.Invoke("Accept");
        app.WaitGone("Modal");
        Save(app);
        var persisted = store.Load().Brokers.Single();
        Require(persisted.Name == profile.Name + " A" && persisted.ClientId == profile.ClientId,
            "Unicode name or client ID changed");
        app.Invoke("Connect:A");
        Contains(app, "DialogMessage", PayloadCodec.Exact(profile.ClientId));
        Contains(app, "DialogMessage", PayloadCodec.Exact(persisted.Name));
        app.Invoke("Accept");
        app.WaitGone("Modal");
        app.RequireName("BrokerState:A", "Connected");
        Require(server.Connections.Single().Id == profile.ClientId, "UTF-8 client ID changed on CONNECT");
        Subscribe(app, "A", "lab/#");
        using var source = await server.Peer("fixture", V5, token);
        foreach (var (topic, exact) in new[]
        {
            ("lab/\u200Bspeed", @"lab/\u200Bspeed"),
            (@"lab/\u200Bspeed", @"lab/\\u200Bspeed"),
            ("lab/Động cơ", @"lab/\u0110\u1ED9ng\u0020c\u01A1")
        })
        {
            await Send(source, topic, "v"u8.ToArray(), 1, false, token);
            Select(app, "Topics:A", topic);
            ExpectPayload(app, "A", "v");
            app.Invoke("Publish:A");
            Contains(app, "DialogMessage", PayloadCodec.Exact(profile.ClientId));
            app.RequireName("ExactTopic", exact);
            Require(Value(app.Find("PublishTopic")) == topic, "Topic changed during selection");
            app.SetText("PublishTopic", "lab/speed");
            app.RequireName("ExactTopic", "lab/speed");
            app.SetText("PublishTopic", topic);
            app.RequireName("ExactTopic", exact);
            Toggle(app, "PublishRetain");
            app.Invoke("Accept");
            Contains(app, "DialogMessage", "delete");
            Contains(app, "DialogMessage", exact);
            app.Invoke("Accept");
            app.WaitGone("Modal");
            app.Wait(() => server.Sends.Any(x => x.Id == profile.ClientId && x.Topic == topic && x.Retain && x.Length == 0),
                "Wrong retained deletion target");
        }
        Require(server.Sends.Count(x => x.Id == profile.ClientId) == 3, "Unexpected publish count");
        app.Close();
    }

    public static async Task Run(string executable)
    {
        await using var server = await StartAsync();
        using var app = new DesktopApp(executable);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var token = timeout.Token;
        var store = new WorkspaceStore(app.Root);
        app.Open();
        app.Invoke("ExplorerNewBroker");
        app.SetText("BrokerName", "Động cơ · A");
        app.SetText("BrokerPort", "65536");
        app.Invoke("Accept");
        Contains(app, "DialogError", "65535");
        app.SetText("BrokerPort", server.Port.ToString());
        app.SetText("BrokerClient", "CommLabMQTT");
        app.Invoke("Accept");
        app.WaitGone("Modal");
        Save(app);
        var profile = store.Load().Brokers.Single();
        var id = profile.Id;
        Require(profile.Port == server.Port && profile.Name == "Động cơ · A" && !profile.Reconnect, "New broker fields");
        app.Invoke("BrokerSettings");
        app.SetText("BrokerName", "Discarded edit");
        app.Invoke("Cancel");
        app.Invoke("DeleteBroker");
        app.Invoke("Cancel");
        app.Invoke("Connect:" + id);
        app.SetText("LoginUser", "fixture-only");
        app.Invoke("Accept");
        Contains(app, "DialogMessage", "unencrypted");
        app.Invoke("Cancel");
        Require(server.Connections.IsEmpty, "Unexpected connect");
        Connect(app, profile);
        Require(server.Subscriptions.IsEmpty, "Implicit subscribe");
        app.SetText("Filter:" + id, "lab/#/bad");
        app.Invoke("Subscribe:" + id);
        Contains(app, "Result:" + id, "level");
        Require(server.Subscriptions.IsEmpty, "Bad filter reached broker");
        Subscribe(app, id, "lab/#");
        app.Invoke("RememberFilter:" + id);
        Require(server.Subscriptions.Single() == (profile.ClientId, "lab/#", 2), "Wrong filter");
        using var peer = await server.Peer("labsource", V5, token);
        using var observer = await server.Peer("observer", V5, token);
        var seen = await Listen(observer, token);
        await Send(peer, "lab", "Parent"u8.ToArray(), 1, false, token);
        await Send(peer, "lab/motor", "Drive 1"u8.ToArray(), 1, false, token);
        await Send(peer, Speed, "1450"u8.ToArray(), 1, false, token);
        await Send(peer, "lab/motor/current", "3.6"u8.ToArray(), 0, false, token);
        const string state = "lab/motor/state";
        const string json = """{"motor":{"rpm":1450,"running":true,"faults":[]}}""";
        await Send(peer, state, Encoding.UTF8.GetBytes(json), 2, false, token);
        Select(app, "Topics:" + id, "lab");
        ExpectPayload(app, id, "Parent");
        Select(app, "Topics:" + id, state);
        ExpectPayload(app, id, json);
        app.Invoke("JSON:" + id);
        app.Wait(() => Value(app.Find("Payload:" + id)).Contains("\"rpm\": 1450"), "JSON not parsed");
        Contains(app, "Metadata:" + id, "QoS 2");
        app.SetText("TopicSearch:" + id, "SPEED");
        Select(app, "Topics:" + id, Speed);
        app.SetText("TopicSearch:" + id, "state");
        ExpectPayload(app, id, "1450");
        app.SetText("TopicSearch:" + id, "");
        await Send(peer, Speed, "1445"u8.ToArray(), 1, false, token);
        ExpectPayload(app, id, "1445");
        Select(app, "History:" + id, "#3");
        ExpectPayload(app, id, "1450");
        await Send(peer, Speed, "1440"u8.ToArray(), 1, false, token);
        Contains(app, "Counters:" + id, "RX 7 ");
        ExpectPayload(app, id, "1450");
        app.Invoke("Latest:" + id);
        ExpectPayload(app, id, "1440");
        await Send(peer, Speed, "{"u8.ToArray(), 1, false, token);
        Contains(app, "FormatError:" + id, "Invalid JSON");
        await Send(peer, Speed, [0xff, 0, 0x0e], 1, false, token);
        Contains(app, "FormatError:" + id, "Invalid UTF-8");
        app.Invoke("HEX:" + id);
        ExpectPayload(app, id, "FF 00 0E");
        const string html = "<b>Động cơ</b><script>throw()</script>";
        await Send(peer, Speed, Encoding.UTF8.GetBytes(html), 1, false, token);
        app.Invoke("Text:" + id);
        ExpectPayload(app, id, html);
        Select(app, "Topics:" + id, state);
        app.Invoke("JSON:" + id);
        app.Resize(1280, 800);
        app.RequireName("Theme", "Switch to dark theme");
        app.Capture("mqtt-light-1280");
        app.Invoke("Theme");
        app.Resize(1024, 640);
        app.RequireName("Theme", "Switch to light theme");
        app.Capture("mqtt-dark-1024");
        app.Invoke("Pause:" + id);
        app.RequireName("Pause:" + id, "Resume");
        for (int n = 0; n < MqttLimits.Events + 17; n++)
            await Send(peer, state, Encoding.UTF8.GetBytes(n.ToString()), 0, false, token);
        Contains(app, "Loss:" + id, "Backlog 2065");
        Require(Value(app.Find("Payload:" + id)).Contains("1450"), "Pause advanced inspector");
        app.Invoke("Pause:" + id);
        ExpectPayload(app, id, "2064");
        Contains(app, "Loss:" + id, "Gap 17 ");
        app.Invoke("ClearHistory:" + id);
        Contains(app, "Counters:" + id, "0 topics");
        app.Invoke("Unsubscribe:" + id);
        Contains(app, "Result:" + id, "UNSUBACK");
        app.Invoke("Close:" + id);
        app.WaitGone("View:" + id);
        app.RequireName("BrokerStatus", "MQTT   1/1 online");
        Contains(app, "WelcomeHint", "running");
        app.Invoke("Open:" + id);
        app.RequireName("BrokerState:" + id, "Connected");
        await PublishChecks(app, server, profile, seen, token);
        app.Invoke("Disconnect:" + id);
        app.RequireName("BrokerState:" + id, "Disconnected");
        Save(app);
        app.Close();
        Require(server.Sends.Count(x => x.Id == profile.ClientId) == 4, "Unexpected publishes");
        Require(store.Load().Brokers.Single().Filters.Single() == new Subscription("lab/#", 2), "Saved filter lost");
        app.Open();
        app.RequireName("BrokerState:" + id, "Disconnected");
        Require(server.Connections.Count(x => x.Id == profile.ClientId) == 1, "Automatic reconnect on startup");
        app.Invoke("DeleteBroker");
        app.Invoke("Accept");
        app.WaitGone("Modal");
        Save(app);
        app.Close();
        Require(!store.Load().Brokers.Any(), "Broker delete was not saved");
    }

    private static async Task PublishChecks(DesktopApp app, MqttBroker server, BrokerProfile profile,
        ConcurrentQueue<Received> seen, CancellationToken token)
    {
        string id = profile.Id;
        void Result(string message) => Contains(app, "Result:" + id, message);
        void Submit(string message)
        {
            app.Invoke("Accept");
            app.WaitGone("Modal");
            Result(message);
        }
        Prepare(app, profile, "FF0", "HEX", 0);
        app.Invoke("Accept");
        Contains(app, "DialogError", "HEX");
        app.Invoke("Cancel");
        Prepare(app, profile, "discard", "Text", 1);
        app.Invoke("Cancel");
        Require(seen.IsEmpty && server.Sends.All(x => x.Id != profile.ClientId), "Cancelled publish");
        Prepare(app, profile, "Nhiệt · 🔧", "Text", 0);
        Submit("without broker acknowledgement");
        Check(app, seen, 1, 0, "Nhiệt · 🔧"u8.ToArray());
        const string payload = """{"n": 12, "mode":"manual"}""";
        Prepare(app, profile, payload, "JSON", 1);
        Submit("PUBACK");
        Check(app, seen, 2, 1, Encoding.UTF8.GetBytes(payload));
        Prepare(app, profile, "FF 00 42", "HEX", 2, true);
        Submit("PUBCOMP");
        Check(app, seen, 3, 2, [0xff, 0, 0x42]);
        foreach (bool confirm in new[] { false, true })
        {
            Prepare(app, profile, "", "Text", 1, true);
            app.Invoke("Accept");
            Contains(app, "DialogMessage", "delete");
            Contains(app, "DialogMessage", Echo);
            Contains(app, "DialogMessage", profile.Endpoint);
            if (!confirm)
            {
                app.Invoke("Cancel");
                using var late = await server.Peer("late", V5, token);
                var retained = await Listen(late, token);
                Check(app, retained, 1, 2, [0xff, 0, 0x42]);
                Require(retained.Single().Retain && seen.Count == 3, "Retained state changed after cancel");
            }
            else
            {
                Submit("PUBACK");
                Check(app, seen, 4, 1, []);
                using var late = await server.Peer("afterdelete", V5, token);
                var after = await Listen(late, token);
                // Order a live marker after the subscription to detect any stale retained delivery.
                await Send(late, Echo, [0x7b], 1, false, token);
                Check(app, after, 1, 1, [0x7b]);
                Require(!after.Single().Retain, "Retained deletion failed");
            }
        }
        Require(server.Sends.Where(x => x.Id == profile.ClientId).Select(x => (x.Topic, x.Qos, x.Retain))
            .SequenceEqual([(Echo, 0, false), (Echo, 1, false), (Echo, 2, true), (Echo, 1, true)]), "Publish wire oracle");
        Console.WriteLine("Independent subscriber · Text/Q0, JSON/Q1, binary/Q2 retained, empty/Q1 delete · cancel unchanged");
    }

    public static async Task Reconnect(string executable)
    {
        await using var broker = await StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        using var app = new DesktopApp(executable);
        var plant = Profile(broker) with { Reconnect = true, Filters = [new("lab/#", 1)] };
        new WorkspaceStore(app.Root).Save(new() { Brokers = [plant] });
        app.Open();
        Connect(app, plant);
        Require(broker.Subscriptions.IsEmpty, "Saved filter was applied without an explicit command");
        Subscribe(app, plant.Id, "lab/+/speed");
        using var source = await broker.Peer("external", V5, ct);
        await Send(source, Speed, "1310"u8.ToArray(), 1, false, ct);
        Select(app, "Topics:A", Speed);
        ExpectPayload(app, "A", "1310");
        Select(app, "Topics:A", "lab");
        ExpectPayload(app, "A", "");
        app.Invoke("Publish:A");
        Require(Value(app.Find("PublishTopic")) == "", "A grouping node retained the previous destination");
        app.Invoke("Cancel");
        Select(app, "Topics:A", Speed);
        ExpectPayload(app, "A", "1310");
        Prepare(app, plant, "", "Text", 1, true);
        app.Invoke("Accept");
        Contains(app, "DialogMessage", "delete");
        await broker.Server.DisconnectClientAsync(plant.ClientId, new MqttServerClientDisconnectOptionsBuilder()
            .WithReasonCode(MqttDisconnectReasonCode.ServerShuttingDown).Build());
        app.Wait(() => broker.Subscriptions.Count >= 2, "No automatic restoration");
        app.RequireName("BrokerState:A", "Connected");
        app.RequireName("Latest:A", "Previous session");
        ExpectPayload(app, "A", "1310");
        app.Invoke("Accept");
        app.WaitGone("Modal");
        Contains(app, "Result:A", "connection changed");
        Require(broker.Sends.All(x => x.Id != plant.ClientId), "Deletion crossed a reconnect");
        await Send(source, Speed, [], 1, false, ct);
        Contains(app, "FormatError:A", "Empty payload");
        app.RequireName("Latest:A", "Latest");
        await Send(source, Speed, new byte[MqttLimits.PayloadBytes + 1], 1, false, ct);
        Contains(app, "FormatError:A", "not stored");
        Contains(app, "Loss:A", "Oversize 1");
        var bytes = Encoding.UTF8.GetBytes(new string('A', PayloadCodec.PageBytes - 1) + "🔧Z");
        await Send(source, Speed, bytes, 1, false, ct);
        ExpectPayload(app, "A", new string('A', PayloadCodec.PageBytes - 1) + "🔧");
        app.Invoke("Next:A");
        ExpectPayload(app, "A", "Z");
        app.Invoke("HEX:A");
        app.Invoke("Next:A");
        ExpectPayload(app, "A", "9F 94 A7 5A");
        app.Invoke("Disconnect:A");
        app.RequireName("BrokerState:A", "Disconnected");
        app.Invoke("BrokerSettings");
        app.SetText("BrokerName", "Revised plant");
        app.Invoke("Accept");
        app.WaitGone("Modal");
        Contains(app, "Counters:A", "0 topics");
        Save(app);
        app.Close();
        app.Open();
        app.RequireName("BrokerState:A", "Disconnected");
        app.RequireName("Tab:A", "Revised plant");
        Require(broker.Connections.Count(x => x.Id == plant.ClientId) == 2 &&
            broker.Subscriptions.Count == 2 && broker.Sends.All(x => x.Id != plant.ClientId), "Replay after disconnect");
        app.Close();
        Console.WriteLine("Reconnect during retained confirmation · no replay · latest/previous · empty/oversize · paging · offline edit");
    }

    public static async Task CrossProtocol(string executable, bool packaged = false)
    {
        await using var plc = new ModbusSimulator();
        await using var a = await StartAsync();
        await using var b = await StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var token = timeout.Token;
        using var app = new DesktopApp(executable);
        var station = WorkspaceSmoke.Station(plc.Port);
        station.WatchTables[0].Registers[1].Value = "999";
        var plant = Profile(a);
        var bench = Profile(b, "B") with { Version = "3.1.1" };
        var store = new WorkspaceStore(app.Root);
        store.Save(new() { Profiles = [station], Brokers = [plant, bench] });
        app.Open();
        if (packaged) PackageChecks.CheckModules(app.Process, executable);
        app.Resize(1280, 800);
        Require(plc.Connections == 0 && a.Connections.IsEmpty && b.Connections.IsEmpty, "Startup network");
        app.Invoke("Start");
        app.RequireName("PlcStatus", "Connected");
        Expect(app, 1, 0, "Line_Speed");
        Expect(app, 1, 1, "40001");
        Expect(app, 1, 3, "1450");
        Expect(app, 1, 4, "Good");
        app.Invoke("Open:A");
        app.Invoke("SplitRight");
        app.RequireSideBySide("View:plc:drive", "View:A");
        Connect(app, plant, "lab/+/speed");
        using var source = await a.Peer("source", V5, token);
        using var observer = await a.Peer("echo", V5, token);
        var echo = await Listen(observer, token);
        await Send(source, Speed, "1450"u8.ToArray(), 1, false, token);
        Select(app, "Topics:A", Speed);
        ExpectPayload(app, "A", "1450");
        app.Capture("cross-light-1280");
        await Send(source, Speed, "145.0"u8.ToArray(), 1, false, token);
        ExpectPayload(app, "A", "145.0");
        Expect(app, 1, 3, "1450");
        Prepare(app, plant, "verified · 🔧", "Text", 1);
        app.Invoke("Accept");
        app.WaitGone("Modal");
        Check(app, echo, 1, 1, "verified · 🔧"u8.ToArray());
        Contains(app, "Result:A", "PUBACK");
        app.Invoke("Open:B");
        Connect(app, bench, "lab/+/speed");
        using var second = await b.Peer("second", V5, token);
        await Send(second, Speed, "725"u8.ToArray(), 2, false, token);
        Select(app, "Topics:B", Speed);
        ExpectPayload(app, "B", "725");
        app.Invoke("Other");
        app.RequireSideBySide("View:B", "View:A");
        ExpectPayload(app, "A", "145.0");
        app.Invoke("Pause:B");
        await Send(second, Speed, "700"u8.ToArray(), 1, false, token);
        Contains(app, "Loss:B", "Backlog 1");
        ExpectPayload(app, "B", "725");
        app.Invoke("Theme");
        app.Resize(1024, 640);
        foreach (var key in new[] { "A", "B" })
        {
            Require(app.Bounds("Endpoint:" + key).Width * 96 / app.Dpi >= 175, "Narrow view clipped the MQTT endpoint");
            Require(app.Bounds("Metadata:" + key).Height * 96 / app.Dpi >= 28, "Narrow metadata needs two lines");
        }
        Contains(app, "Counters:B", "Paused");
        app.Capture("two-brokers-dark-1024");
        app.Invoke("Close:B");
        app.RequireSideBySide("View:plc:drive", "View:A");
        var watch = Stopwatch.StartNew();
        plc.Words[0] = 1400;
        Expect(app, 1, 3, "1400");
        Console.WriteLine($"PLC update during broker 2 pause {watch.ElapsedMilliseconds} ms");
        app.Capture("cross-dark-1024");
        Prepare(app, plant, "", "Text", 1, true);
        app.Invoke("Accept");
        Contains(app, "DialogMessage", "delete");
        await a.DisposeAsync();
        app.RequireName("BrokerState:A", "Faulted");
        app.Invoke("Accept");
        app.WaitGone("Modal");
        Require(a.Sends.Count(x => x.Id == plant.ClientId) == 1 && echo.Count == 1, "Stale publish got through");
        plc.Words[0] = 1360;
        Expect(app, 1, 3, "1360");
        Expect(app, 1, 4, "Good");
        app.Invoke("Open:B");
        app.RequireName("BrokerState:B", "Connected");
        app.RequireName("Pause:B", "Resume");
        app.Invoke("Pause:B");
        ExpectPayload(app, "B", "700");
        app.Invoke("Stop");
        app.RequireName("PlcStatus", "Offline");
        app.Invoke("Tab:plc:drive");
        Expect(app, 1, 3, "1360");
        Expect(app, 1, 4, "N/A");
        app.Invoke("Tab:B");
        await Send(second, Speed, "690"u8.ToArray(), 1, false, token);
        ExpectPayload(app, "B", "690");
        Require(b.Sends.All(x => x.Id != bench.ClientId) && b.Connections.Count(x => x.Id == bench.ClientId) == 1,
            "Broker B got a command or reconnect");
        app.Invoke("Tab:plc:drive");
        app.Invoke("Start");
        app.RequireName("PlcStatus", "Connected");
        Expect(app, 1, 4, "Good");
        plc.DropReadReply = true;
        app.RequireName("PlcStatus", "Offline");
        Expect(app, 1, 4, "N/A");
        await Send(second, Speed, "680"u8.ToArray(), 1, false, token);
        ExpectPayload(app, "B", "680");
        using var reader = await b.Peer("benchEcho", V5, token);
        var received = await Listen(reader, token);
        Prepare(app, bench, "still online", "Text", 1);
        app.Invoke("Accept");
        app.WaitGone("Modal");
        Check(app, received, 1, 1, "still online"u8.ToArray());
        Contains(app, "Result:B", "PUBACK");
        Require(b.Sends.Count(x => x.Id == bench.ClientId) == 1, "Unexpected command count on B after PLC loss");
        Console.WriteLine("PLC connection dropped · MQTT 3.1.1 continued receiving and publishing");
        app.Invoke("Close:B");
        app.Invoke("Open:plc:drive");
        app.RequireSideBySide("View:plc:drive", "View:A");
        Save(app);
        app.Close();
        app.Open();
        if (packaged) PackageChecks.CheckModules(app.Process, executable);
        app.RequireSideBySide("View:plc:drive", "View:A");
        app.RequireName("PlcStatus", "Offline");
        app.RequireName("BrokerState:A", "Disconnected");
        app.Invoke("Open:B");
        app.RequireName("BrokerState:B", "Disconnected");
        Require(b.Connections.Count(x => x.Id == bench.ClientId) == 1 && plc.Connections == 2 && plc.Writes.IsEmpty, "Reconnect or PLC write");
        app.NoSockets();
        app.Close();
        Console.WriteLine("Line_Speed 40001 1450 · MQTT 1450 → 145.0 · exact independent echo · broker loss · PLC Stop N/A · split offline");
    }
}
