using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;

namespace DocuLife.Ui.Tests;

[Collection("UiTests")]
[Trait("Category", "Integration")]
[Trait("Suite", "UI")]
public sealed class AccessibilityAuditTests
{
    private static readonly string[] HomeShellInteractiveIds =
    [
        "HomeButton",
        "NewDocButton",
        "OpenDocButton",
        "SplitViewButton",
        "MiniWindowButton",
        "KeepOnTopButton",
        "FocusModeButton",
        "FullScreenButton",
        "ThemeSelector",
        "SettingsButton",
        "HomeTabButton",
        "HomeNewBlankButton",
        "HomeOpenFileButton",
        "HomeSettingsButton",
        "HomeSearchBox",
        "FavoritesList",
        "RecentFilesList"
    ];

    private static readonly string[] WorkspaceAndSplitInteractiveIds =
    [
        "SaveDocButton",
        "SaveAsButton",
        "UndoButton",
        "RedoButton",
        "FindReplaceButton",
        "PrintButton",
        "ExportPdfButton",
        "LeftPaneDocumentSelector",
        "RightPaneDocumentSelector",
        "SplitViewDivider",
        "FindTextBox",
        "FindExecuteButton",
        "FindPrevButton",
        "FindNextButton",
        "FindMatchCaseToggle",
        "FindWholeWordToggle",
        "ReplaceTextBox",
        "ReplaceCurrentButton",
        "ReplaceAllButton",
        "CloseFindBarButton",
        "ZoomOutButton",
        "ZoomSelector",
        "ZoomInButton",
        "ZoomFitButton"
    ];

    private static readonly string[] SettingsInteractiveIds =
    [
        "SettingsThemeCombo",
        "SettingsAutosaveBox",
        "SettingsReopenTabsCheck",
        "SettingsAssociateGdocCheck",
        "SettingsLicenseKeyBox",
        "SettingsActivateLicenseButton",
        "SettingsSaveButton",
        "SettingsCancelButton"
    ];

    [Fact]
    public void HomeView_AndSettingsDialog_AllInteractiveShellControlsHaveAccessibleNamesIdsAndKeyboardFocus()
    {
        using var session = UiTestSession.Launch();
        session.WaitForVisibleById("HomeView");

        var failures = new List<string>();

        // 1. Check all expected Home View shell interactive controls
        AssertControlsAccessible(session.MainWindow, HomeShellInteractiveIds, requireKeyboardFocusable: true, failures);

        // 2. Walk every visible, enabled WPF shell interactive control on Home View
        AuditVisibleInteractiveTree(session.MainWindow, "MainWindow(Home)", failures);

        // 3. Open Settings dialog and audit all Settings controls + tree
        UiTestSession.InvokeButton(session.WaitForVisibleById("SettingsButton"));
        Window settingsWin = session.WaitForChildWindow("SettingsDialogWindow");
        session.WaitForVisibleById("SettingsSaveButton", root: settingsWin);

        AssertControlsAccessible(settingsWin, SettingsInteractiveIds, requireKeyboardFocusable: true, failures);
        AuditVisibleInteractiveTree(settingsWin, "SettingsDialogWindow", failures);

        UiTestSession.InvokeButton(session.WaitForVisibleById("SettingsCancelButton", root: settingsWin));
        Assert.Empty(failures);
    }

