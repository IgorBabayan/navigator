using Navigator.Core.Settings;
using Navigator.Presentation.Shell;

namespace Navigator.UnitTests;

/// <summary>An installer that replaces the program files must be able to close a running Navigator.</summary>
[TestClass]
public sealed class CloseForUpdateTests
{
    [TestMethod]
    public void ClosingAWindowWithSeveralTabs_AsksByDefault()
        => Assert.IsTrue(WindowCloseConfirmation.IsNeeded(appIsExiting: false, tabCount: 2, new GeneralSettings()));

    [TestMethod]
    [DataRow(2)]
    [DataRow(20)]
    public void ExitingTheApp_NeverAsks(int tabCount)
        => Assert.IsFalse(WindowCloseConfirmation.IsNeeded(appIsExiting: true, tabCount, new GeneralSettings()));

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public void ClosingAWindowWithoutSeveralTabs_DoesNotAsk(int tabCount)
        => Assert.IsFalse(WindowCloseConfirmation.IsNeeded(appIsExiting: false, tabCount, new GeneralSettings()));

    [TestMethod]
    public void ClosingAWindow_DoesNotAskWhenTheSettingIsOff()
        => Assert.IsFalse(WindowCloseConfirmation.IsNeeded(appIsExiting: false, tabCount: 5, new GeneralSettings { ConfirmCloseWithMultipleTabs = false }));

    [TestMethod]
    public void Installer_ClosesARunningCopyThatRefusesTo()
    {
        var script = File.ReadAllLines(Path.Combine(RepositoryRoot(), "installer", "windows", "Navigator.iss"));
        CollectionAssert.Contains(script, "CloseApplications=force");
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Navigator.slnx")))
                return directory.FullName;
        }

        throw new InvalidOperationException("Repository root not found.");
    }
}
