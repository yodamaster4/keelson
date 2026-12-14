namespace Keelson.Tests;

public class XamlBindingAuditTests
{
    [Fact]
    public void Run_text_binding_to_a_read_only_property_is_rejected()
    {
        const string xaml = """
            <Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <TextBlock><Run Text="{Binding SourceName}"/></TextBlock>
            </Window>
            """;
        const string viewModel = """
            public string SourceName => "disk";
            public string ImageFolder { get; set; } = "";
            """;

        var findings = XamlBindingAudit.FindTwoWayReadOnlyBindings(xaml, viewModel);

        Assert.Contains(findings, finding => finding.Contains("Run.Text", StringComparison.Ordinal) && finding.Contains("SourceName", StringComparison.Ordinal));
    }

    [Fact]
    public void Progress_bar_value_needs_one_way_when_the_property_cannot_be_set()
    {
        const string xaml = """
            <Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <ProgressBar Value="{Binding Fraction}"/>
            </Window>
            """;
        const string viewModel = """
            public double Fraction { get => _fraction; private set => _fraction = value; }
            """;

        var findings = XamlBindingAudit.FindTwoWayReadOnlyBindings(xaml, viewModel);

        Assert.Contains(findings, finding => finding.Contains("Fraction", StringComparison.Ordinal));
    }

    [Fact]
    public void Shipped_windows_do_not_bind_two_way_to_read_only_properties()
    {
        var root = RepoRoot();
        var viewModel = File.ReadAllText(Path.Combine(root, "src", "Keelson.App", "MainViewModel.cs"));
        var findings = new List<string>();
        foreach (var xaml in Directory.GetFiles(Path.Combine(root, "src", "Keelson.App"), "*.xaml"))
            findings.AddRange(XamlBindingAudit.FindTwoWayReadOnlyBindings(File.ReadAllText(xaml), viewModel).Select(finding => Path.GetFileName(xaml) + ": " + finding));

        Assert.Empty(findings);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Keelson.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not find the repository root from the test output directory.");
    }
}
