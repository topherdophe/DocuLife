using System.IO;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;

namespace DocuLife.Ui.Tests;

[Collection("UiTests")]
[Trait("Category", "Integration")]
[Trait("Suite", "UI")]
public sealed class SyncUiTests
{
    [Fact]
    public void SyncToolbar_AccountsDialog_UnconfiguredSignIn_AndNoAccountDriveActions_BehaveGracefullyAndPassUiaAudit()
    {
        string fixtureDir = Path.Combine(Path.GetTempPath(), $"DocuLife_SyncUiFixture_{Guid.NewGuid():N}");
        string docPath = UiTestSession.CreateTempFixtureDocx(
            fixtureDir,
            "SyncTarget.docx",
            "# Sync UI Test\n\nThis file exercises the Phase 5 sync bar and Accounts dialog.");

        try
        {
            using var session = UiTestSession.Launch(initialFilePath: docPath);

            AutomationElement statusDoc = session.WaitForById("StatusDocumentText");
            session.WaitUntil(
                () => (statusDoc.Name ?? string.Empty).Contains("SyncTarget.docx", StringComparison.OrdinalIgnoreCase),
                "StatusDocumentText should display SyncTarget.docx",
                TimeSpan.FromSeconds(20));

            // 1. Verify main toolbar Drive controls are present and accessible
            AutomationElement openDriveBtn = session.WaitForVisibleById("OpenFromDriveButton");
            AutomationElement accountsBtn = session.WaitForVisibleById("AccountsButton");
            AssertControlAccessible(openDriveBtn, "OpenFromDriveButton");
            AssertControlAccessible(accountsBtn, "AccountsButton");

            // 2. Verify active-document Sync Bar controls are present and accessible
            // (Note: SyncToolbarRow is a WPF Border so its child controls live directly under MainWindow in UIA.)
            AutomationElement syncToggle = session.WaitForVisibleById("SyncToggleButton");
            AutomationElement syncFolder = session.WaitForVisibleById("SyncFolderButton");
            AutomationElement syncNow = session.WaitForVisibleById("SyncNowButton");
            AutomationElement makeCopy = session.WaitForVisibleById("MakeGoogleDocsCopyButton");
            AutomationElement activeStatus = session.WaitForVisibleById("ActiveSyncStatusText");

            AssertControlAccessible(syncToggle, "SyncToggleButton");
            AssertControlAccessible(syncFolder, "SyncFolderButton");
            AssertControlAccessible(syncNow, "SyncNowButton");
            AssertControlAccessible(makeCopy, "MakeGoogleDocsCopyButton");
            Assert.Contains("Local only", activeStatus.Name ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            var syncFailures = new List<string>();
            AuditVisibleInteractiveTree(session.MainWindow, "MainWindow(Sync)", syncFailures);
            Assert.Empty(syncFailures);

            // 3. Open AccountsDialogWindow via AccountsButton and audit controls
            UiTestSession.InvokeButton(accountsBtn);
            Window accountsWin = session.WaitForChildWindow("AccountsDialogWindow");
            session.WaitForVisibleById("AccountsSignInButton", root: accountsWin);
            session.WaitForVisibleById("AccountsList", root: accountsWin);
            session.WaitForVisibleById("AccountsEmptyText", root: accountsWin);
            session.WaitForVisibleById("AccountsCloseButton", root: accountsWin);

            var failures = new List<string>();
            AuditVisibleInteractiveTree(accountsWin, "AccountsDialogWindow", failures);
            Assert.Empty(failures);

            // 4. Click Sign in with Google when OAuth client_secret is unconfigured -> clean banner feedback
            UiTestSession.InvokeButton(session.WaitForVisibleById("AccountsSignInButton", root: accountsWin));
            AutomationElement statusBannerText = session.WaitForVisibleById(
                "AccountsStatusBannerText",
                timeout: TimeSpan.FromSeconds(10),
                root: accountsWin);
            session.WaitUntil(
                () => !string.IsNullOrWhiteSpace(statusBannerText.Name) &&
                      !statusBannerText.Name.Contains("Waiting", StringComparison.OrdinalIgnoreCase),
                "AccountsStatusBannerText should show final non-configured feedback",
                TimeSpan.FromSeconds(10));

            UiTestSession.InvokeButton(session.WaitForVisibleById("AccountsCloseButton", root: accountsWin));
            WaitUntilWindowClosed(session, accountsWin);

            // 5. Clicking OpenFromDriveButton with 0 accounts gracefully prompts AccountsDialogWindow
            UiTestSession.InvokeButton(openDriveBtn);
            Window promptFromOpen = session.WaitForChildWindow("AccountsDialogWindow");
            UiTestSession.InvokeButton(session.WaitForVisibleById("AccountsCloseButton", root: promptFromOpen));
            WaitUntilWindowClosed(session, promptFromOpen);

            // 6. Toggling SyncToggleButton with 0 accounts gracefully prompts AccountsDialogWindow and reverts to Off
            // (Trigger via keyboard focus + Space rather than synchronous UIA TogglePattern, since Checked opens modal ShowDialog().)
            syncToggle.Focus();
            Wait.UntilInputIsProcessed(TimeSpan.FromMilliseconds(100));
            session.SendShortcutOrFallback(
                () => throw new InvalidOperationException("Failed to send Space to SyncToggleButton."),
                VirtualKeyShort.SPACE);
            Window promptFromSync = session.WaitForChildWindow("AccountsDialogWindow");
            UiTestSession.InvokeButton(session.WaitForVisibleById("AccountsCloseButton", root: promptFromSync));
            WaitUntilWindowClosed(session, promptFromSync);

            session.WaitUntil(
                () => syncToggle.AsToggleButton().ToggleState == ToggleState.Off,
                "SyncToggleButton should revert to Off when no account is signed in",
                TimeSpan.FromSeconds(8));
            Assert.Contains("Local only", activeStatus.Name ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.False(session.Application.HasExited);
        }
        finally
        {
            try
            {
                if (Directory.Exists(fixtureDir))
                {
                    Directory.Delete(fixtureDir, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private static void WaitUntilWindowClosed(UiTestSession session, Window _)
    {
        session.WaitUntil(
            () => session.MainWindow.ModalWindows.Length == 0 &&
                  session.TryFindById("AccountsDialogWindow") is null,
            "AccountsDialogWindow should close cleanly",
            TimeSpan.FromSeconds(10));
    }

    private static void AssertControlAccessible(AutomationElement el, string expectedId)
    {
        string id = el.Properties.AutomationId.ValueOrDefault ?? string.Empty;
        string name = el.Properties.Name.ValueOrDefault ?? string.Empty;
        Assert.Equal(expectedId, id);
        Assert.False(string.IsNullOrWhiteSpace(name), $"Control '{expectedId}' has empty AutomationProperties.Name.");
        if (el.Properties.IsEnabled.ValueOrDefault && UiTestSession.IsElementVisible(el))
        {
            Assert.True(
                el.Properties.IsKeyboardFocusable.ValueOrDefault,
                $"Visible enabled control '{expectedId}' must have IsKeyboardFocusable == true.");
        }
    }

    private static void AuditVisibleInteractiveTree(AutomationElement node, string scope, List<string> failures)
    {
        ControlType? controlType = node.Properties.ControlType.ValueOrDefault;
        string className = node.Properties.ClassName.ValueOrDefault ?? string.Empty;
        if (className.Contains("WebView2", StringComparison.OrdinalIgnoreCase) ||
            className.Contains("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase) ||
            className.Contains("Intermediate D3D", StringComparison.OrdinalIgnoreCase) ||
            controlType == ControlType.TitleBar ||
            controlType == ControlType.ScrollBar)
        {
            return;
        }

        bool isInteractive = controlType is ControlType.Button
            or ControlType.CheckBox
            or ControlType.ComboBox
            or ControlType.Edit
            or ControlType.Thumb;

        if (isInteractive && UiTestSession.IsElementVisible(node) && node.Properties.IsEnabled.ValueOrDefault)
        {
            string id = node.Properties.AutomationId.ValueOrDefault ?? string.Empty;
            string name = node.Properties.Name.ValueOrDefault ?? string.Empty;
            bool focusable = node.Properties.IsKeyboardFocusable.ValueOrDefault;

            if (string.IsNullOrWhiteSpace(name))
            {
                failures.Add($"{scope}/{controlType} (id='{id}') has empty AutomationProperties.Name.");
            }

            if (string.IsNullOrWhiteSpace(id))
            {
                failures.Add($"{scope}/{controlType} (name='{name}') has empty AutomationId.");
            }

            if (!focusable)
            {
                failures.Add($"{scope}/{controlType} (id='{id}', name='{name}') has IsKeyboardFocusable == false.");
            }
        }

        if (controlType == ControlType.ComboBox)
        {
            return;
        }

        AutomationElement[] children;
        try
        {
            children = node.FindAllChildren();
        }
        catch
        {
            return;
        }

        foreach (AutomationElement child in children)
        {
            AuditVisibleInteractiveTree(child, scope, failures);
        }
    }
}
