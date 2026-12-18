using System.Text;

namespace Navigator.UnitTests;

/// <summary>
/// Guards the GitHub Actions pipelines: a build (CI publish smoke or release packaging), including one started
/// manually, must never start before every test has passed.
/// </summary>
[TestClass]
public sealed class WorkflowTests
{
    [TestMethod]
    public void Ci_ManualRun_PublishWaitsForAllTests()
    {
        var workflow = Workflow.Load("ci.yml");

        Assert.IsTrue(workflow.HasManualTrigger, "CI must stay manually runnable.");
        CollectionAssert.Contains(workflow.Needs("publish-smoke").ToList(), "test");
        Assert.IsTrue(workflow.DependsOn("publish-smoke", "quality"));
    }

    [TestMethod]
    public void Release_ManualRun_TestsRunBeforeVersionReservationAndPackaging()
    {
        var workflow = Workflow.Load("release.yml");

        Assert.IsTrue(workflow.HasManualTrigger, "Release must stay manually runnable.");
        Assert.AreEqual(0, workflow.Needs("test").Count, "Tests must be the first gate, not wait for a reserved version.");
        Assert.IsTrue(workflow.DependsOn("prepare", "test"), "No version tag may be pushed before the tests pass.");
        Assert.IsTrue(workflow.DependsOn("build", "test"));
        Assert.IsTrue(workflow.DependsOn("publish", "test"));
        Assert.IsFalse(workflow.DependsOn("test", "prepare"));
    }

    [TestMethod]
    public void Release_TestsRunUnitAndIntegrationSuites()
    {
        var job = Workflow.Load("release.yml").JobText("test");

        StringAssert.Contains(job, "tests/Navigator.UnitTests/Navigator.UnitTests.csproj");
        StringAssert.Contains(job, "tests/Navigator.IntegrationTests/Navigator.IntegrationTests.csproj");
    }

    [TestMethod]
    public void LinuxPackaging_NormalizesPermissionsBeforeAppImageTool()
    {
        var script = File.ReadAllText(Path.Combine(Workflow.RepositoryRoot(), "installer", "linux", "package.sh"))
            .Replace("\r\n", "\n", StringComparison.Ordinal);

        StringAssert.Contains(script, "chmod -R u+rw,go-w,a+rX,u-s,g-s \"$1\"",
            "Every file must be world-readable, programs world-executable and no setuid/setgid, or appimagetool warns per file.");

        var appDirFix = script.IndexOf("normalize_permissions \"$APPDIR\"", StringComparison.Ordinal);
        var appImageTool = script.IndexOf("\"$TOOL\" --appimage-extract-and-run", StringComparison.Ordinal);
        Assert.IsTrue(appDirFix > 0, "The AppDir must be normalized.");
        Assert.IsTrue(appDirFix < appImageTool, "Permissions must be fixed before appimagetool audits the AppDir.");

        var portableFix = script.IndexOf("normalize_permissions \"$PORTABLE\"", StringComparison.Ordinal);
        var portableTar = script.IndexOf("tar -C \"$WORK\"", StringComparison.Ordinal);
        Assert.IsTrue(portableFix > 0 && portableFix < portableTar, "The portable archive must ship the same permissions.");
    }

