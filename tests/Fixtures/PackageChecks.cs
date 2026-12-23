using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CommLab.Fixtures;

internal sealed record PackageFile(string Path, long Length, string Sha256);
internal sealed record PackageManifest(string Product, string Version, string Rid, string Commit,
    [property: JsonRequired] bool Pilot, PackageFile[] Files, PackageFile Setup, PackageFile Zip);

// Verification runs in the test harness. The installed desktop does not depend on Git or this manifest.
internal static class PackageChecks
{
    internal const string Product = "DBI.CommLab", Version = "2.0.0", Rid = "win-x64", Runtime = "10.0.16";
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidDataException(detail);
    }

    public static void CheckVersion(string? product, string? version, string revision)
    {
        Require(product == Product && version == Version + "+" + revision && revision.Length == 40 &&
            revision.All(char.IsAsciiHexDigit), $"Wrong product, version or revision {product} {version}.");
    }

    public static void CheckRuntime(string root)
    {
        using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, Product + ".runtimeconfig.json")));
        var options = config.RootElement.GetProperty("runtimeOptions");
        Require(options.GetProperty("tfm").GetString() == "net10.0" && !options.TryGetProperty("framework", out _) &&
            !options.TryGetProperty("frameworks", out _) && options.TryGetProperty("includedFrameworks", out _),
            "Expected self-contained .NET 10.");
        var packs = options.GetProperty("includedFrameworks").EnumerateArray().ToArray();
        foreach (var name in new[] { "Microsoft.NETCore.App", "Microsoft.WindowsDesktop.App" })
            Require(packs.Count(x => x.GetProperty("name").GetString() == name &&
                x.GetProperty("version").GetString() == Runtime) == 1, $"Expected {name} {Runtime}.");
    }

    private static Dictionary<string, PackageFile> Index(PackageFile[] files)
    {
        var index = new Dictionary<string, PackageFile>(Paths);
        foreach (var file in files)
        {
            Require(file.Path.Split('/').All(part => part is not ("" or "." or "..") &&
                part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0) && index.TryAdd(file.Path, file),
                "Unsafe or duplicate manifest name " + file.Path);
        }
        Require(index.Count > 0, "Empty package.");
        return index;
    }

    private static void CheckDigest(Stream stream, long length, PackageFile file)
    {
        Require(length == file.Length && Convert.ToHexString(SHA256.HashData(stream)) == file.Sha256,
            "Size or SHA-256 mismatch for " + file.Path);
    }

    private static void CheckFile(string path, PackageFile file)
    {
        using var stream = File.OpenRead(path);
        CheckDigest(stream, stream.Length, file);
    }

    public static void CompareFiles(string root, PackageFile[] files, bool installed = false)
    {
        var remaining = Index(files);
        void Walk(string dir)
        {
            Require(!File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint), "Unexpected directory link.");
            foreach (var path in Directory.EnumerateFileSystemEntries(dir))
            {
                var flags = File.GetAttributes(path);
                Require(!flags.HasFlag(FileAttributes.ReparsePoint), "Unexpected file link.");
                if (flags.HasFlag(FileAttributes.Directory)) { Walk(path); continue; }
                string name = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (installed && name is "Uninstall.exe" or "build.id") continue;
                if (!remaining.Remove(name, out var expected)) throw new InvalidDataException("Extra file " + name);
                CheckFile(path, expected);
            }
        }
        Walk(root);
        Require(remaining.Count == 0, "Missing files " + string.Join(", ", remaining.Keys.Take(3)));
    }

    public static void CompareZip(string path, PackageFile[] files)
    {
        var remaining = Index(files);
        using var zip = ZipFile.OpenRead(path);
        foreach (var entry in zip.Entries)
        {
            if (!remaining.Remove(entry.FullName, out var expected))
                throw new InvalidDataException("Unexpected ZIP entry " + entry.FullName);
            using var data = entry.Open();
            CheckDigest(data, entry.Length, expected);
        }
        Require(remaining.Count == 0, "ZIP contents incomplete.");
    }

    public static void CheckDesktop(string executable, string commit)
    {
        var root = Path.GetDirectoryName(executable)!;
        Require(Path.GetFileName(executable) == Product + ".exe", "Expected DBI.CommLab.exe.");
        foreach (var name in new[] { Product + ".exe", Product + ".dll" })
        {
            var path = Path.Combine(root, name);
            var info = FileVersionInfo.GetVersionInfo(path);
            CheckVersion(info.ProductName, info.ProductVersion, commit);
            using var pe = new PEReader(File.OpenRead(path));
            Require(pe.PEHeaders.CoffHeader.Machine == Machine.Amd64, "Expected Windows x64 " + name);
        }
        CheckRuntime(root);
        using var deps = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, Product + ".deps.json")));
        Require(deps.RootElement.GetProperty("runtimeTarget").GetProperty("name").GetString() ==
            ".NETCoreApp,Version=v10.0/win-x64", "Wrong runtime target.");
        foreach (var name in new[] { "coreclr.dll", "hostfxr.dll", "hostpolicy.dll", "PresentationFramework.dll",
            "PresentationFramework.Fluent.dll", "e_sqlite3.dll", "Microsoft.Data.Sqlite.dll", "MQTTnet.dll",
            "DBI.Drivers.Delta.PLC.dll", "DBI.Drivers.Modbus.dll", "Sharp7.dll", "McpXLib.dll" })
            Require(File.Exists(Path.Combine(root, name)), "Missing runtime or driver " + name);
    }

    public static PackageManifest Verify(string executable, string manifestPath, bool pilot, bool installed = false)
    {
        var artifacts = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
        var manifest = JsonSerializer.Deserialize<PackageManifest>(File.ReadAllBytes(manifestPath))
            ?? throw new InvalidDataException("No manifest.");
        string harness = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
            .InformationalVersion;
        Require(manifest.Product == Product && manifest.Version == Version && manifest.Rid == Rid &&
            manifest.Pilot == pilot && harness.EndsWith("+" + manifest.Commit, StringComparison.Ordinal),
            "Package identity, pilot flag or commit differs from the harness.");
        var root = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        if (!installed) Require(Paths.Equals(root, Path.Combine(artifacts, "publish")), "Expected the publish directory.");
        Require(manifest.Setup.Path == $"{Product}-Setup-{Version}-{Rid}.exe" &&
            manifest.Zip.Path == $"{Product}-{Version}-{Rid}.zip", "Wrong archive names.");
        foreach (var item in new[] { manifest.Setup, manifest.Zip })
            CheckFile(Path.Combine(artifacts, item.Path), item);
        var setup = FileVersionInfo.GetVersionInfo(Path.Combine(artifacts, manifest.Setup.Path));
        Require(setup.ProductName == Product && setup.ProductVersion == Version, "Installer identity mismatch.");
        CompareFiles(root, manifest.Files, installed);
        CheckDesktop(executable, manifest.Commit);
        Require(!manifest.Files.Any(f => Path.GetFileName(f.Path).ToLowerInvariant() is
            "electron.exe" or "chrome_elf.dll" or "backend.exe" or "app.asar" or "node.exe" or "mqttnet.server.dll"),
            "Unexpected legacy runtime or test broker.");
        CompareZip(Path.Combine(artifacts, manifest.Zip.Path), manifest.Files);
        Console.WriteLine($"SHA-256 verified · {manifest.Files.Length} files · {manifest.Commit} · pilot {manifest.Pilot}");
        return manifest;
    }

    public static void CheckModules(Process process, string executable)
    {
        process.Refresh();
        Require(Paths.Equals(process.MainModule?.FileName, executable), "The wrong binary was started.");
        var root = Path.GetDirectoryName(executable)!;
        var modules = process.Modules.Cast<ProcessModule>().ToArray();
        foreach (var name in new[] { "coreclr.dll", "hostfxr.dll", "hostpolicy.dll", "PresentationFramework.dll" })
            Require(modules.Any(m => Paths.Equals(m.FileName, Path.Combine(root, name))),
                $"Expected a local {name} in the desktop process.");
        Console.WriteLine($"Verified app-local WPF and .NET runtime · PID {process.Id}");
    }
}