    [Fact]
    public void EditorWorkspace_SplitView_FindBar_AndFocusMode_AllInteractiveShellControlsAccessible()
    {
        using var session = UiTestSession.Launch();
        session.WaitForVisibleById("HomeView");

        // Open two blank documents so Split View, Zoom, Save, and Tab buttons are active
        Button newDocButton = session.WaitForVisibleById("NewDocButton").AsButton();
        newDocButton.Invoke();
        session.WaitUntil(() => session.GetOpenDocumentTabButtons().Count == 1, "Expected 1st tab", TimeSpan.FromSeconds(15));
        newDocButton.Invoke();
        session.WaitUntil(() => session.GetOpenDocumentTabButtons().Count == 2, "Expected 2nd tab", TimeSpan.FromSeconds(15));

        // Open Split View and Find/Replace Bar
        ToggleButton splitBtn = session.WaitForVisibleById("SplitViewButton").AsToggleButton();
        splitBtn.Toggle();
        Wait.UntilInputIsProcessed(TimeSpan.FromMilliseconds(300));
        AutomationElement? leftCheck = session.TryFindById("LeftPaneDocumentSelector");
        if (leftCheck is null)
        {
            throw new InvalidOperationException(
                $"LeftPaneDocumentSelector is null after SplitViewButton.Toggle(); SplitViewButton.ToggleState={splitBtn.ToggleState}");
        }
        session.WaitForVisibleById("SplitViewDivider");

        UiTestSession.InvokeButton(session.WaitForVisibleById("FindReplaceButton"));
        session.WaitForVisibleById("FindTextBox");

        var failures = new List<string>();

        AssertControlsAccessible(session.MainWindow, WorkspaceAndSplitInteractiveIds, requireKeyboardFocusable: true, failures);

        // Audit dynamic TabButton_* and CloseTabButton_* controls
        IReadOnlyList<AutomationElement> tabButtons = session.GetOpenDocumentTabButtons();
        Assert.Equal(2, tabButtons.Count);
        foreach (AutomationElement tabBtn in tabButtons)
        {
            VerifySingleControl(tabBtn, "TabButton", requireAutomationId: true, requireKeyboardFocusable: true, failures);
        }

        foreach (AutomationElement closeBtn in session.MainWindow.FindAllDescendants(cf => cf.ByControlType(ControlType.Button))
            .Where(b => (b.Properties.AutomationId.ValueOrDefault ?? string.Empty).StartsWith("CloseTabButton_", StringComparison.Ordinal)))
        {
            VerifySingleControl(closeBtn, "CloseTabButton", requireAutomationId: true, requireKeyboardFocusable: true, failures);
        }

        // Walk all visible, enabled interactive WPF shell controls in Split View + Find Bar
        AuditVisibleInteractiveTree(session.MainWindow, "MainWindow(Split+Find)", failures);

        // Also check Focus Mode exit button accessibility
        UiTestSession.ToggleControl(session.WaitForVisibleById("FocusModeButton"));
        AutomationElement exitFocusBtn = session.WaitForVisibleById("ExitFocusModeButton");
        VerifySingleControl(exitFocusBtn, "FocusMode", requireAutomationId: true, requireKeyboardFocusable: true, failures);
        UiTestSession.InvokeButton(exitFocusBtn);
        session.WaitUntilCollapsedOrMissing("ExitFocusModeButton");

        Assert.Empty(failures);
    }

    private static void AssertControlsAccessible(
        AutomationElement root,
        IReadOnlyList<string> automationIds,
        bool requireKeyboardFocusable,
        List<string> failures)
    {
        foreach (string id in automationIds)
        {
            AutomationElement? el = root.FindFirstDescendant(cf => cf.ByAutomationId(id));
            if (el is null)
            {
                failures.Add($"Missing control with AutomationId '{id}'.");
                continue;
            }

            VerifySingleControl(el, id, requireAutomationId: true, requireKeyboardFocusable: requireKeyboardFocusable, failures);
        }
    }

    private static void AuditVisibleInteractiveTree(AutomationElement root, string scope, List<string> failures)
    {
        WalkTree(root, scope, failures);
    }

    private static void WalkTree(AutomationElement node, string scope, List<string> failures)
    {
        ControlType? controlType = node.Properties.ControlType.ValueOrDefault;
        string className = node.Properties.ClassName.ValueOrDefault ?? string.Empty;

        // Skip Chromium/WebView2 native host subtree, OS TitleBar caption buttons, and WPF ScrollBar internals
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
            bool requireId = controlType != ControlType.ListItem;
            VerifySingleControl(node, $"{scope}/{controlType}", requireAutomationId: requireId, requireKeyboardFocusable: true, failures);
        }

        // Do not descend into ComboBox internal template toggleButton/popup parts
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
            WalkTree(child, scope, failures);
        }
    }

    private static void VerifySingleControl(
        AutomationElement el,
        string label,
        bool requireAutomationId,
        bool requireKeyboardFocusable,
        List<string> failures)
    {
        string id = el.Properties.AutomationId.ValueOrDefault ?? string.Empty;
        string name = el.Properties.Name.ValueOrDefault ?? string.Empty;
        bool focusable = el.Properties.IsKeyboardFocusable.ValueOrDefault;
        bool enabled = el.Properties.IsEnabled.ValueOrDefault;

        if (string.IsNullOrWhiteSpace(name))
        {
            failures.Add($"{label} (id='{id}') has empty AutomationProperties.Name.");
        }

        if (requireAutomationId && string.IsNullOrWhiteSpace(id))
        {
            failures.Add($"{label} (name='{name}') has empty AutomationId.");
        }

        if (requireKeyboardFocusable && enabled && UiTestSession.IsElementVisible(el) && !focusable)
        {
            failures.Add($"{label} (id='{id}', name='{name}') has IsKeyboardFocusable == false while visible & enabled.");
        }
    }
}
