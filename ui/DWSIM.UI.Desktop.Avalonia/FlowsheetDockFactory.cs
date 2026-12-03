using System;
using System.Linq;
using System.Collections.Generic;
using Avalonia.Controls;
using Dock.Model.Avalonia;
using Dock.Model.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;

namespace DWSIM.UI.Desktop.Avalonia;

/// <summary>
/// Dock.Avalonia factory that creates the IDE-style layout for FlowsheetWindow:
///   Left   : Editor panel (object properties)
///   Center : Document tabs — Flowsheet canvas, Results, Material Streams, Spreadsheet
///   Right  : Object palette
///   Bottom : Log / Dynamics Integrator
/// </summary>
public sealed class FlowsheetDockFactory : Factory
{
    // Pre-created controls injected by FlowsheetWindow
    private readonly Control _editorContent;
    private readonly Control _canvasContent;
    private readonly Control _flow3DContent;
    private readonly Control _paletteContent;
    private readonly Control _logContent;
    private readonly Control _resultsContent;
    private readonly Control _materialStreamsContent;
    private readonly Control _spreadsheetContent;
    private readonly Control _dynamicsManagerContent;
    private readonly Control _integratorContent;
    private readonly Control _watchContent;

    // Exposed so FlowsheetWindow can show/hide panels via the dock API
    /// <summary>Live panel of each dockable id, used when reattaching a restored layout.</summary>
    public Dictionary<string, Control> ContentById { get; private set; } = new();

    public Tool? EditorTool { get; private set; }
    public Tool? PaletteTool { get; private set; }

    /// <summary>The panel a local page is shown on, created the first time one is asked for.</summary>
    public Tool? WebTool { get; private set; }
    public Tool? LogTool { get; private set; }
    public Tool? IntegratorTool { get; private set; }
    public Tool? WatchTool { get; private set; }
    public Document? CanvasDocument { get; private set; }
    public Document? Flow3DDocument { get; private set; }
    public Document? ResultsDocument { get; private set; }
    public Document? MaterialStreamsDocument { get; private set; }
    public Document? SpreadsheetDocument { get; private set; }
    public Document? DynamicsManagerDocument { get; private set; }

    private readonly Dictionary<string, ToolDock> _cachedDocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> _savedDockProportions = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string>? _focusSavedVisible;

    public event Action? DockVisibilityChanged;
    public bool IsFocusModeActive =>
        !IsDockVisible("LeftDock") && !IsDockVisible("RightDock") &&
        !IsDockVisible("AssistantDock") && !IsDockVisible("BottomDock");

    public FlowsheetDockFactory(
        Control editorContent,
        Control canvasContent,
        Control flow3DContent,
        Control paletteContent,
        Control logContent,
        Control resultsContent,
        Control materialStreamsContent,
        Control spreadsheetContent,
        Control dynamicsManagerContent,
        Control integratorContent,
        Control watchContent)
    {
        _editorContent = editorContent;
        _canvasContent = canvasContent;
        _flow3DContent = flow3DContent;
        _paletteContent = paletteContent;
        _logContent = logContent;
        _resultsContent = resultsContent;
        _materialStreamsContent = materialStreamsContent;
        _spreadsheetContent = spreadsheetContent;
        _dynamicsManagerContent = dynamicsManagerContent;
        _integratorContent = integratorContent;
        _watchContent = watchContent;

        // content by dockable id, so a layout restored from the simulation file can have the
        // live panels put back into it: the serializer round-trips the tree, not the controls
        ContentById = new Dictionary<string, Control>
        {
            ["Editor"] = editorContent,
            ["Canvas"] = canvasContent,
            ["Flow3D"] = flow3DContent,
            ["Palette"] = paletteContent,
            ["Log"] = logContent,
            ["Results"] = resultsContent,
            ["MaterialStreams"] = materialStreamsContent,
            ["Spreadsheet"] = spreadsheetContent,
            ["DynamicsManager"] = dynamicsManagerContent,
            ["Integrator"] = integratorContent,
            ["Watch"] = watchContent
        };
    }

