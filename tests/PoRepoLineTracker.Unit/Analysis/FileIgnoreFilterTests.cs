using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace PoRepoLineTracker.Unit;

/// <summary>
/// Unit tests for <see cref="FileIgnoreFilter"/> and <see cref="GitClient.StripCredentials"/>.
/// </summary>
public class FileIgnoreFilterTests
{
    private readonly FileIgnoreFilter _filter;

    public FileIgnoreFilterTests()
    {
        var logger = Substitute.For<ILogger<FileIgnoreFilter>>();
        _filter = new FileIgnoreFilter(logger);
    }

    [Fact]
    public void ShouldIgnore_prunes_generated_third_party_vendored_and_unreal_folders_while_keeping_source()
    {
        _filter.ShouldIgnoreFile("packages.config", "").Should().BeTrue();
        _filter.ShouldIgnoreFile("AssemblyInfo.cs", "src/App/Properties/AssemblyInfo.cs").Should().BeTrue();
        _filter.ShouldIgnoreFile("App.AssemblyInfo.cs", "src/App/App.AssemblyInfo.cs").Should().BeTrue();
        _filter.ShouldIgnoreFile("20231001_Init.cs", "src/Migrations/20231001_Init.cs").Should().BeTrue();
        _filter.ShouldIgnoreFile("AppDbContextModelSnapshot.cs", "src/Data/Migrations/AppDbContextModelSnapshot.cs").Should().BeTrue();
        _filter.ShouldIgnoreFile("0001_initial.py", "app/migrations/0001_initial.py").Should().BeTrue();
        _filter.ShouldIgnoreFile("Reference.cs", "src/Service References/Weather/Reference.cs").Should().BeTrue();
        _filter.ShouldIgnoreFile("jquery-3.7.1.js", "wwwroot/js/jquery-3.7.1.js").Should().BeTrue();
        _filter.ShouldIgnoreFile("jquery.validate.unobtrusive.js", "wwwroot/js/jquery.validate.unobtrusive.js").Should().BeTrue();
        _filter.ShouldIgnoreFile("bootstrap.bundle.js", "wwwroot/js/bootstrap.bundle.js").Should().BeTrue();
        _filter.ShouldIgnoreFile("bootstrap-grid.css", "wwwroot/css/bootstrap-grid.css").Should().BeTrue();

        _filter.ShouldIgnoreFile("Systems_StatusHudBootstrap.cs", "Assets/_Project/UI/Systems_StatusHudBootstrap.cs").Should().BeFalse();
        _filter.ShouldIgnoreFile("fxBootstrap.js", "wwwroot/js/platform/fxBootstrap.js").Should().BeFalse();
        _filter.ShouldIgnoreFile("Agent_AssemblyInfo.cs", "Assets/_Project/Agents/Agent_AssemblyInfo.cs").Should().BeFalse();
        _filter.ShouldIgnoreFile("AssemblyInfo.cs", "tests/App.Integration/AssemblyInfo.cs").Should().BeFalse();
        _filter.ShouldIgnoreFile("MigrationRunner.cs", "src/Data/Migrations/MigrationRunner.cs").Should().BeFalse();
        _filter.ShouldIgnoreFile("Backfill.cs", "src/DataMigrations/Backfill.cs").Should().BeFalse();
        _filter.ShouldIgnoreFile("ReferenceData.cs", "src/ReferenceData.cs").Should().BeFalse();
        _filter.ShouldIgnoreFile("Program.cs", "").Should().BeFalse();
        _filter.ShouldIgnoreFile("package.json", "").Should().BeFalse();
        _filter.ShouldIgnoreFile("MyService.cs", "src/Services/MyService.cs").Should().BeFalse();

        _filter.ShouldIgnoreDirectory("src/bin").Should().BeTrue();
        _filter.ShouldIgnoreDirectory("Packages/com.unity.ml-agents").Should().BeTrue();
        _filter.ShouldIgnoreDirectory("NODE_MODULES").Should().BeTrue();
        _filter.ShouldIgnoreDirectory("Library").Should().BeTrue();
        _filter.ShouldIgnoreDirectory("src").Should().BeFalse();
        _filter.ShouldIgnoreDirectory("src/Library").Should().BeFalse();
        _filter.ShouldIgnoreDirectory("Debug").Should().BeTrue();
        _filter.ShouldIgnoreDirectory("Native/x64/Release").Should().BeTrue();
        _filter.ShouldIgnoreDirectory("Source/MyGame/Debug").Should().BeFalse();
        _filter.ShouldIgnoreDirectory("src/Release").Should().BeFalse();
        _filter.ShouldIgnoreDirectory("Assets/Samples").Should().BeTrue();
        _filter.ShouldIgnoreDirectory("Assets/TextMesh Pro").Should().BeTrue();
        _filter.ShouldIgnoreDirectory("Assets/_Project").Should().BeFalse();

        UserPreferences.DefaultFileExtensions.Should().Contain([".cpp", ".h", ".hpp", ".cc", ".cxx", ".inl", ".c"]);
        CommentSyntax.For(".cpp").Should().Be(CommentSyntax.For(".cs"));
        CommentSyntax.For(".h").Should().Be(CommentSyntax.For(".cs"));
        _filter.ShouldIgnoreFile("MyActor.generated.h", "Source/MyGame/MyActor.generated.h").Should().BeTrue();
        _filter.ShouldIgnoreFile("MyActor.h", "Source/MyGame/MyActor.h").Should().BeFalse();
        _filter.ShouldIgnoreDirectory("Intermediate").Should().BeTrue();
        _filter.ShouldIgnoreDirectory("Plugins/MyPlugin/Binaries").Should().BeTrue();
        _filter.ShouldIgnoreDirectory("DerivedDataCache").Should().BeTrue();
        _filter.ShouldIgnoreDirectory("Saved").Should().BeTrue();
        _filter.ShouldIgnoreDirectory("Source/ThirdParty").Should().BeTrue();
        _filter.ShouldIgnoreDirectory("Plugins/MyPlugin/Source/ThirdParty").Should().BeTrue();
        _filter.ShouldIgnoreDirectory("Source/MyGame").Should().BeFalse();
        _filter.ShouldIgnoreDirectory("Source/MyGame/Saved").Should().BeFalse();
    }

