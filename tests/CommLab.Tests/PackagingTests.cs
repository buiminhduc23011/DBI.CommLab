using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CommLab.Fixtures;

namespace CommLab.Tests;

public sealed class PackagingTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("CommLab-Gói-");
    private string Root => _temp.FullName;
    private static readonly string[] Names = ["app.dll", "vi/app.resources.dll"];
    private static PackageFile Entry(string name) => new(name, name.Length,
        Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(name))));
    private static PackageFile[] Files => Names.Select(Entry).ToArray();

    private void WriteFiles()
    {
        foreach (var name in Names)
        {
            var path = Path.Combine(Root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, name);
        }
    }

    [Theory]
    [InlineData("extra")]
    [InlineData("missing")]
    [InlineData("mutated")]
    [InlineData("duplicate")]
    [InlineData("parent")]
    [InlineData("empty")]
    public void DirectoryAndManifestMustMatchExactly(string damage)
    {
        WriteFiles();
        var manifest = Files;
        PackageChecks.CompareFiles(Root, manifest);
        switch (damage)
        {
            case "extra": File.WriteAllBytes(Path.Combine(Root, "unexpected.dll"), []); break;
            case "missing": File.Delete(Path.Combine(Root, Names[1])); break;
            case "mutated": File.WriteAllText(Path.Combine(Root, Names[0]), "APP.dll"); break;
            case "duplicate": manifest = [.. manifest, Entry("APP.dll")]; break;
            case "parent": manifest[1] = Entry("../app.resources.dll"); break;
            case "empty": manifest = []; break;
        }
        Assert.Throws<InvalidDataException>(() => PackageChecks.CompareFiles(Root, manifest));
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("extra")]
    [InlineData("mutated")]
    public void ZipMustActuallyContainPublishedBytes(string damage)
    {
        WriteFiles();
        var path = Path.Combine(Root, "check.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            foreach (var name in Names) zip.CreateEntryFromFile(Path.Combine(Root, name), name);
        PackageChecks.CompareZip(path, Files);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            if (damage == "mutated") zip.GetEntry(Names[1])!.Delete();
            var entry = zip.CreateEntry(damage == "extra" ? "../extra.dll" : Names[1]);
            using var body = entry.Open();
            body.Write(Encoding.ASCII.GetBytes(Names[1].ToUpperInvariant()));
        }
        Assert.Throws<InvalidDataException>(() => PackageChecks.CompareZip(path, Files));
    }

    [Theory]
    [InlineData("10.0.12", true)]
    [InlineData("10.0.16", false)]
    [InlineData("8.0.34", true)]
    public void BothRuntimePacksAreLocalAndServiced(string version, bool local)
    {
        void Write(string patch, bool included)
        {
            var packs = new[] { new { name = "Microsoft.NETCore.App", version = "10.0.16" },
                new { name = "Microsoft.WindowsDesktop.App", version = patch } };
            var runtime = new Dictionary<string, object> {
                ["tfm"] = "net10.0", [included ? "includedFrameworks" : "frameworks"] = packs };
            File.WriteAllText(Path.Combine(Root, "DBI.CommLab.runtimeconfig.json"),
                JsonSerializer.Serialize(new { runtimeOptions = runtime }));
        }
        Write("10.0.16", true);
        PackageChecks.CheckRuntime(Root);
        Write(version, local);
        Assert.Throws<InvalidDataException>(() => PackageChecks.CheckRuntime(Root));
    }

    [Fact]
    public void RejectWrongTitleVersionOrRevision()
    {
        var revision = new string('a', 40);
        PackageChecks.CheckVersion("DBI.CommLab", "2.0.0+" + revision, revision);
        Assert.Throws<InvalidDataException>(() => PackageChecks.CheckVersion("CommTest", "2.0.0+" + revision, revision));
        Assert.Throws<InvalidDataException>(() => PackageChecks.CheckVersion("DBI.CommLab", "1.0.10+" + revision, revision));
        Assert.Throws<InvalidDataException>(() => PackageChecks.CheckVersion("DBI.CommLab", "2.0.0+" + revision, new string('b', 40)));
    }

    public void Dispose() => _temp.Delete(true);
}