    public override IRootDock CreateLayout()
    {
        // This is a fixed IDE layout: panels are shown and hidden by proportion from the View menu,
        // not by floating or pinning. Every tool keeps CanFloat and CanPin off - pinning (auto-hide)
        // re-hosted the live panel control and left its content blank after re-docking (issue #25), and
        // floating the assistant WebTool made its whole window vanish (the native WebView host does not
        // survive the move into a floating window).

        // --- Left: Editor ---
        EditorTool = new Tool
        {
            Id = "Editor",
            Title = "Editor",
            Content = _editorContent,
            CanClose = false,
            CanPin = false,
            CanFloat = false,
            Proportion = 0.30
        };

        // --- Center: Document tabs ---
        CanvasDocument = new Document
        {
            Id = "Canvas",
            Title = "Flowsheet",
            Content = _canvasContent,
            CanClose = false,
            CanPin = false,
            CanFloat = false
        };

        Flow3DDocument = new Document
        {
            Id = "Flow3D",
            Title = "3D Flow",
            Content = _flow3DContent,
            CanClose = false,
            CanPin = false,
            CanFloat = false
        };

        ResultsDocument = new Document
        {
            Id = "Results",
            Title = "Results",
            Content = _resultsContent,
            CanClose = false,
            CanPin = false,
            CanFloat = false
        };

        MaterialStreamsDocument = new Document
        {
            Id = "MaterialStreams",
            Title = "Material Streams",
            Content = _materialStreamsContent,
            CanClose = false,
            CanPin = false,
            CanFloat = false
        };

        SpreadsheetDocument = new Document
        {
            Id = "Spreadsheet",
            Title = "Spreadsheet",
            Content = _spreadsheetContent,
            CanClose = false,
            CanPin = false,
            CanFloat = false
        };

        DynamicsManagerDocument = new Document
        {
            Id = "DynamicsManager",
            Title = "Dynamics Manager",
            Content = _dynamicsManagerContent,
            CanClose = false,
            CanPin = false,
            CanFloat = false
        };

        // --- Right: Object palette ---
        PaletteTool = new Tool
        {
            Id = "Palette",
            Title = "Objects",
            Content = _paletteContent,
            CanClose = false,
            CanPin = false,
            CanFloat = false,
            Proportion = 0.25
        };

        // --- Bottom: Log + Integrator Controls ---
        LogTool = new Tool
        {
            Id = "Log",
            Title = "Log",
            Content = _logContent,
            CanClose = false,
            CanPin = false,
            CanFloat = false,
            Proportion = 0.20
        };

        IntegratorTool = new Tool
        {
            Id = "Integrator",
            Title = "Integrator Controls",
            Content = _integratorContent,
            CanClose = false,
            CanPin = false,
            CanFloat = false,
            Proportion = 0.20
        };

        WatchTool = new Tool
        {
            Id = "Watch",
            Title = "Watch",
            Content = _watchContent,
            CanClose = false,
            CanPin = false,
            CanFloat = false,
            Proportion = 0.20
        };

        // --- Dock containers ---
        var leftDock = new ToolDock
        {
            Id = "LeftDock",
            Title = "Left",
            Alignment = Alignment.Left,
            Proportion = 0.20,
            VisibleDockables = CreateList<IDockable>(EditorTool),
            ActiveDockable = EditorTool
        };

        var documentDock = new DocumentDock
        {
            Id = "DocumentDock",
            Title = "Documents",
            IsCollapsable = false,
            CanCreateDocument = false,
            VisibleDockables = CreateList<IDockable>(
                CanvasDocument,
                Flow3DDocument,
                ResultsDocument,
                MaterialStreamsDocument,
                SpreadsheetDocument,
                DynamicsManagerDocument),
            ActiveDockable = Environment.GetEnvironmentVariable("DWSIM_OPEN_3D_FLOW") == "1"
                ? Flow3DDocument
                : CanvasDocument
        };

        var rightDock = new ToolDock
        {
            Id = "RightDock",
            Title = "Right",
            Alignment = Alignment.Right,
            Proportion = 0.15,
            VisibleDockables = CreateList<IDockable>(PaletteTool),
            ActiveDockable = PaletteTool
        };

        var bottomDock = new ToolDock
        {
            Id = "BottomDock",
            Title = "Bottom",
            Alignment = Alignment.Bottom,
            Proportion = 0.22,
            VisibleDockables = CreateList<IDockable>(LogTool, IntegratorTool, WatchTool),
            ActiveDockable = LogTool
        };

        // --- Proportional layout ---
        // Horizontal: [editor | splitter | documents | splitter | palette]
        var horizontalDock = new ProportionalDock
        {
            Id = "HorizontalDock",
            Title = "Horizontal",
            Orientation = Dock.Model.Core.Orientation.Horizontal,
            VisibleDockables = CreateList<IDockable>(
                leftDock,
                new ProportionalDockSplitter(),
                documentDock,
                new ProportionalDockSplitter(),
                rightDock)
        };

        // Vertical: [horizontal-row | splitter | bottom-log]
        var mainLayout = new ProportionalDock
        {
            Id = "MainLayout",
            Title = "Main",
            Orientation = Dock.Model.Core.Orientation.Vertical,
            VisibleDockables = CreateList<IDockable>(
                horizontalDock,
                new ProportionalDockSplitter(),
                bottomDock)
        };

        var rootDock = (RootDock)CreateRootDock();
        rootDock.Id = "Root";
        rootDock.IsCollapsable = false;
        rootDock.VisibleDockables = CreateList<IDockable>(mainLayout);
        rootDock.DefaultDockable = mainLayout;
        rootDock.ActiveDockable = mainLayout;

        return rootDock;
    }

