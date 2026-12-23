using System.Xml.Linq;
using System.Windows.Media.Imaging;

namespace CommLab.Tests;

public sealed class PlcAppearanceTests
{
    private static string Root => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../desktop/DBI.CommLab"));

    [Fact]
    public void NumbersUseRegularUprightMonospaceAcrossThemes()
    {
        var theme = XDocument.Load(Path.Combine(Root, "UI/Styles.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var number = theme.Root!.Elements().Single(element => element.Attribute(x + "Key")?.Value == "Numeric");
        Assert.Equal("Consolas", number.Value);
        var style = theme.Root.Elements().Single(element => element.Attribute(x + "Key")?.Value == "NumberCell");
        string? Setter(string property) => style.Elements().Single(s => s.Attribute("Property")?.Value == property)
            .Attribute("Value")?.Value;
        Assert.Equal("{StaticResource Numeric}", Setter("FontFamily"));
        Assert.Equal("Normal", Setter("FontStyle"));
        Assert.Equal("Normal", Setter("FontWeight"));
        Assert.DoesNotContain(theme.Descendants(), node => node.Attribute("Value")?.Value is "Italic" or "Oblique");
    }

    [Fact]
    public void UsesHighResolutionDbiIconForApplicationAndWindow()
    {
        var project = XDocument.Load(Path.Combine(Root, "DBI.CommLab.csproj"));
        var icon = project.Descendants("ApplicationIcon").Single().Value;
        var window = XDocument.Load(Path.Combine(Root, "MainWindow.xaml"));
        Assert.Equal(icon, window.Root!.Attribute("Icon")?.Value);
        using var file = File.OpenRead(Path.Combine(Root, icon));
        var source = new IconBitmapDecoder(file, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        foreach (var size in new[] { 16, 24, 32, 48, 64, 128, 256 })
            Assert.Contains(source.Frames, frame => frame.PixelWidth == size && frame.PixelHeight == size);
    }
}
