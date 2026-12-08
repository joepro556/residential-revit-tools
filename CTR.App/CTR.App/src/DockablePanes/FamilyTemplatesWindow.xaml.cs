// =============================================================================
// CTR.App — Family Templates Window (start-screen fallback)
// =============================================================================
// Floating WPF Window shown by FamilyTemplatesCommand when there's no active
// document — Revit dockable panes are lazy-created on first document open,
// so the Content Browser dock can't open on the start screen. A regular
// Window has no such constraint, so users can still browse + launch templates
// from a fresh Revit session.
//
// Scope is deliberately minimal compared to the dock's Templates tab:
//   • TreeView of templates under <library>\_FamilyTemplates
//   • Open Template button (Enter / Double-click)
//   • Open in Explorer right-click
// No instructions viewer, no thumbnails — those can be added later if asked.
//
// Once a project is open, FamilyTemplatesCommand prefers the dock and closes
// any open instance of this window so the two browsers don't both float.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Autodesk.Revit.UI;

namespace CTR.App.DockablePanes;

public partial class FamilyTemplatesWindow : Window
{
    private const string TemplatesSubfolder = "_FamilyTemplates";

    private static readonly HashSet<string> TemplateExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".rft", ".rte" };

    private readonly UIApplication _uiApp;

    public FamilyTemplatesWindow(UIApplication uiApp)
    {
        InitializeComponent();
        _uiApp = uiApp;
        LoadTree();
    }

    // -------------------------------------------------------------------------
    // Template tree
    // -------------------------------------------------------------------------

    private void LoadTree()
    {
        TemplateTree.Items.Clear();
        OpenTemplateButton.IsEnabled = false;

        string? library = FamilyBrowserConfig.GetLibraryPath();
        if (string.IsNullOrEmpty(library))
        {
            LibraryPathText.Text = "(no library configured — set it via the Content Browser dock)";
            SetStatus("No library path is set.");
            return;
        }

        string root = Path.Combine(library, TemplatesSubfolder);
        LibraryPathText.Text = root;

        if (!Directory.Exists(root))
        {
            SetStatus($"Templates folder not found: {root}");
            return;
        }

        int count = 0;
        foreach (var node in BuildTree(root, ref count))
            TemplateTree.Items.Add(node);

        SetStatus(count == 0
            ? "No .rft / .rte templates found."
            : $"Loaded {count} template{(count == 1 ? "" : "s")}.");
    }

    /// <summary>
    /// Recursively scan <paramref name="folder"/> and return TreeViewItem
    /// nodes. Folder nodes have child TreeViewItems; template-file nodes
    /// carry the file path as Tag and are leaves. Empty folders (no
    /// templates anywhere underneath) are skipped.
    /// </summary>
    private List<TreeViewItem> BuildTree(string folder, ref int templateCount)
    {
        var nodes = new List<TreeViewItem>();

        // Subfolders first (recurse).
        foreach (var dir in Directory
            .EnumerateDirectories(folder)
            .OrderBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase))
        {
            var folderNode = new TreeViewItem { Header = Path.GetFileName(dir) };
            foreach (var child in BuildTree(dir, ref templateCount))
                folderNode.Items.Add(child);

            if (folderNode.Items.Count > 0)
                nodes.Add(folderNode);
        }

        // Template files in this folder.
        foreach (var file in Directory
            .EnumerateFiles(folder)
            .Where(f => TemplateExtensions.Contains(Path.GetExtension(f)))
            .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase))
        {
            templateCount++;
            nodes.Add(new TreeViewItem
            {
                Header      = Path.GetFileNameWithoutExtension(file),
                Tag         = file,                       // marks this as a leaf template
                ContextMenu = BuildItemContextMenu(file),
            });
        }

        return nodes;
    }

    private System.Windows.Controls.ContextMenu BuildItemContextMenu(string path)
    {
        var menu = new System.Windows.Controls.ContextMenu();
        var openInExplorer = new System.Windows.Controls.MenuItem { Header = "Open in Explorer" };
        openInExplorer.Click += (_, _) => OpenInExplorer(path);
        menu.Items.Add(openInExplorer);
        return menu;
    }

    // -------------------------------------------------------------------------
    // Interactions
    // -------------------------------------------------------------------------

    private void TemplateTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        OpenTemplateButton.IsEnabled = SelectedTemplatePath() != null;
        if (SelectedTemplatePath() is string p)
            SetStatus(Path.GetFileName(p));
    }

    private void TemplateTree_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SelectedTemplatePath() != null)
            LaunchSelected();
    }

    private void OpenTemplate_Click(object sender, RoutedEventArgs e)
        => LaunchSelected();

    private void Refresh_Click(object sender, RoutedEventArgs e)
        => LoadTree();

    private void Close_Click(object sender, RoutedEventArgs e)
        => Close();

    private string? SelectedTemplatePath()
        => (TemplateTree.SelectedItem as TreeViewItem)?.Tag as string;

    private void LaunchSelected()
    {
        if (SelectedTemplatePath() is not string path) return;

        // Call straight through the launcher — going through ExternalEvent
        // doesn't work on the Revit start screen (the event pump effectively
        // doesn't fire until a document context exists). The Application-
        // level NewFamilyDocument / SaveAs / OpenAndActivateDocument calls
        // the launcher uses are all fine to invoke from a WPF event handler.
        SetStatus($"Creating new document from {Path.GetFileName(path)}…");
        string? error = TemplateLauncher.Launch(_uiApp, path);

        if (error != null)
        {
            SetStatus(error);
            return;
        }

        // Doc is now active in Revit — close this window so the user isn't
        // left with the start-screen browser floating over a live project.
        // From here on the dock takes over.
        Close();
    }

    private static void OpenInExplorer(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
            {
                UseShellExecute = true,
            });
        }
        catch { /* best effort */ }
    }

    private void SetStatus(string text) => StatusText.Text = text;
}