    [TestMethod]
    public void LinuxPackaging_AppImageToolIsPinnedAndAlwaysVerified()
    {
        var script = File.ReadAllText(Path.Combine(Workflow.RepositoryRoot(), "installer", "linux", "package.sh"))
            .Replace("\r\n", "\n", StringComparison.Ordinal);

        Assert.IsFalse(script.Contains("/download/continuous/", StringComparison.Ordinal), "The rebuilt-in-place continuous tag cannot be pinned.");
        StringAssert.Contains(script, "/download/$APPIMAGETOOL_VERSION/appimagetool-$ARCH.AppImage");
        StringAssert.Matches(script, new System.Text.RegularExpressions.Regex(@"x86_64\)\s+APPIMAGETOOL_SHA256=""[0-9a-f]{64}"""));
        StringAssert.Matches(script, new System.Text.RegularExpressions.Regex(@"aarch64\)\s+APPIMAGETOOL_SHA256=""[0-9a-f]{64}"""));
        Assert.IsFalse(script.Contains("::warning::APPIMAGETOOL_SHA256", StringComparison.Ordinal), "Verification must not be optional.");

        var verify = script.IndexOf("sha256sum -c", StringComparison.Ordinal);
        var run = script.IndexOf("\"$TOOL\" --appimage-extract-and-run", StringComparison.Ordinal);
        Assert.IsTrue(verify > 0 && verify < run, "appimagetool must be verified before it runs.");
        Assert.IsFalse(Workflow.Load("release.yml").JobText("build").Contains("APPIMAGETOOL_SHA256", StringComparison.Ordinal),
            "The hash lives in the script, not in repository variables.");
    }

    // ── Native build (Native AOT), published next to the standard build ──

    private static readonly string[] ShippedRids = ["win-x64", "win-arm64", "linux-x64", "linux-arm64"];

    private static string RepositoryFile(params string[] parts)
        => File.ReadAllText(Path.Combine([Workflow.RepositoryRoot(), .. parts])).Replace("\r\n", "\n", StringComparison.Ordinal);

