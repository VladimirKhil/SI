using System.Diagnostics;
using System.Threading;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Tools;
using FlaUI.UIA3;
using NUnit.Framework;

namespace SIQuester.UI.Tests;

[TestFixture]
[NonParallelizable]
[Apartment(ApartmentState.STA)]
public sealed class PackageCreationTests
{
    [Test]
    public void CreatesNewPackage()
    {
        const string packageName = "UI automation package";
        var executable = Environment.GetEnvironmentVariable("SIQUESTER_EXE");
        Assert.That(executable, Is.Not.Null.And.Not.Empty, "Set SIQUESTER_EXE to the built SIQuester.exe.");
        Assert.That(File.Exists(executable), Is.True, $"SIQuester executable not found: {executable}");

        var tempDirectory = Path.Combine(Path.GetTempPath(), $"SIQuester-UI-Test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);
        try
        {
            var startInfo = new ProcessStartInfo(executable!)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(executable!))!
            };
            startInfo.Environment["TEMP"] = tempDirectory;
            startInfo.Environment["TMP"] = tempDirectory;
            startInfo.Environment["SIQUESTER_ENABLE_UI_AUTOMATION"] = "1";

            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("SIQuester did not start.");
            try
            {
                using var application = Application.Attach(process.Id);
                using var automation = new UIA3Automation();
                var window = application.GetMainWindow(automation, TimeSpan.FromSeconds(30));
                Assert.That(window, Is.Not.Null, "SIQuester did not open its main window.");

                Find(window!, "NewPackage").AsButton().Invoke();
                var name = Find(window!, "NewPackageName").AsTextBox();
                name.Focus();
                name.Text = packageName;
                var create = Find(window!, "bCreate").AsButton();
                create.Focus();
                create.Invoke();

                var editorName = Find(window!, "EditorPackageName").AsTextBox();
                Assert.That(editorName.Text, Is.EqualTo(packageName));
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit();
                }
            }
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    private static AutomationElement Find(Window window, string automationId)
    {
        var element = Retry.WhileNull(
            () => window.FindFirstDescendant(cf => cf.ByAutomationId(automationId)),
            timeout: TimeSpan.FromSeconds(15)).Result;
        if (element is null)
        {
            var elements = window.FindAllDescendants()
                .Select(child => $"{child.ControlType}: id='{child.AutomationId}', name='{child.Name}'")
                .Take(250);
            throw new AssertionException(
                $"UI element '{automationId}' was not found in window '{window.Name}' (id='{window.AutomationId}')."
                + Environment.NewLine + string.Join(Environment.NewLine, elements));
        }

        return element;
    }
}
