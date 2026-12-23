using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DBI.CommLab.Mqtt;

namespace DBI.CommLab.UI;

internal static class BrokerDialogs
{
    public static BrokerProfile? Edit(Window owner, BrokerProfile? original, List<BrokerProfile> existing)
    {
        var before = original ?? new BrokerProfile { Name = $"Broker {existing.Count + 1}" };
        var dialog = new Dialog(owner, original == null ? "New broker" : "Broker settings",
            "Profiles open offline. Enter credentials only when you connect.", "Apply");
        var name = dialog.Input("Name", "BrokerName", before.Name, true);
        var host = dialog.Input("Host or IP", "BrokerHost", before.Host);
        var port = dialog.Input("Port", "BrokerPort", before.Port.ToString(CultureInfo.InvariantCulture));
        var client = dialog.Input("Client ID", "BrokerClient", before.ClientId);
        var version = dialog.Field("MQTT version", "BrokerVersion",
            new ComboBox { ItemsSource = new[] { "5.0", "3.1.1" }, SelectedItem = before.Version });
        var tls = new CheckBox { Content = "Use TLS and verify server certificate", IsChecked = before.Tls }.Id("BrokerTls");
        var retry = new CheckBox { Content = "Reconnect after a dropped session", IsChecked = before.Reconnect }.Id("BrokerRetry");
        dialog.Fields.Children.Add(tls);
        dialog.Fields.Children.Add(retry);
        BrokerProfile? next = null;
        dialog.Validate = () =>
        {
            if (!int.TryParse(port.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int number))
                return "Port must be 1 to 65535.";
            next = before with
            {
                Name = name.Text, Host = host.Text.Trim(), Port = number, Version = (string)version.SelectedItem,
                ClientId = client.Text, Tls = tls.IsChecked == true, Reconnect = retry.IsChecked == true
            };
            if (next.Error != null) return next.Error;
            return existing.Any(b => b.Id != before.Id && b.ClientId == next.ClientId)
                ? "Choose a unique MQTT client ID." : null;
        };
        return dialog.ShowDialog() == true ? next : null;
    }

    internal static string Target(BrokerProfile broker)
    {
        // Display escaping is not a validation rule. A joiner can be part of a
        // real client ID, which must match the CONNECT packet byte for byte.
        var readable = PayloadCodec.Visible($"{broker.Name} · {broker.Endpoint} · {broker.ClientId}", true);
        var name = PayloadCodec.Exact(broker.Name);
        var host = PayloadCodec.Exact(broker.Host);
        var client = PayloadCodec.Exact(broker.ClientId);
        if (broker.Name.Any(c => c is < ' ' or > '~' or '\\') || broker.Name.Trim() != broker.Name ||
            client != broker.ClientId || host != broker.Host)
            readable += $"\nExact name  {name}\nHost  {host}\nClient ID  {client}";
        return readable;
    }

    public static Task<MqttResult>? Connect(Window owner, BrokerProfile broker, MqttSession session)
    {
        var login = new Dialog(owner, "Connect to broker", Target(broker) +
            "\n\nCredentials are optional. They are kept only for this session." +
            (broker.Reconnect ? "\nReconnect after a lost connection is on." : ""), "Connect");
        var user = login.Input("Username", "LoginUser");
        var password = login.Field("Password", "LoginPassword", new PasswordBox());
        try
        {
            if (login.ShowDialog() != true) return null;
            using var secure = password.SecurePassword;
            bool plain = !broker.Tls && (user.Text.Length != 0 || secure.Length != 0);
            if (plain && !Dialog.Confirm(owner, "Credentials over TCP",
                "Send credentials over an unencrypted connection?\n\n" + Target(broker) +
                "\n\nUse TLS to protect your login details.", "Send credentials")) return null;
            var secret = password.Password;
            return session.ConnectAsync(CancellationToken.None, user.Text.Length > 0 ? user.Text : null,
                secret.Length > 0 ? secret : null, plain);
        }
        finally { password.Clear(); user.Clear(); }
    }

    public static Task<MqttResult>? Publish(Window owner, BrokerProfile broker, MqttSession session, string? topic)
    {
        var generation = session.Status.Generation;
        var dialog = new Dialog(owner, "Publish message", Target(broker), "Publish", width: 540);
        var destination = dialog.Input("Topic", "PublishTopic", topic != null && !topic.Any(char.IsControl) ? topic : "", true);
        var exact = Controls.Text(PayloadCodec.Exact(destination.Text), "Ink", 13).Id("ExactTopic");
        exact.FontFamily = new FontFamily("Consolas");
        exact.TextWrapping = TextWrapping.Wrap;
        dialog.Fields.Children.Add(Controls.Text("Exact topic · escaped", "Muted", 12));
        dialog.Fields.Children.Add(new ScrollViewer
        {
            Content = exact, MaxHeight = 80, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });
        destination.TextChanged += (_, _) => exact.Text = PayloadCodec.Exact(destination.Text);
        var format = dialog.Field("Format", "PublishMode",
            new ComboBox { ItemsSource = Enum.GetNames<PayloadMode>(), SelectedIndex = 0 });
        var input = dialog.Field("Payload", "PublishText", new TextBox
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Height = 134, FontFamily = new FontFamily("Consolas"), FontStyle = FontStyles.Normal
        });
        var qos = dialog.Field("QoS", "PublishQos", new ComboBox { ItemsSource = new[] { "0", "1", "2" }, SelectedIndex = 0 });
        var retain = new CheckBox { Content = "Retain on broker", IsChecked = false }.Id("PublishRetain");
        dialog.Fields.Children.Add(retain);
        PublishDraft Draft() => new(destination.Text, input.Text, (PayloadMode)format.SelectedIndex, qos.SelectedIndex, retain.IsChecked == true);
        PublishRequest? request = null;
        dialog.Validate = () =>
        {
            if (destination.Text.Any(char.IsControl))
                return "Remove control characters from the destination.";
            try
            {
                request = PublishRequest.Prepare(session, broker, Draft());
                if (session.Status.Generation != generation) return MqttResult.Stale.Message;
                return null;
            }
            catch (ArgumentException e) { return e.Message; }
        };
        if (dialog.ShowDialog() != true || request == null) return null;
        var confirm = request.DeletesRetained;
        if (confirm && !Dialog.Confirm(owner, "Delete retained message",
                $"This empty payload will delete the retained message.\n\n{Target(broker)}\n\nExact topic  “{PayloadCodec.Exact(destination.Text)}”\nQoS {qos.SelectedIndex} · Retain · 0 B",
                "Delete retained")) return null;
        return request.SendAsync(session, broker, Draft(), confirm, CancellationToken.None);
    }
}