    [TestMethod]
    public void Release_PackagesEveryPlatformAsStandardAndAsNativeBuild()
    {
        var job = Workflow.Load("release.yml").JobText("build");

        foreach (var rid in ShippedRids)
        {
            StringAssert.Matches(job, new System.Text.RegularExpressions.Regex($@"\{{ rid: {rid}, [^}}]*variant: """" \}}"), $"{rid}: the standard package must stay.");
            StringAssert.Matches(job, new System.Text.RegularExpressions.Regex($@"\{{ rid: {rid}, [^}}]*variant: aot \}}"), $"{rid}: the native package is missing.");
        }

        StringAssert.Contains(job, "PUBLISH_VARIANT: ${{ matrix.variant == 'aot' && '-p:PublishAot=true' || '' }}",
            "Only the aot entries publish with Native AOT; the standard publish command line is unchanged.");
        StringAssert.Contains(job, "-p:ContinuousIntegrationBuild=true $PUBLISH_VARIANT -o \"publish/$RID\"");
        StringAssert.Contains(job, "package.ps1 -Version $env:VERSION -Rid $env:RID -PublishDir \"publish/$env:RID\" -OutputDir dist -Variant \"$env:VARIANT\"");
        StringAssert.Contains(job, "package.sh \"$VERSION\" \"$RID\" \"${{ matrix.arch }}\" \"publish/$RID\" dist \"$VARIANT\"");
        StringAssert.Contains(job, "name: packages-${{ matrix.rid }}${{ matrix.variant && format('-{0}', matrix.variant) || '' }}",
            "Two jobs of one RID must not upload artifacts of the same name.");
    }

    [TestMethod]
    public void Release_IsNotPublishedWithoutTheNativePackages()
    {
        var job = Workflow.Load("release.yml").JobText("publish");

        StringAssert.Contains(job, "--require win-x64,win-arm64,linux-x64,linux-arm64");
        StringAssert.Contains(job, "--require-aot win-x64,win-arm64,linux-x64,linux-arm64",
            "A native copy updates only to a native package: a release without one would strand it.");
    }

    [TestMethod]
    public void Ci_PublishesAndStartsTheNativeBuildBeforeARelease()
    {
        var job = Workflow.Load("ci.yml").JobText("publish-smoke");

        foreach (var rid in ShippedRids)
            StringAssert.Matches(job, new System.Text.RegularExpressions.Regex($@"\{{ rid: {rid}, [^}}]*variant: aot \}}"));
        StringAssert.Contains(job, "-p:PublishAot=true -p:ContinuousIntegrationBuild=true",
            "Trim/AOT warnings must fail the pull request (warnings are errors in the release build too).");
        StringAssert.Contains(job, "installer/linux/smoke.sh", "Publishing proves little for a trimmed program: it must also start.");

        var smoke = RepositoryFile("installer", "linux", "smoke.sh");
        StringAssert.Contains(smoke, "NAVIGATOR_DATA_DIR=\"$DATA\"", "The smoke run must not touch the machine's own Navigator data.");
        StringAssert.Contains(smoke, "HOME=\"$DATA/home\"", "Login items and the shortcut agent's files go under the home folder.");
        StringAssert.Contains(smoke, "kill -TERM -- \"-$PID\"", "Navigator and the shortcut agent it starts must not outlive the check.");
        StringAssert.Contains(smoke, "First frame after");
    }

    [TestMethod]
    public void Packaging_NativePackagesAreNamedForTheUpdater()
    {
        // The names produced here are the names ReleaseLogic.ClassifyAsset and UpdateAssetSelector expect.
        var linux = RepositoryFile("installer", "linux", "package.sh");
        StringAssert.Contains(linux, "aot) PACKAGE=\"Navigator-$VERSION-$RID-aot\" ;;");
        StringAssert.Contains(linux, "\"\")  PACKAGE=\"Navigator-$VERSION-$RID\" ;;", "The standard names must not change.");
        StringAssert.Contains(linux, "\"$OUT/$PACKAGE.tar.gz\"");
        StringAssert.Contains(linux, "\"$OUT/$PACKAGE.AppImage\"");
        Assert.AreEqual(("linux-x64", "appimage-aot"), Navigator.ReleaseTool.ReleaseLogic.ClassifyAsset("Navigator-1.2.3-linux-x64-aot.AppImage", "1.2.3"));

        var windows = RepositoryFile("installer", "windows", "package.ps1");
        StringAssert.Contains(windows, "if ($Variant -notin @('', 'aot')) { throw");
        StringAssert.Contains(windows, "\"Navigator-$Version-$Rid$suffix-portable.zip\"");
        StringAssert.Contains(windows, "if ($Variant) { $defines += \"/DVariant=$Variant\" }", "The standard installer is compiled exactly as before.");

        var setup = RepositoryFile("installer", "windows", "Navigator.iss");
        StringAssert.Contains(setup, "OutputBaseFilename={#AppName}-{#AppVersion}-win-{#Arch}{#PackageSuffix}-setup");
        StringAssert.Contains(setup, "#define PackageSuffix \"-aot\"");
        Assert.AreEqual(1, System.Text.RegularExpressions.Regex.Count(setup, @"(?m)^AppId="), "Both variants are one product: either installer upgrades the other.");
        StringAssert.Contains(setup, "Type: files; Name: \"{app}\\*.dll\"", "Installed over the standard build, the native build must not leave the .NET runtime behind.");
    }

    [TestMethod]
    public void App_NativeBuildIsOptIn_AndTheStandardBuildKeepsReadyToRun()
    {
        var project = RepositoryFile("src", "Navigator.App", "Navigator.App.csproj");

        Assert.IsFalse(project.Contains("<PublishAot>", StringComparison.Ordinal), "Native AOT is chosen per publish (-p:PublishAot=true), never for every build.");
        StringAssert.Contains(project, "<PublishReadyToRun Condition=\"'$(Configuration)' == 'Release' and '$(PublishAot)' != 'true'\">true</PublishReadyToRun>");
        StringAssert.Contains(project, "<IsAotCompatible>true</IsAotCompatible>", "Every build runs the trim/AOT analyzers, so problems show before a native publish.");
        StringAssert.Contains(project, "<PropertyGroup Condition=\"'$(PublishAot)' == 'true'\">");
        StringAssert.Contains(RepositoryFile("src", "Navigator.Plugins", "Navigator.Plugins.csproj"), "<IsAotCompatible>true</IsAotCompatible>");
    }

    [TestMethod]
    public void App_HighContrastPalettesAreCompiledClasses()
    {
        // Created with "new" (ThemeService): loading XAML by address needs reflection, which the native build lacks.
        foreach (var name in new[] { "HighContrastDark", "HighContrastLight" })
        {
            StringAssert.Contains(RepositoryFile("src", "Navigator.App", "Theme", name + ".axaml"), $"x:Class=\"Navigator.App.Theme.{name}\"");
            StringAssert.Contains(RepositoryFile("src", "Navigator.App", "Services", "ThemeService.cs"), $"new Theme.{name}()");
        }
    }

    [TestMethod]
    public void Parser_ReadsInlineListAndScalarNeeds()
    {
        var workflow = Workflow.Parse("""
            on:
              workflow_dispatch:
            jobs:
              a:
                runs-on: x
              b:
                needs: a
              c:
                needs: [ b , a ]
            """);

        Assert.IsTrue(workflow.HasManualTrigger);
        CollectionAssert.AreEqual(new[] { "a" }, workflow.Needs("b").ToArray());
        CollectionAssert.AreEqual(new[] { "b", "a" }, workflow.Needs("c").ToArray());
        Assert.IsTrue(workflow.DependsOn("c", "a"));
        Assert.IsFalse(workflow.DependsOn("a", "c"));
        Assert.ThrowsExactly<KeyNotFoundException>(() => workflow.Needs("missing"));
    }

    /// <summary>Minimal reader for the job graph of a workflow file (two-space indented YAML, as in the repo).</summary>
    private sealed class Workflow
    {
        private readonly Dictionary<string, List<string>> _needs = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _jobText = new(StringComparer.Ordinal);

        public bool HasManualTrigger { get; private set; }

        public static Workflow Load(string fileName)
            => Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), ".github", "workflows", fileName)));

        public static Workflow Parse(string text)
        {
            var workflow = new Workflow();
            var inJobs = false;
            string? job = null;
            var body = new StringBuilder();

            void Flush()
            {
                if (job is not null)
                    workflow._jobText[job] = body.ToString();
                body.Clear();
            }

            foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
            {
                var line = raw.TrimEnd();
                if (line.Trim() == "workflow_dispatch:")
                    workflow.HasManualTrigger = true;

                if (line.Length > 0 && line[0] != ' ' && line[0] != '#')
                {
                    Flush();
                    job = null;
                    inJobs = line == "jobs:";
                    continue;
                }

                if (!inJobs)
                    continue;

                if (line.StartsWith("  ", StringComparison.Ordinal) && line.Length > 2 && line[2] != ' ' && line[2] != '#' && line.EndsWith(':'))
                {
                    Flush();
                    job = line[2..^1];
                    workflow._needs[job] = [];
                    continue;
                }

                if (job is null)
                    continue;

                body.Append(line).Append('\n');
                const string needsKey = "    needs:";
                if (line.StartsWith(needsKey, StringComparison.Ordinal))
                {
                    var value = line[needsKey.Length..].Trim().Trim('[', ']');
                    workflow._needs[job].AddRange(value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                }
            }

            Flush();
            return workflow;
        }

        public List<string> Needs(string job) => _needs[job];

        public string JobText(string job) => _jobText[job];

        public bool DependsOn(string job, string dependency)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>(Needs(job));
            while (pending.TryPop(out var current))
            {
                if (current == dependency)
                    return true;
                if (visited.Add(current))
                {
                    foreach (var next in Needs(current))
                        pending.Push(next);
                }
            }

            return false;
        }

        public static string RepositoryRoot()
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "Navigator.slnx")))
                    return directory.FullName;
            }

            throw new InvalidOperationException("Repository root not found.");
        }
    }
}
