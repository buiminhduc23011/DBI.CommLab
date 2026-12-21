using System.IO;
using System.Text.Json;
using DBI.CommLab.Workspace;

namespace DBI.CommLab.Storage;

public sealed record LayoutRead(WorkspaceLayout Layout, string? Warning = null, bool Damaged = false);

public sealed partial class WorkspaceStore
{
    private string LayoutPath => Path.Combine(Root, "layout.json");

    private static WorkspaceLayout ParseLayout(byte[] bytes)
    {
        var layout = JsonSerializer.Deserialize<WorkspaceLayout>(bytes, Json)
            ?? throw new InvalidDataException("Missing layout.");
        layout.Validate();
        layout.Revision = Digest(bytes);
        return layout;
    }

    public LayoutRead LoadLayout(WorkspaceDocument data, Func<string, bool>? brokerExists = null)
    {
        byte[]? original = null;
        try
        {
            original = File.ReadAllBytes(LayoutPath);
            var layout = ParseLayout(original);
            var missing = layout.Reconcile(data, brokerExists);
            return new(layout, missing ? "Skipped unavailable views. Reopen them from Explorer or reset layout." : null);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(WorkspaceLayout.Default(data));
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            var layout = WorkspaceLayout.Default(data);
            if (original == null) return new(layout,
                "Cannot access layout. Reopen after restoring file access. No layout changes will be saved. " + ex.Message, true);
            layout.DamagedRevision = Digest(original);
            return new(layout,
                "Cannot read layout. Original preserved. Use View → Reset layout to save changes. " + ex.Message, true);
        }
    }

    public void SaveLayout(WorkspaceLayout layout, bool reset = false)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(layout, Json);
        var revision = ParseLayout(bytes).Revision!;
        using var writer = AcquireWriter();
        if (File.Exists(LayoutPath))
        {
            var original = File.ReadAllBytes(LayoutPath);
            var old = Digest(original);
            if (old != (reset ? layout.DamagedRevision : layout.Revision))
                throw new IOException("Layout changed on disk. Reopen before saving layout.");
            if (old == revision) return;
            var backup = Path.Combine(Root, reset ? $"layout.damaged-{Guid.NewGuid():N}.json" : "layout.previous.json");
            ReplaceVerified(LayoutPath, backup, bytes, old);
        }
        else
        {
            if (layout.Revision != null || reset) throw new IOException("Layout was removed by another process.");
            var temp = Path.Combine(Root, $"layout-{Guid.NewGuid():N}.tmp");
            try
            {
                WriteNew(temp, bytes);
                File.Move(temp, LayoutPath);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        layout.Revision = revision;
        layout.DamagedRevision = null;
    }
}
