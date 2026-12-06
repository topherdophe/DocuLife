using System.ComponentModel;
using System.Drawing;
using System.IO;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;

namespace DocuLife.Ui.Tests;

[Collection("UiTests")]
[Trait("Category", "Integration")]
[Trait("Suite", "UI")]
public sealed class WorkspaceUiTests
{
    [Fact]
    public void HomeView_CliOpenDocxLoadsEditor_AndHomeSearchFiltersRecentFiles()
    {
        string fixtureDir = Path.Combine(Path.GetTempPath(), $"DocuLife_UiFixture_{Guid.NewGuid():N}");
        string sampleDocx = UiTestSession.CreateTempFixtureDocx(
            fixtureDir,
            "QuarterlyAlphaReport.docx",
            "# Alpha Report\n\nThis document verifies offline WebView2 loading and Home search.");

        try
        {
            using var session = UiTestSession.Launch(initialFilePath: sampleDocx);

            // Editor workspace should open for the CLI file and status bar should reflect it
            session.WaitUntil(
                () => session.GetOpenDocumentTabButtons().Count == 1,
                "Expected 1 open tab for CLI docx file",
                TimeSpan.FromSeconds(20));

            AutomationElement statusDoc = session.WaitForById("StatusDocumentText");
            session.WaitUntil(
                () => (statusDoc.Name ?? string.Empty).Contains("QuarterlyAlphaReport.docx", StringComparison.OrdinalIgnoreCase),
                "StatusDocumentText should show opened CLI docx filename",
                TimeSpan.FromSeconds(20));

            AutomationElement statusPage = session.WaitForById("StatusPageText");
            session.WaitUntil(
                () => (statusPage.Name ?? string.Empty).StartsWith("Page 1 of ", StringComparison.Ordinal),
                "StatusPageText should show page count",
                TimeSpan.FromSeconds(15));

            AutomationElement statusWords = session.WaitForById("StatusWordCountText");
            session.WaitUntil(
                () => !string.Equals(statusWords.Name, "0 words", StringComparison.Ordinal),
                "StatusWordCountText should update after WebView2 loads CLI docx",
                TimeSpan.FromSeconds(20));

            // Switch to Home view and verify core Home controls
            UiTestSession.InvokeButton(session.WaitForVisibleById("HomeButton"));
            session.WaitForVisibleById("HomeView");
            session.WaitForVisibleById("HomeNewBlankButton");
            session.WaitForVisibleById("HomeOpenFileButton");
            AutomationElement searchBox = session.WaitForVisibleById("HomeSearchBox");
            session.WaitForVisibleById("FavoritesList");
            AutomationElement recentList = session.WaitForVisibleById("RecentFilesList");

            session.WaitUntil(
                () => recentList.FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem)).Length == 1,
                "RecentFilesList should contain opened file",
                TimeSpan.FromSeconds(15));