    [Fact]
    public void ShouldIgnoreDirectory_evaluates_marketplace_plugins_and_embedded_roots()
    {
        static Func<string, string?> Files(string name, string json) => n => n == name ? json : null;
        string[] entries = ["Source", "Resources", "Grass.uplugin"];

        _filter.ShouldIgnoreDirectory("Plugins/Grass", entries,
            Files("Grass.uplugin", """{ "FriendlyName": "Grass", "MarketplaceURL": "com.epicgames.launcher://ue/marketplace/content/abc", }""")).Should().BeTrue();
        _filter.ShouldIgnoreDirectory("Plugins/Grass", entries,
            Files("Grass.uplugin", """{ "FriendlyName": "Grass", "FabURL": "https://www.fab.com/listings/abc" }""")).Should().BeTrue();
        _filter.ShouldIgnoreDirectory("Plugins/Grass", entries,
            Files("Grass.uplugin", """{ "FriendlyName": "Grass", "MarketplaceURL": "", "CreatedBy": "me" }""")).Should().BeFalse();
        _filter.ShouldIgnoreDirectory("Plugins/Grass", entries, Files("Grass.uplugin", "not json")).Should().BeFalse();
        _filter.ShouldIgnoreDirectory("Plugins/Grass", ["Source"], _ => throw new InvalidOperationException("read without a .uplugin")).Should().BeFalse();

        string[] rootEntries =
        [
            ".github", ".gitmodules", ".gitattributes", ".pre-commit-config.yaml",
            "CODEOWNERS", "CODE_OF_CONDUCT.md", "LICENSE.md", "Readme.md"
        ];
        _filter.ShouldIgnoreDirectory("Training/ml-agents", rootEntries).Should().BeTrue();
        _filter.ShouldIgnoreDirectory("", rootEntries).Should().BeFalse();
        _filter.ShouldIgnoreDirectory("src/Feature", ["LICENSE.md", "Handler.cs"]).Should().BeFalse();
        _filter.ShouldIgnoreDirectory("app/node_modules", ["index.js"]).Should().BeTrue();
    }

    [Fact]
    public void CustomGlobs_and_StripCredentials_handle_globs_and_url_userinfo()
    {
        FileIgnoreFilter.MatchesCustomGlobs("src/Generated/Models.cs", ["src/Generated/**"]).Should().BeTrue();
        FileIgnoreFilter.MatchesCustomGlobs("src/Data/UserDbContextModelSnapshot.g.cs", ["**/*.g.cs"]).Should().BeTrue();
        FileIgnoreFilter.MatchesCustomGlobs("docs/README.md", ["docs/**"]).Should().BeTrue();
        FileIgnoreFilter.MatchesCustomGlobs("src/Controllers/HomeController.cs", ["**/*.g.cs"]).Should().BeFalse();
        FileIgnoreFilter.MatchesCustomGlobs("src/Services/PaymentService.cs", ["docs/**"]).Should().BeFalse();

        _filter.CustomIgnoreGlobs = ["**/fixtures/**", "**/*.fixture.json", "**/testdata/**"];
        _filter.ShouldIgnoreFile("user.fixture.json", "tests/fixtures/user.fixture.json").Should().BeTrue();
        _filter.ShouldIgnoreFile("sample.txt", "tests/fixtures/sample.txt").Should().BeTrue();
        _filter.ShouldIgnoreFile("UserService.cs", "src/Services/UserService.cs").Should().BeFalse();
        _filter.ShouldIgnoreDirectory("tests/testdata").Should().BeTrue();
        _filter.ShouldIgnoreDirectory("src/Services").Should().BeFalse();

        GitClient.StripCredentials("https://x-access-token:ghp_secret@github.com/o/r.git").Should().Be("https://github.com/o/r.git");
        GitClient.StripCredentials("https://github.com/o/r.git").Should().Be("https://github.com/o/r.git");
        GitClient.StripCredentials("").Should().Be("");
        GitClient.StripCredentials("git@github.com:o/r.git").Should().Be("git@github.com:o/r.git");
    }
}