    /// <summary>Adds a panel holding a browser view to the dock on the right and shows it.</summary>
    /// <remarks>
    /// The dock does not hide an inactive tool, it takes its control out of the visual tree, and the
    /// browser control builds its native view once and never again, so a tab switched away and back
    /// leaves it blank. The panel therefore holds a plain host, and a fresh browser is put into it
    /// each time the panel actually becomes visible. The teardown is deferred one turn so the burst
    /// of attach and detach the dock does while laying itself out does not keep rebuilding it.
    /// </remarks>
    public void OpenWebTool(string title, Uri url)
    {
        var assistantToken = AssistantPanelToken(url);
        if (assistantToken != null)
        {
            OpenAssistantTool(title, url, assistantToken);
            return;
        }

        var host = new Decorator();
        var attached = false;
        var browserFallback = false;

        host.AttachedToVisualTree += (_, _) =>
        {
            attached = true;
            if (host.Child != null || browserFallback) return;
            try
            {
                host.Child = new global::AvaloniaWebView.WebView { Url = url };
            }
            catch (Exception)
            {
                // No usable embedded browser on this machine, e.g. a Linux install without
                // WebKitGTK. This construction is deferred to the attach handler, so the caller's
                // own try/catch never sees it; open the page in the system browser here, once.
                browserFallback = true;
                try
                {
                    System.Diagnostics.Process.Start(
                        new System.Diagnostics.ProcessStartInfo(url.ToString()) { UseShellExecute = true });
                }
                catch { }
            }
        };

        host.DetachedFromVisualTree += (_, _) =>
        {
            attached = false;
            global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                // still gone a turn later: a real switch away, so free the native browser
                if (attached || host.Child == null) return;
                (host.Child as IDisposable)?.Dispose();
                host.Child = null;
            }, global::Avalonia.Threading.DispatcherPriority.Background);
        };

        WebTool = new Tool
        {
            Id = "WebPanel",
            Title = title,
            Content = host,
            CanClose = true,
            CanPin = false,
            CanFloat = false,
            Proportion = 0.30
        };

        ContentById["WebPanel"] = host;

        var right = Find(d => d.Id == "RightDock").OfType<ToolDock>().FirstOrDefault();
        if (right == null) return;

        // the Windows interface gives the assistant a good third of the window
        right.Proportion = 0.30;
        right.VisibleDockables?.Add(WebTool);
        right.ActiveDockable = WebTool;
    }

    /// <summary>True when the URL is the local DWSIM Assistant server; returns its token (or "").</summary>
    private static string AssistantPanelToken(Uri url)
    {
        if (url.Port != 5834) return null;
        if (!(url.Host == "localhost" || url.Host == "127.0.0.1" || url.Host == "::1")) return null;

        var token = "";
        foreach (var pair in url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length == 2 && parts[0] == "token")
                token = Uri.UnescapeDataString(parts[1]);
        }
        return token;
    }

    /// <summary>Opens the native assistant panel in a dedicated right-hand dock.</summary>
    private void OpenAssistantTool(string title, Uri url, string token)
    {
        var panel = new AssistantChatPanel(url, token);

        if (WebTool != null)
        {
            Find(d => d.Id == "RightDock").OfType<ToolDock>().FirstOrDefault()
                ?.VisibleDockables?.Remove(WebTool);
            Find(d => d.Id == "AssistantDock").OfType<ToolDock>().FirstOrDefault()
                ?.VisibleDockables?.Remove(WebTool);
        }

        WebTool = new Tool
        {
            Id = "WebPanel",
            Title = title,
            Content = panel,
            CanClose = false,
            CanPin = false,
            CanFloat = false,
            Proportion = 0.32
        };

        ContentById["WebPanel"] = panel;
        ShowAssistantTool();
    }

    /// <summary>
    /// Shows the native assistant in its own column, so it is not squeezed into the palette's tab
    /// and gets roughly a third of the window the way the Windows assistant does.
    /// </summary>
    private void ShowAssistantTool()
    {
        if (WebTool == null) return;

        var horizontal = Find(d => d.Id == "HorizontalDock").OfType<ProportionalDock>().FirstOrDefault();
        var dock = Find(d => d.Id == "AssistantDock").OfType<ToolDock>().FirstOrDefault();

        if (horizontal == null)
        {
            var right = Find(d => d.Id == "RightDock").OfType<ToolDock>().FirstOrDefault();
            if (right == null) return;
            if (right.VisibleDockables?.Contains(WebTool) != true) right.VisibleDockables?.Add(WebTool);
            right.ActiveDockable = WebTool;
            return;
        }

        if (dock == null)
        {
            if (_cachedDocks.TryGetValue("AssistantDock", out var cached))
            {
                dock = cached;
                if (dock.VisibleDockables?.Contains(WebTool) != true)
                    dock.VisibleDockables?.Add(WebTool);
                dock.ActiveDockable = WebTool;
                SetDockVisible("AssistantDock", true);
                return;
            }

            dock = new ToolDock
            {
                Id = "AssistantDock",
                Title = "Assistant",
                Alignment = Alignment.Right,
                Proportion = 0.32,
                VisibleDockables = CreateList<IDockable>(WebTool),
                ActiveDockable = WebTool
            };
            _cachedDocks["AssistantDock"] = dock;
            horizontal.VisibleDockables?.Add(new ProportionalDockSplitter());
            horizontal.VisibleDockables?.Add(dock);
            DockVisibilityChanged?.Invoke();
        }
        else
        {
            _cachedDocks["AssistantDock"] = dock;
            if (dock.VisibleDockables?.Contains(WebTool) != true)
                dock.VisibleDockables?.Add(WebTool);
            dock.ActiveDockable = WebTool;
            DockVisibilityChanged?.Invoke();
        }
    }

    public bool IsDockVisible(string dockId)
    {
        var dock = Find(d => string.Equals(d.Id, dockId, StringComparison.OrdinalIgnoreCase))
            .OfType<ToolDock>().FirstOrDefault();
        return dock != null && (double.IsNaN(dock.Proportion) || dock.Proportion > 0.01);
    }

    public bool ToggleDock(string dockId) => SetDockVisible(dockId, !IsDockVisible(dockId));

    public bool SetDockVisible(string dockId, bool visible)
    {
        var isBottom = string.Equals(dockId, "BottomDock", StringComparison.OrdinalIgnoreCase);
        var containerId = isBottom ? "MainLayout" : "HorizontalDock";
        var container = Find(d => string.Equals(d.Id, containerId, StringComparison.OrdinalIgnoreCase))
            .OfType<ProportionalDock>().FirstOrDefault();
        if (container?.VisibleDockables == null) return false;

        var live = container.VisibleDockables
            .OfType<ToolDock>()
            .FirstOrDefault(d => string.Equals(d.Id, dockId, StringComparison.OrdinalIgnoreCase));

        if (!visible)
        {
            if (live == null) return false;
            _cachedDocks[dockId] = live;
            if (!double.IsNaN(live.Proportion) && live.Proportion > 0.01)
                _savedDockProportions[dockId] = live.Proportion;

            var idx = container.VisibleDockables.IndexOf(live);
            container.VisibleDockables.RemoveAt(idx);
            // Also remove its paired splitter so no ghost resize bar remains
            if (idx > 0 && container.VisibleDockables[idx - 1] is ProportionalDockSplitter)
                container.VisibleDockables.RemoveAt(idx - 1);
            else if (idx < container.VisibleDockables.Count && container.VisibleDockables[idx] is ProportionalDockSplitter)
                container.VisibleDockables.RemoveAt(idx);

            DockVisibilityChanged?.Invoke();
            return true;
        }
        else
        {
            if (live != null)
            {
                if (!double.IsNaN(live.Proportion) && live.Proportion <= 0.01)
                    live.Proportion = _savedDockProportions.TryGetValue(dockId, out var sp) ? sp : DefaultProportion(dockId);
                DockVisibilityChanged?.Invoke();
                return true;
            }

            if (!_cachedDocks.TryGetValue(dockId, out var dock))
            {
                if (string.Equals(dockId, "AssistantDock", StringComparison.OrdinalIgnoreCase) && WebTool != null)
                {
                    ShowAssistantTool();
                    return true;
                }
                return false;
            }
            dock.Proportion = _savedDockProportions.TryGetValue(dockId, out var saved) ? saved : DefaultProportion(dockId);

            if (string.Equals(dockId, "LeftDock", StringComparison.OrdinalIgnoreCase))
            {
                var split = new ProportionalDockSplitter { Owner = container, Factory = this };
                dock.Owner = container;
                dock.Factory = this;
                container.VisibleDockables.Insert(0, split);
                container.VisibleDockables.Insert(0, dock);
            }
            else if (string.Equals(dockId, "RightDock", StringComparison.OrdinalIgnoreCase))
            {
                var split = new ProportionalDockSplitter { Owner = container, Factory = this };
                dock.Owner = container;
                dock.Factory = this;
                var asstIdx = -1;
                for (var i = 0; i < container.VisibleDockables.Count; i++)
                {
                    if (string.Equals(container.VisibleDockables[i].Id, "AssistantDock", StringComparison.OrdinalIgnoreCase))
                    {
                        asstIdx = i;
                        break;
                    }
                }
                if (asstIdx > 0)
                {
                    var insertAt = container.VisibleDockables[asstIdx - 1] is ProportionalDockSplitter ? asstIdx - 1 : asstIdx;
                    container.VisibleDockables.Insert(insertAt, dock);
                    container.VisibleDockables.Insert(insertAt, split);
                }
                else
                {
                    container.VisibleDockables.Add(split);
                    container.VisibleDockables.Add(dock);
                }
            }
            else
            {
                // BottomDock or AssistantDock appends cleanly at the end
                var split = new ProportionalDockSplitter { Owner = container, Factory = this };
                dock.Owner = container;
                dock.Factory = this;
                container.VisibleDockables.Add(split);
                container.VisibleDockables.Add(dock);
            }

            // Keep center fill dock star-sized so restoring a side/bottom panel never gets squeezed to 0px
            var centerFillId = isBottom ? "HorizontalDock" : "DocumentDock";
            var centerFill = container.VisibleDockables.FirstOrDefault(
                d => string.Equals(d.Id, centerFillId, StringComparison.OrdinalIgnoreCase));
            if (centerFill != null) centerFill.Proportion = double.NaN;

            if (dock.ActiveDockable != null)
                SetActiveDockable(dock.ActiveDockable);

            DockVisibilityChanged?.Invoke();
            return true;
        }
    }

    public bool ToggleFocusMode()
    {
        var ids = new[] { "LeftDock", "RightDock", "AssistantDock", "BottomDock" };
        if (!IsFocusModeActive)
        {
            _focusSavedVisible = new HashSet<string>(
                ids.Where(IsDockVisible),
                StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids)
                SetDockVisible(id, false);
            return true;
        }
        else
        {
            var restore = _focusSavedVisible is { Count: > 0 }
                ? _focusSavedVisible
                : new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids)
            {
                if (restore.Contains(id))
                    SetDockVisible(id, true);
            }
            _focusSavedVisible = null;
            return false;
        }
    }

    private static double DefaultProportion(string dockId) => dockId switch
    {
        "LeftDock" => 0.20,
        "RightDock" => 0.15,
        "AssistantDock" => 0.32,
        "BottomDock" => 0.22,
        _ => 0.20
    };

    /// <summary>Brings the watch panel forward, making sure the bottom dock is open.</summary>
    public void ShowWatch()
    {
        if (WatchTool == null) return;

        SetDockVisible("BottomDock", true);
        var bottom = Find(d => d.Id == "BottomDock").OfType<ToolDock>().FirstOrDefault();
        if (bottom == null) return;

        if (bottom.Proportion <= 0.01) bottom.Proportion = 0.20;
        bottom.ActiveDockable = WatchTool;
    }

    /// <summary>Brings the panel forward when it is already there.</summary>
    public void ShowWebTool()
    {
        if (WebTool == null) return;

        if (WebTool.Content is AssistantChatPanel)
        {
            ShowAssistantTool();
            return;
        }

        var right = Find(d => d.Id == "RightDock").OfType<ToolDock>().FirstOrDefault();
        if (right == null) return;

        if (right.VisibleDockables?.Contains(WebTool) != true)
            right.VisibleDockables?.Add(WebTool);

        right.ActiveDockable = WebTool;
    }
}