            // Filter out with non-matching search
            searchBox.AsTextBox().Text = "NoSuchDocumentXYZ";
            Wait.UntilInputIsProcessed(TimeSpan.FromMilliseconds(200));
            session.WaitUntil(
                () => recentList.FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem)).Length == 0,
                "RecentFilesList should filter to 0 items for unmatched query");

            // Filter back in with matching query
            searchBox.AsTextBox().Text = "QuarterlyAlpha";
            Wait.UntilInputIsProcessed(TimeSpan.FromMilliseconds(200));
            session.WaitUntil(
                () => recentList.FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem)).Length == 1,
                "RecentFilesList should restore item when query matches");
        }
        finally
        {
            if (Directory.Exists(fixtureDir))
            {
                Directory.Delete(fixtureDir, recursive: true);
            }
        }
    }

    [Fact]
    public void LaunchToHomeView_ShowsAllHomeControls_AndFindBarOpensWithCtrlFAndClosesWithEscape()
    {
        string fixtureDir = Path.Combine(Path.GetTempPath(), $"DocuLife_FindFixture_{Guid.NewGuid():N}");
        string sampleDocx = UiTestSession.CreateTempFixtureDocx(
            fixtureDir,
            "FindTarget.docx",
            "# Searchable Doc\n\nDocuLife finds needle and needle again.");

        try
        {
            using (var homeSession = UiTestSession.Launch())
            {
                // Fresh launch without CLI args starts on Home view
                homeSession.WaitForVisibleById("HomeView");
                homeSession.WaitForVisibleById("HomeNewBlankButton");
                homeSession.WaitForVisibleById("HomeOpenFileButton");
                homeSession.WaitForVisibleById("HomeSearchBox");
                homeSession.WaitForVisibleById("FavoritesList");
                homeSession.WaitForVisibleById("RecentFilesList");

                // Create a blank document via HomeNewBlankButton
                UiTestSession.InvokeButton(homeSession.WaitForVisibleById("HomeNewBlankButton"));
                homeSession.WaitUntil(
                    () => homeSession.GetOpenDocumentTabButtons().Count == 1,
                    "Expected 1 open tab after clicking HomeNewBlankButton",
                    TimeSpan.FromSeconds(20));
            }

            using (var findSession = UiTestSession.Launch(initialFilePath: sampleDocx))
            {
                AutomationElement statusWords = findSession.WaitForById("StatusWordCountText");
                findSession.WaitUntil(
                    () => !string.Equals(statusWords.Name, "0 words", StringComparison.Ordinal),
                    "StatusWordCountText should update after WebView2 loads FindTarget.docx",
                    TimeSpan.FromSeconds(20));

                // Open Find/Replace bar via Ctrl+F
                findSession.FocusMainShellControl("HomeTabButton");
                findSession.SendShortcutOrFallback(
                    () => UiTestSession.InvokeButton(findSession.WaitForVisibleById("FindReplaceButton")),
                    VirtualKeyShort.CONTROL,
                    VirtualKeyShort.KEY_F);

                AutomationElement findBox = findSession.WaitForVisibleById("FindTextBox");
                findBox.AsTextBox().Text = "needle";
                UiTestSession.InvokeButton(findSession.WaitForVisibleById("FindExecuteButton"));

                AutomationElement matchCountText = findSession.WaitForVisibleById("FindMatchCountText");
                findSession.WaitUntil(
                    () => string.Equals(matchCountText.Name, "1 of 2", StringComparison.Ordinal),
                    "Expected FindMatchCountText to report '1 of 2' for two 'needle' matches in FindTarget.docx",
                    TimeSpan.FromSeconds(10));

                UiTestSession.InvokeButton(findSession.WaitForVisibleById("FindNextButton"));
                findSession.WaitUntil(
                    () => string.Equals(matchCountText.Name, "2 of 2", StringComparison.Ordinal),
                    "Expected FindMatchCountText to advance to '2 of 2' on FindNextButton",
                    TimeSpan.FromSeconds(10));

                // Escape closes Find/Replace bar
                findSession.SendShortcutOrFallback(
                    () => UiTestSession.InvokeButton(findSession.WaitForVisibleById("CloseFindBarButton")),
                    VirtualKeyShort.ESCAPE);
                findSession.WaitUntilCollapsedOrMissing("FindTextBox");
            }
        }
        finally
        {
            if (Directory.Exists(fixtureDir))
            {
                Directory.Delete(fixtureDir, recursive: true);
            }
        }
    }

    [Fact]
    public void TabManagement_Enforces20TabLimit_AndClosesTabWithCtrlW()
    {
        using var session = UiTestSession.Launch();
        session.WaitForVisibleById("HomeView");

        Button newDocButton = session.WaitForVisibleById("NewDocButton").AsButton();
        for (int expected = 1; expected <= 20; expected++)
        {
            if (expected == 1)
            {
                newDocButton.Invoke();
            }
            else
            {
                session.FocusMainShellControl("NewDocButton");
                session.SendShortcutOrFallback(
                    () => newDocButton.Invoke(),
                    VirtualKeyShort.CONTROL,
                    VirtualKeyShort.KEY_N);
            }

            int targetCount = expected;
            session.WaitUntil(
                () => session.GetOpenDocumentTabButtons().Count == targetCount,
                $"Expected {targetCount} open tabs",
                TimeSpan.FromSeconds(25));
        }

        Assert.Equal(20, session.GetOpenDocumentTabButtons().Count);

        // Attempting to open a 21st tab must be blocked and show notification banner
        newDocButton.Invoke();
        AutomationElement bannerText = session.WaitForVisibleById("NotificationBannerText");
        Assert.Contains("20", bannerText.Name ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(20, session.GetOpenDocumentTabButtons().Count);

        // Close active tab with Ctrl+W -> drops to 19
        session.FocusMainShellControl("HomeTabButton");
        session.SendShortcutOrFallback(
            () =>
            {
                AutomationElement? closeBtn = session.MainWindow
                    .FindAllDescendants(cf => cf.ByControlType(ControlType.Button))
                    .LastOrDefault(b => (b.Properties.AutomationId.ValueOrDefault ?? string.Empty).StartsWith("CloseTabButton_", StringComparison.Ordinal));
                Assert.NotNull(closeBtn);
                UiTestSession.InvokeButton(closeBtn!);
            },
            VirtualKeyShort.CONTROL,
            VirtualKeyShort.KEY_W);
        session.WaitUntil(
            () => session.GetOpenDocumentTabButtons().Count == 19,
            "Expected 19 open tabs after Ctrl+W",
            TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void SplitView_TogglesWithCtrlBackslash_AndKeyboardGridSplitterResizesPanes()
    {
        using var session = UiTestSession.Launch();
        session.WaitForVisibleById("HomeView");

        // Open two blank documents so both split panes have live documents
        Button newDocButton = session.WaitForVisibleById("NewDocButton").AsButton();
        newDocButton.Invoke();
        session.WaitUntil(() => session.GetOpenDocumentTabButtons().Count == 1, "Expected 1st tab", TimeSpan.FromSeconds(15));
        newDocButton.Invoke();
        session.WaitUntil(() => session.GetOpenDocumentTabButtons().Count == 2, "Expected 2nd tab", TimeSpan.FromSeconds(15));

        // Toggle Split View via Ctrl+\
        session.FocusMainShellControl("SplitViewButton");
        session.SendShortcutOrFallback(
            () => UiTestSession.ToggleControl(session.WaitForVisibleById("SplitViewButton")),
            VirtualKeyShort.CONTROL,
            VirtualKeyShort.OEM_5);

        AutomationElement leftSelector = session.WaitForVisibleById("LeftPaneDocumentSelector");
        session.WaitForVisibleById("RightPaneDocumentSelector");
        AutomationElement divider = session.WaitForVisibleById("SplitViewDivider");

        double initialLeftWidth = leftSelector.BoundingRectangle.Width;
        int initialDividerLeft = divider.BoundingRectangle.Left;

        // Resize via keyboard ArrowRight on GridSplitter
        divider.Focus();
        Wait.UntilInputIsProcessed(TimeSpan.FromMilliseconds(150));
        for (int i = 0; i < 4; i++)
        {
            try
            {
                Keyboard.Press(VirtualKeyShort.RIGHT);
                Keyboard.Release(VirtualKeyShort.RIGHT);
                Wait.UntilInputIsProcessed(TimeSpan.FromMilliseconds(80));
            }
            catch (Win32Exception)
            {
                session.TryPostKey(VirtualKeyShort.RIGHT);
            }
        }

        session.WaitUntil(
            () => divider.BoundingRectangle.Left > initialDividerLeft && leftSelector.BoundingRectangle.Width > initialLeftWidth,
            "SplitViewDivider should move right and widen LeftPane on ArrowRight");

        // Toggle Split View off cleanly via button
        UiTestSession.ToggleControl(session.WaitForVisibleById("SplitViewButton"));
        session.WaitUntilCollapsedOrMissing("SplitViewDivider");
        session.WaitUntilCollapsedOrMissing("RightPaneDocumentSelector");
    }

    [Fact]
    public void MiniWindow_KeepOnTop_FocusMode_AndFullScreen_BehaveAndRestoreCleanly()
    {
        using var session = UiTestSession.Launch();
        UiTestSession.InvokeButton(session.WaitForVisibleById("HomeNewBlankButton"));
        session.WaitUntil(() => session.GetOpenDocumentTabButtons().Count == 1, "Expected 1 open tab", TimeSpan.FromSeconds(20));

        Rectangle originalBounds = session.GetMainWindowBounds();

        // 1. Mini Window (Ctrl+Shift+M)
        session.FocusMainShellControl("MiniWindowButton");
        session.SendShortcutOrFallback(
            () => UiTestSession.ToggleControl(session.WaitForVisibleById("MiniWindowButton")),
            VirtualKeyShort.CONTROL,
            VirtualKeyShort.SHIFT,
            VirtualKeyShort.KEY_M);
        session.WaitUntil(
            () => session.IsMainWindowTopmost() && session.GetMainWindowBounds().Width <= 500,
            "Mini Window should shrink width and set Topmost");

        // Toggle Mini Window back -> restores bounds & clears Topmost
        session.SendShortcutOrFallback(
            () => UiTestSession.ToggleControl(session.WaitForVisibleById("MiniWindowButton")),
            VirtualKeyShort.CONTROL,
            VirtualKeyShort.SHIFT,
            VirtualKeyShort.KEY_M);
        session.WaitUntil(
            () => !session.IsMainWindowTopmost() && Math.Abs(session.GetMainWindowBounds().Width - originalBounds.Width) <= 20,
            "Exiting Mini Window should restore bounds and clear Topmost");

        // 2. Keep on Top toggle
        ToggleButton keepOnTop = session.WaitForVisibleById("KeepOnTopButton").AsToggleButton();
        keepOnTop.Toggle();
        session.WaitUntil(() => session.IsMainWindowTopmost(), "Keep on Top should enable Topmost");
        keepOnTop.Toggle();
        session.WaitUntil(() => !session.IsMainWindowTopmost(), "Toggling Keep on Top off should clear Topmost");

        // 3. Focus Mode (Ctrl+Shift+F -> ExitFocusModeButton visible, Esc restores chrome)
        session.FocusMainShellControl("FocusModeButton");
        session.SendShortcutOrFallback(
            () => UiTestSession.ToggleControl(session.WaitForVisibleById("FocusModeButton")),
            VirtualKeyShort.CONTROL,
            VirtualKeyShort.SHIFT,
            VirtualKeyShort.KEY_F);
        session.WaitForVisibleById("ExitFocusModeButton");
        session.WaitUntilCollapsedOrMissing("StatusDocumentText");
        session.WaitUntilCollapsedOrMissing("NewDocButton");

        session.SendShortcutOrFallback(
            () => UiTestSession.InvokeButton(session.WaitForVisibleById("ExitFocusModeButton")),
            VirtualKeyShort.ESCAPE);
        session.WaitUntilCollapsedOrMissing("ExitFocusModeButton");
        session.WaitForVisibleById("StatusDocumentText");
        session.WaitForVisibleById("NewDocButton");

        // 4. Full Screen (F11 toggles on and back off)
        ToggleButton fullScreenBtn = session.WaitForVisibleById("FullScreenButton").AsToggleButton();
        session.FocusMainShellControl("FullScreenButton");
        session.SendShortcutOrFallback(
            () => fullScreenBtn.Toggle(),
            VirtualKeyShort.F11);
        session.WaitUntil(
            () => fullScreenBtn.ToggleState == ToggleState.On && session.GetMainWindowBounds().Width >= originalBounds.Width,
            "F11 should enable FullScreenButton");

        session.SendShortcutOrFallback(
            () => fullScreenBtn.Toggle(),
            VirtualKeyShort.F11);
        session.WaitUntil(
            () => fullScreenBtn.ToggleState == ToggleState.Off && Math.Abs(session.GetMainWindowBounds().Width - originalBounds.Width) <= 20,
            "Second F11 should restore window from Full Screen");
    }

    [Fact]
    public void ThemeSwitcher_AndSettingsDialog_DefaultGdocOffAndTrialStatusVisible()
    {
        using var session = UiTestSession.Launch();
        session.WaitForVisibleById("HomeView");

        // Theme Switcher: System -> Light -> Dark -> System
        ComboBox themeSelector = session.WaitForVisibleById("ThemeSelector").AsComboBox();
        themeSelector.Select(1);
        Wait.UntilInputIsProcessed(TimeSpan.FromMilliseconds(150));
        Assert.Equal("Light", themeSelector.SelectedItem?.Name);

        themeSelector.Select(2);
        Wait.UntilInputIsProcessed(TimeSpan.FromMilliseconds(150));
        Assert.Equal("Dark", themeSelector.SelectedItem?.Name);

        themeSelector.Select(0);
        Wait.UntilInputIsProcessed(TimeSpan.FromMilliseconds(150));
        Assert.Equal("System", themeSelector.SelectedItem?.Name);

        // Open Settings dialog
        UiTestSession.InvokeButton(session.WaitForVisibleById("SettingsButton"));
        Window settingsWin = session.WaitForChildWindow("SettingsDialogWindow");

        CheckBox associateGdoc = session.WaitForVisibleById("SettingsAssociateGdocCheck", root: settingsWin).AsCheckBox();
        Assert.False(associateGdoc.IsChecked ?? true);

        AutomationElement trialText = session.WaitForVisibleById("SettingsTrialStatusText", root: settingsWin);
        Assert.False(string.IsNullOrWhiteSpace(trialText.Name));

        session.WaitForVisibleById("SettingsThemeCombo", root: settingsWin);
        session.WaitForVisibleById("SettingsLicenseKeyBox", root: settingsWin);
        session.WaitForVisibleById("SettingsActivateLicenseButton", root: settingsWin);

        // Close Settings cleanly
        UiTestSession.InvokeButton(session.WaitForVisibleById("SettingsCancelButton", root: settingsWin));
        session.WaitUntil(
            () => session.MainWindow.ModalWindows.Length == 0,
            "SettingsDialogWindow should close on Cancel");
    }
}
