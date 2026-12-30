using System.Xml.Linq;

namespace Tapal.UiTests;

public sealed class TypographyConfigurationTests
{
    [Fact]
    public void App_uses_the_bundled_inter_default_without_a_system_font_fallback_chain()
    {
        var root = RepositoryRoot();
        var program = File.ReadAllText(Path.Combine(root, "src", "Tapal.Platform.Desktop", "Program.cs"));
        var desktopIdentity = File.ReadAllText(Path.Combine(root, "src", "Tapal.Platform.Desktop", "TapalDesktopIdentity.cs"));
        var theme = XDocument.Load(Path.Combine(root, "src", "Tapal.UI", "Styles", "TapalTheme.axaml"));

        Assert.Contains("InnvtDesktopBootstrap.Build<TapalApplication>", program, StringComparison.Ordinal);
        Assert.Contains("TapalDesktopIdentity.BootstrapOptions", program, StringComparison.Ordinal);
        Assert.Contains("UseInterFont: true", desktopIdentity, StringComparison.Ordinal);
        Assert.DoesNotContain(theme.Descendants(), element =>
            element.Name.LocalName == "Style" &&
            string.Equals(
                element.Attributes().SingleOrDefault(attribute => attribute.Name.LocalName == "Selector")?.Value,
                "Window",
                StringComparison.Ordinal) &&
            element.Elements().Any(child =>
                child.Name.LocalName == "Setter" &&
                string.Equals(
                    child.Attributes().SingleOrDefault(attribute => attribute.Name.LocalName == "Property")?.Value,
                    "FontFamily",
                    StringComparison.Ordinal)));
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tapal.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate Tapal.slnx.");
    }
}
