using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using DWSIM.Interfaces;
using DWSIM.Interfaces.Enums.GraphicObjects;
using Material.Icons;
using Material.Icons.Avalonia;
using Material.Styles.Assists;
using SkiaSharp;

namespace DWSIM.UI.Desktop.Avalonia;

/// <summary>
/// Native interactive 3D Flowsheet &amp; Step-by-Step Explorer tab embedded directly inside
/// <see cref="FlowsheetView"/>. Supports mouse orbit/pan/zoom, topological step-by-step tours,
/// live operating-data HUD, animated 3D stream particles, and real-time MediaPipe webcam
/// hand-gesture control over local UDP (port 5836).
/// </summary>
public sealed class Flowsheet3DExplorerControl : Grid
{
    public const int GestureUdpPort = 5836;

    private static readonly SolidColorBrush BarBg = new(Color.Parse("#0F172A"));
    private static readonly SolidColorBrush BarBorder = new(Color.Parse("#1E293B"));
    private static readonly SolidColorBrush CardBg = new(Color.Parse("#DD0F172A"));
    private static readonly SolidColorBrush CardBorder = new(Color.Parse("#334155"));
    private static readonly SolidColorBrush AccentBrush = new(Color.Parse("#38BDF8"));
    private static readonly SolidColorBrush AccentFill = new(Color.Parse("#1D4ED8"));
    private static readonly SolidColorBrush TextPrimary = new(Color.Parse("#F1F5F9"));
    private static readonly SolidColorBrush TextMuted = new(Color.Parse("#94A3B8"));
    private static readonly SolidColorBrush OkBrush = new(Color.Parse("#34D399"));
    private static readonly SolidColorBrush WarnBrush = new(Color.Parse("#FBBF24"));
    private static readonly SolidColorBrush DangerBrush = new(Color.Parse("#F87171"));

    private readonly Flow3DViewport _viewport;
    private readonly TextBlock _stepLabel;
    private readonly ComboBox _colorModeBox;
    private readonly ToggleButton _tourToggle;
    private readonly ToggleButton _handToggle;
    private readonly MaterialIcon _gestureIcon;
    private readonly TextBlock _gesturePill;
    private readonly Border _gestureBadgeBorder;
    private readonly Border _hudCard;
    private readonly TextBlock _hudStepBadge;
    private readonly TextBlock _hudTitle;
    private readonly TextBlock _hudType;
    private readonly TextBlock _hudStatus;
    private readonly StackPanel _hudMetrics;
    private readonly TextBlock _hudHint;
    private readonly Button _askButton;
    private readonly Border _handPipCard;
    private readonly Image _handPipImage;
    private readonly TextBlock _handPipStatus;
    private readonly global::Avalonia.Controls.Shapes.Ellipse _handPipDot;

    private readonly DispatcherTimer _animTimer;
    private readonly DispatcherTimer _tourTimer;

    private IFlowsheet? _flowsheet;
    private UdpClient? _udp;
    private CancellationTokenSource? _udpCts;
    private CancellationTokenSource? _pipCts;
    private Process? _handProcess;
    private bool _usingExternalHandServer;
    private DateTime _lastGestureAt = DateTime.MinValue;
    private string _activeGestureText = "";
    private static readonly HttpClient PipHttp = new() { Timeout = TimeSpan.FromSeconds(1.8) };

    public event Action<string>? ObjectSelected;

    public Flowsheet3DExplorerControl()
    {
        RowDefinitions = new RowDefinitions("Auto,*");
        Background = new SolidColorBrush(Color.Parse("#0B1120"));

        // ── Top Toolbar ────────────────────────────────────────────────────────────────────
        var prevBtn = ToolbarButton(MaterialIconKind.SkipPrevious, "Prev", "Previous process step (Left Arrow)", () => StepBy(-1));
        var nextBtn = ToolbarButton(MaterialIconKind.SkipNext, "Next", "Next process step (Right Arrow)", () => StepBy(1));

        _stepLabel = new TextBlock
        {
            Text = "No flowsheet loaded",
            Foreground = TextPrimary,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0),
            MaxWidth = 240,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        _tourToggle = new ToggleButton
        {
            Content = IconLabel(MaterialIconKind.PlayCircleOutline, "Auto-Tour"),
            Padding = new Thickness(9, 4),
            MinHeight = 0,
            Background = new SolidColorBrush(Color.Parse("#1E293B")),
            Foreground = TextPrimary,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center
        };
        ShadowAssist.SetShadowDepth(_tourToggle, ShadowDepth.Depth0);
        ToolTip.SetTip(_tourToggle, "Automatically fly step-by-step from feed to product (Space)");
        _tourToggle.Checked += (_, _) => SetAutoTour(true);
        _tourToggle.Unchecked += (_, _) => SetAutoTour(false);

        _colorModeBox = new ComboBox
        {
            ItemsSource = new[] { "Temperature", "Vapor Fraction", "Pressure", "Type" },
            SelectedIndex = 0,
            FontSize = 11,
            MinWidth = 126,
            Background = new SolidColorBrush(Color.Parse("#1E293B")),
            Foreground = TextPrimary,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center
        };
        _colorModeBox.SelectionChanged += (_, _) =>
        {
            _viewport.ColorMode = _colorModeBox.SelectedIndex switch
            {
                0 => FlowColorMode.Temperature,
                1 => FlowColorMode.VaporFraction,
                2 => FlowColorMode.Pressure,
                _ => FlowColorMode.Type
            };
            _viewport.InvalidateVisual();
        };

        var isoBtn = CompactPresetButton("Iso", () => _viewport.SetPreset(CameraPreset.Iso));
        var topBtn = CompactPresetButton("Top", () => _viewport.SetPreset(CameraPreset.Top));
        var frontBtn = CompactPresetButton("Front", () => _viewport.SetPreset(CameraPreset.Front));
        var fitBtn = CompactPresetButton("Fit", () => _viewport.FitAll());

        _handToggle = new ToggleButton
        {
            Content = IconLabel(MaterialIconKind.HandBackRightOutline, "Hand Control"),
            Padding = new Thickness(9, 4),
            MinHeight = 0,
            Background = new SolidColorBrush(Color.Parse("#1E293B")),
            Foreground = TextPrimary,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center
        };
        ShadowAssist.SetShadowDepth(_handToggle, ShadowDepth.Depth0);
        ToolTip.SetTip(_handToggle, "Start/stop MediaPipe webcam hand-gesture tracking (pinch=zoom, palm=rotate, swipe=step)");
        _handToggle.Checked += (_, _) => StartHandSidecar();
        _handToggle.Unchecked += (_, _) => StopHandSidecar();

        _gestureIcon = new MaterialIcon
        {
            Kind = MaterialIconKind.LanConnect,
            Width = 14,
            Height = 14,
            Foreground = TextMuted,
            VerticalAlignment = VerticalAlignment.Center
        };
        _gesturePill = new TextBlock
        {
            Text = $"UDP :{GestureUdpPort}",
            FontSize = 11,
            Foreground = TextMuted,
            VerticalAlignment = VerticalAlignment.Center
        };
        _gestureBadgeBorder = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#162033")),
            BorderBrush = BarBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(8, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children = { _gestureIcon, _gesturePill }
            }
        };

        var toolbarWrap = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        void AddBarItem(Control c)
        {
            c.Margin = new Thickness(0, 2, 6, 2);
            toolbarWrap.Children.Add(c);
        }

        AddBarItem(prevBtn);
        AddBarItem(_stepLabel);
        AddBarItem(nextBtn);
        AddBarItem(_tourToggle);
        AddBarItem(new TextBlock
        {
            Text = "Color:",
            Foreground = TextMuted,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 2, 0)
        });
        AddBarItem(_colorModeBox);
        AddBarItem(isoBtn);
        AddBarItem(topBtn);
        AddBarItem(frontBtn);
        var modelsBtn = ToolbarButton(MaterialIconKind.CubeSend, "3D Models",
            "Generate custom .glb equipment via 3D Creator API or reload Assets/Models3D",
            () => _ = OpenModel3DGeneratorDialogAsync());

        var labelsLabel = new TextBlock { Text = "Labels: Side List", FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        var labelsBtn = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children =
                {
                    new MaterialIcon { Kind = MaterialIconKind.FormatListBulleted, Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center },
                    labelsLabel
                }
            },
            Background = new SolidColorBrush(Color.Parse("#1E293B")),
            Foreground = TextPrimary,
            BorderBrush = BarBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 4),
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        ShadowAssist.SetShadowDepth(labelsBtn, ShadowDepth.Depth0);
        ToolTip.SetTip(labelsBtn, "Cycle 3D equipment index: Left Side List + Active Link / All Leader Lines / Off");
        labelsBtn.Click += (_, _) =>
        {
            _viewport.LabelDisplayMode = _viewport.LabelDisplayMode switch
            {
                LabelMode.SideList => LabelMode.AllLines,
                LabelMode.AllLines => LabelMode.Off,
                _ => LabelMode.SideList
            };
            labelsLabel.Text = _viewport.LabelDisplayMode switch
            {
                LabelMode.SideList => "Labels: Side List",
                LabelMode.AllLines => "Labels: All Lines",
                _ => "Labels: Off"
            };
            _viewport.InvalidateVisual();
        };

        AddBarItem(fitBtn);
        AddBarItem(labelsBtn);
        AddBarItem(modelsBtn);
        AddBarItem(_handToggle);
        AddBarItem(_gestureBadgeBorder);

        var toolbar = new Border
        {
            Background = BarBg,
            BorderBrush = BarBorder,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 6),
            Child = toolbarWrap
        };
        Children.Add(toolbar);

        // ── Main 3D Viewport + Floating HUD Overlay ────────────────────────────────────────
        var stage = new Grid();
        Grid.SetRow(stage, 1);

        _viewport = new Flow3DViewport();
        _viewport.SelectedStepChanged += OnSelectedStepChanged;
        stage.Children.Add(_viewport);

        // Floating Legend (bottom-left) + Step Inspector HUD (bottom-right) in a non-overlapping bottom row
        var legendText = new TextBlock
        {
            Text = "Mouse: Drag = Orbit · Wheel = Zoom · Click = Select · Double-Click = Focus · Esc = Full View\n" +
                   "Hands: Pinch = Zoom · Palm = Rotate · Swipe = Step",
            FontSize = 10,
            Foreground = TextMuted,
            TextWrapping = TextWrapping.Wrap
        };
        var legendCard = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#C00B1120")),
            BorderBrush = new SolidColorBrush(Color.Parse("#1E293B")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(9, 6),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            MaxWidth = 300,
            IsHitTestVisible = false,
            Child = legendText
        };

        // Floating Step Inspector HUD Card (bottom-right)
        _hudStepBadge = new TextBlock
        {
            Text = "STEP 1",
            FontSize = 10,
            FontWeight = FontWeight.Bold,
            Foreground = AccentBrush
        };
        _hudStatus = new TextBlock
        {
            Text = "",
            FontSize = 10,
            FontWeight = FontWeight.SemiBold,
            Foreground = OkBrush,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var hudToggleIcon = new MaterialIcon
        {
            Kind = MaterialIconKind.ChevronDown,
            Width = 15,
            Height = 15,
            Foreground = TextMuted
        };
        var hudToggleBtn = new Button
        {
            Content = hudToggleIcon,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(4, 1),
            MinWidth = 0,
            MinHeight = 0,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTip.SetTip(hudToggleBtn, "Collapse / Expand Step Details Card");

        var hudCloseBtn = new Button
        {
            Content = new MaterialIcon { Kind = MaterialIconKind.Close, Width = 14, Height = 14, Foreground = TextMuted },
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(4, 1),
            MinWidth = 0,
            MinHeight = 0,
            Margin = new Thickness(2, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTip.SetTip(hudCloseBtn, "Close & Deselect (Esc)");
        hudCloseBtn.Click += (_, _) =>
        {
            _viewport.ClearSelection();
            _viewport.FitAll();
        };

        var hudTopRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto") };
        hudTopRow.Children.Add(_hudStepBadge);
        Grid.SetColumn(_hudStatus, 1);
        hudTopRow.Children.Add(_hudStatus);
        Grid.SetColumn(hudToggleBtn, 2);
        hudTopRow.Children.Add(hudToggleBtn);
        Grid.SetColumn(hudCloseBtn, 3);
        hudTopRow.Children.Add(hudCloseBtn);

        _hudTitle = new TextBlock
        {
            Text = "Select a step",
            FontSize = 15,
            FontWeight = FontWeight.Bold,
            Foreground = TextPrimary,
            TextWrapping = TextWrapping.Wrap
        };
        _hudType = new TextBlock
        {
            Text = "",
            FontSize = 11,
            Foreground = TextMuted
        };
        _hudMetrics = new StackPanel { Spacing = 3, Margin = new Thickness(0, 6, 0, 4) };
        _hudHint = new TextBlock
        {
            Text = "",
            FontSize = 10.5,
            Foreground = WarnBrush,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false
        };

        _askButton = new Button
        {
            Content = IconLabel(MaterialIconKind.AutoAwesome, "Ask Assistant about this step"),
            Background = AccentFill,
            Foreground = Brushes.White,
            BorderBrush = AccentBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 5),
            Margin = new Thickness(0, 6, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        _askButton.Click += (_, _) => AskAssistantAboutFocusedStep();

        var zoomToBtn = new Button
        {
            Content = IconLabel(MaterialIconKind.MagnifyPlusOutline, "Zoom to this"),
            Background = new SolidColorBrush(Color.Parse("#1E293B")),
            Foreground = TextPrimary,
            BorderBrush = BarBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 5),
            Margin = new Thickness(0, 6, 0, 0)
        };
        ShadowAssist.SetShadowDepth(zoomToBtn, ShadowDepth.Depth0);
        zoomToBtn.Click += (_, _) =>
        {
            if (_viewport.SelectedIndex >= 0)
                _viewport.SelectStep(_viewport.SelectedIndex, flyTo: true);
        };

        var hudBtnRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 6
        };
        hudBtnRow.Children.Add(zoomToBtn);
        Grid.SetColumn(_askButton, 1);
        hudBtnRow.Children.Add(_askButton);

        var hudDetailsBody = new StackPanel
        {
            Spacing = 2,
            Children = { _hudType, _hudMetrics, _hudHint, hudBtnRow }
        };
        hudToggleBtn.Click += (_, _) =>
        {
            var collapsed = hudDetailsBody.IsVisible;
            hudDetailsBody.IsVisible = !collapsed;
            hudToggleIcon.Kind = collapsed ? MaterialIconKind.ChevronUp : MaterialIconKind.ChevronDown;
        };

        var hudStack = new StackPanel { Spacing = 2 };
        hudStack.Children.Add(hudTopRow);
        hudStack.Children.Add(_hudTitle);
        hudStack.Children.Add(hudDetailsBody);

        _hudCard = new Border
        {
            Background = CardBg,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 10),
            Width = 276,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = hudStack
        };

        var bottomOverlay = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 10,
            Margin = new Thickness(12),
            VerticalAlignment = VerticalAlignment.Bottom
        };
        bottomOverlay.Children.Add(legendCard);
        Grid.SetColumn(_hudCard, 1);
        bottomOverlay.Children.Add(_hudCard);
        stage.Children.Add(bottomOverlay);

        // Floating top-center "Back to Full View (Esc)" pill whenever zoomed into a specific equipment
        var exitFocusBtn = new Button
        {
            Content = IconLabel(MaterialIconKind.ArrowLeft, "Back to Full Plant View (Esc)"),
            Background = new SolidColorBrush(Color.Parse("#E60369A1")),
            Foreground = Brushes.White,
            BorderBrush = AccentBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(14, 6),
            Margin = new Thickness(0, 12, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            IsVisible = false
        };
        ShadowAssist.SetShadowDepth(exitFocusBtn, ShadowDepth.Depth0);
        exitFocusBtn.Click += (_, _) =>
        {
            _viewport.ClearSelection();
            _viewport.FitAll();
        };
        _viewport.FocusStateChanged += focused => exitFocusBtn.IsVisible = focused;
        stage.Children.Add(exitFocusBtn);

        // Live Neural Hand Camera Picture-in-Picture (PiP) card at top-right of the 3D canvas
        _handPipDot = new global::Avalonia.Controls.Shapes.Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = OkBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        _handPipStatus = new TextBlock
        {
            Text = "LIVE HAND CAM",
            FontSize = 10.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = TextPrimary,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var pipCloseBtn = new Button
        {
            Content = new MaterialIcon { Kind = MaterialIconKind.Close, Width = 13, Height = 13, Foreground = TextMuted },
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(3, 1),
            MinWidth = 0,
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTip.SetTip(pipCloseBtn, "Hide live hand camera preview");
        pipCloseBtn.Click += (_, _) => _handToggle.IsChecked = false;

        var pipHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 6 };
        pipHeader.Children.Add(_handPipDot);
        Grid.SetColumn(_handPipStatus, 1);
        pipHeader.Children.Add(_handPipStatus);
        Grid.SetColumn(pipCloseBtn, 2);
        pipHeader.Children.Add(pipCloseBtn);

        _handPipImage = new Image
        {
            Width = 224,
            Height = 148,
            Stretch = Stretch.UniformToFill
        };
        var pipImageFrame = new Border
        {
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            Background = new SolidColorBrush(Color.Parse("#020617")),
            BorderBrush = BarBorder,
            BorderThickness = new Thickness(1),
            Child = _handPipImage
        };
        var pipHint = new TextBlock
        {
            Text = "Palm: Orbit · Pinch: Zoom · Peace: Pan/Tour\nPoint: Step · Thumb Up/Dn: Iso/Top · Fist: Fit",
            FontSize = 9.5,
            Foreground = TextMuted,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 13
        };
        _handPipCard = new Border
        {
            Background = CardBg,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(8, 7),
            Width = 242,
            Margin = new Thickness(12, 12, 12, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            IsVisible = false,
            Child = new StackPanel
            {
                Spacing = 5,
                Children = { pipHeader, pipImageFrame, pipHint }
            }
        };
        stage.Children.Add(_handPipCard);

        Children.Add(stage);

        // ── Timers & Lifecycle ─────────────────────────────────────────────────────────────
        _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) }; // ~30 FPS
        _animTimer.Tick += (_, _) =>
        {
            if (!IsVisible) return;
            _viewport.TickAnimation(0.033);
            UpdateGesturePillDecay();
        };

        _tourTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
        _tourTimer.Tick += (_, _) => StepBy(1);

        Focusable = true;
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Right) { StepBy(1); e.Handled = true; }
            else if (e.Key == Key.Left) { StepBy(-1); e.Handled = true; }
            else if (e.Key == Key.R || e.Key == Key.Escape) { _viewport.ClearSelection(); _viewport.FitAll(); e.Handled = true; }
            else if (e.Key == Key.Space) { _tourToggle.IsChecked = !(_tourToggle.IsChecked == true); e.Handled = true; }
        };

        AttachedToVisualTree += (_, _) =>
        {
            _animTimer.Start();
            StartUdpListener();
            if (_flowsheet != null) RefreshScene();
            _ = AutoAttachHostedHandServerAsync();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _animTimer.Stop();
            _tourTimer.Stop();
            StopUdpListener();
            StopHandPipLoop();
            StopHandSidecar();
        };
    }

    public void FitView() => _viewport.FitAll();

    public void ExitSelectionAndFit()
    {
        _viewport.ClearSelection();
        _viewport.FitAll();
    }

    public void SetFlowsheet(IFlowsheet? flowsheet)
    {
        _flowsheet = flowsheet;
        RefreshScene();
    }

    public void RefreshScene()
    {
        var nodes = BuildSceneNodes(_flowsheet, out var edges);
        _viewport.SetScene(nodes, edges);
        UpdateStepHud();
    }

    public void StepBy(int delta)
    {
        if (_viewport.StepCount == 0) return;
        var next = (_viewport.SelectedIndex + delta) % _viewport.StepCount;
        if (next < 0) next += _viewport.StepCount;
        _viewport.SelectStep(next, flyTo: true);
    }

    public void FocusByTag(string tagOrName)
    {
        if (string.IsNullOrWhiteSpace(tagOrName)) return;
        _viewport.SelectByTag(tagOrName, flyTo: true);
    }

    private void SetAutoTour(bool on)
    {
        _tourToggle.Background = new SolidColorBrush(Color.Parse(on ? "#0369A1" : "#1E293B"));
        if (on)
        {
            if (_viewport.StepCount > 0 && _viewport.SelectedIndex < 0)
                _viewport.SelectStep(0, flyTo: true);
            _tourTimer.Start();
        }
        else
        {
            _tourTimer.Stop();
        }
    }

    private void OnSelectedStepChanged(Flow3DNode? node)
    {
        UpdateStepHud();
        if (node != null)
            ObjectSelected?.Invoke(node.Name);
    }

    private void UpdateStepHud()
    {
        var node = _viewport.SelectedNode;
        var total = _viewport.StepCount;
        if (node == null || total == 0)
        {
            _stepLabel.Text = total == 0 ? "No objects in flowsheet" : $"{total} Objects · Click any item";
            _hudCard.IsVisible = false;
            return;
        }

        _hudCard.IsVisible = true;
        _stepLabel.Text = $"Step {node.StepIndex + 1} / {total} · {node.Tag}";
        _hudStepBadge.Text = $"STEP {node.StepIndex + 1} OF {total}";
        _hudTitle.Text = node.Tag;
        _hudType.Text = node.TypeLabel;
        _hudStatus.Text = node.HasError ? "ERROR" : node.IsCalculated ? "SOLVED" : "PENDING";
        _hudStatus.Foreground = node.HasError ? DangerBrush : node.IsCalculated ? OkBrush : WarnBrush;

        _hudMetrics.Children.Clear();
        foreach (var (k, v) in node.Metrics)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
            row.Children.Add(new TextBlock { Text = k, FontSize = 11, Foreground = TextMuted });
            var val = new TextBlock
            {
                Text = v,
                FontSize = 11,
                Foreground = TextPrimary,
                FontWeight = FontWeight.Medium,
                HorizontalAlignment = HorizontalAlignment.Right,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(val, 1);
            row.Children.Add(val);
            _hudMetrics.Children.Add(row);
        }

        if (!string.IsNullOrWhiteSpace(node.ErrorMessage))
        {
            _hudHint.Text = node.ErrorMessage;
            _hudHint.IsVisible = true;
        }
        else
        {
            _hudHint.IsVisible = false;
        }

        _askButton.IsVisible = DWSIM.GlobalSettings.Settings.AskAssistant != null && _flowsheet != null;
    }

    private void AskAssistantAboutFocusedStep()
    {
        var node = _viewport.SelectedNode;
        if (_flowsheet == null || node == null) return;
        var prompt = string.IsNullOrWhiteSpace(node.ErrorMessage)
            ? $"Explain step {node.StepIndex + 1} ({node.Tag}, {node.TypeLabel}) in this flowsheet, including its operating conditions and role in the process."
            : $"Help me diagnose the error on {node.Tag} ({node.TypeLabel}): {node.ErrorMessage}";
        DWSIM.GlobalSettings.Settings.AskAssistant?.Invoke(_flowsheet, node.Name, prompt);
    }

    private static readonly HttpClient ApiHttp = new() { Timeout = TimeSpan.FromMinutes(5) };

    private async Task OpenModel3DGeneratorDialogAsync()
    {
        var categories = new[]
        {
            "column", "vessel", "reactor", "exchanger", "heater",
            "cooler", "pump", "valve", "manifold", "unit", "stream", "energy"
        };
        var defaultCat = _viewport.SelectedNode != null
            ? Flow3DViewport.CategoryForKind(_viewport.SelectedNode.Kind)
            : "column";

        var catBox = new ComboBox
        {
            ItemsSource = categories,
            SelectedItem = categories.Contains(defaultCat) ? defaultCat : "column",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var promptBox = new TextBox
        {
            Text = $"Industrial chemical engineering {defaultCat}, brushed stainless steel PBR CAD 3D model",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 68
        };
        catBox.SelectionChanged += (_, _) =>
        {
            if (catBox.SelectedItem is string c)
                promptBox.Text = $"Industrial chemical engineering {c}, brushed stainless steel PBR CAD 3D model";
        };
        var status = new TextBlock
        {
            Text = $"Custom .glb folder: {GlbLoader.GetUserModelsDir()}",
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.Parse("#475569")),
            TextWrapping = TextWrapping.Wrap
        };
        var genBtn = new Button
        {
            Content = "Generate via 3D Creator API",
            Background = AccentFill,
            Foreground = Brushes.White,
            Padding = new Thickness(12, 6)
        };
        var reloadBtn = new Button
        {
            Content = "Reload .glb models",
            Padding = new Thickness(10, 6)
        };

        var dlg = new Window
        {
            Title = "LOCAL-DWSIM 3D Equipment Models (.glb)",
            Width = 520,
            Height = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        reloadBtn.Click += (_, _) =>
        {
            GlbLoader.ClearCache();
            RefreshScene();
            status.Text = "Reloaded all .glb equipment models and snapped pipe connections.";
        };

        genBtn.Click += async (_, _) =>
        {
            var cat = catBox.SelectedItem as string ?? "column";
            genBtn.IsEnabled = false;
            status.Text = $"Generating {cat}.glb via http://localhost:5834/api/3d/generate …";
            try
            {
                var payload = JsonSerializer.Serialize(new { category = cat, prompt = promptBox.Text ?? "" });
                using var req = new HttpRequestMessage(HttpMethod.Post, "http://localhost:5834/api/3d/generate")
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                using var resp = await ApiHttp.SendAsync(req);
                var body = await resp.Content.ReadAsStringAsync();
                if (!resp.IsSuccessStatusCode)
                    throw new InvalidOperationException(body);

                GlbLoader.ClearCache();
                RefreshScene();
                status.Text = $"Saved and loaded new {cat}.glb with updated flush pipe nozzles!";
            }
            catch (Exception ex)
            {
                status.Text = "3D generation failed: " + ex.Message;
            }
            finally
            {
                genBtn.IsEnabled = true;
            }
        };

        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { reloadBtn, genBtn }
        };

        var root = new StackPanel { Spacing = 10, Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = "Equipment category", FontSize = 11, FontWeight = FontWeight.SemiBold });
        root.Children.Add(catBox);
        root.Children.Add(new TextBlock { Text = "Prompt (sent to your configured Hunyuan3D / TRELLIS / CAD 3D API)", FontSize = 11, FontWeight = FontWeight.SemiBold });
        root.Children.Add(promptBox);
        root.Children.Add(status);
        root.Children.Add(btnRow);
        dlg.Content = root;

        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner != null) await dlg.ShowDialog(owner);
        else dlg.Show();
    }

    // ── Live MediaPipe Hand-Gesture UDP Bridge & Sidecar ───────────────────────────────────

    private void StartUdpListener()
    {
        if (_udp != null) return;
        try
        {
            var udp = new UdpClient();
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Loopback, GestureUdpPort));
            _udp = udp;
            _udpCts = new CancellationTokenSource();
            var ct = _udpCts.Token;
            _ = Task.Run(() => ReceiveUdpLoopAsync(udp, ct), CancellationToken.None);
            SetGesturePill(MaterialIconKind.LanConnect, $"Bridge :{GestureUdpPort}", TextMuted);
        }
        catch (Exception ex)
        {
            SetGesturePill(MaterialIconKind.AlertCircleOutline, "Bridge unavailable: " + ex.Message, WarnBrush);
        }
    }

    private void StopUdpListener()
    {
        try { _udpCts?.Cancel(); } catch { }
        try { _udp?.Close(); _udp?.Dispose(); } catch { }
        _udp = null;
        _udpCts?.Dispose();
        _udpCts = null;
    }

    private async Task ReceiveUdpLoopAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(ct);
                var json = Encoding.UTF8.GetString(result.Buffer);
                Dispatcher.UIThread.Post(() => ApplyGestureCommand(json));
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { await Task.Delay(50, ct); }
        }
    }

    /// <summary>Applies a single JSON gesture/camera command (from UDP or an automated test).</summary>
    public bool ApplyGestureCommand(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (string.IsNullOrWhiteSpace(type)) return false;

            _lastGestureAt = DateTime.UtcNow;

            switch (type.ToLowerInvariant())
            {
                case "orbit":
                {
                    var dyaw = root.TryGetProperty("dyaw", out var y) ? y.GetDouble() : 0.0;
                    var dpitch = root.TryGetProperty("dpitch", out var p) ? p.GetDouble() : 0.0;
                    _viewport.ApplyOrbitDelta(dyaw, dpitch);
                    ShowGestureBadge(MaterialIconKind.RotateOrbit, "Rotating 3D view", AccentBrush);
                    return true;
                }
                case "zoom":
                {
                    var delta = root.TryGetProperty("delta", out var d) ? d.GetDouble() : 0.0;
                    if (Math.Abs(delta) < 1e-6 && root.TryGetProperty("factor", out var fEl))
                    {
                        var factor = Math.Clamp(fEl.GetDouble(), 0.2, 5.0);
                        delta = Math.Log(factor);
                    }
                    _viewport.ApplyZoomDelta(delta);
                    ShowGestureBadge(
                        delta < 0 ? MaterialIconKind.MagnifyPlusOutline : MaterialIconKind.MagnifyMinusOutline,
                        delta < 0 ? "Pinch Zoom In" : "Pinch Zoom Out",
                        OkBrush);
                    return true;
                }
                case "pan":
                {
                    var dx = root.TryGetProperty("dx", out var x) ? x.GetDouble() : 0.0;
                    var dy = root.TryGetProperty("dy", out var y) ? y.GetDouble() : 0.0;
                    _viewport.ApplyPanDelta(dx, dy);
                    ShowGestureBadge(MaterialIconKind.ArrowAll, "Panning", AccentBrush);
                    return true;
                }
                case "step":
                {
                    var dir = root.TryGetProperty("dir", out var d) ? d.GetInt32() : 1;
                    StepBy(dir >= 0 ? 1 : -1);
                    ShowGestureBadge(
                        dir >= 0 ? MaterialIconKind.ArrowRightCircleOutline : MaterialIconKind.ArrowLeftCircleOutline,
                        dir >= 0 ? "Swipe Next Step" : "Swipe Prev Step",
                        OkBrush);
                    return true;
                }
                case "focus":
                {
                    var tag = root.TryGetProperty("tag", out var tg) ? tg.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(tag)) FocusByTag(tag);
                    ShowGestureBadge(MaterialIconKind.CrosshairsGps, $"Focus: {tag}", AccentBrush);
                    return true;
                }
                case "view":
                {
                    var preset = (root.TryGetProperty("preset", out var pr) ? pr.GetString() : "iso")?.ToLowerInvariant();
                    if (preset == "top") _viewport.SetPreset(CameraPreset.Top);
                    else if (preset == "front") _viewport.SetPreset(CameraPreset.Front);
                    else if (preset == "fit") _viewport.FitAll();
                    else _viewport.SetPreset(CameraPreset.Iso);
                    ShowGestureBadge(MaterialIconKind.CubeOutline, $"View: {preset}", AccentBrush);
                    return true;
                }
                case "reset":
                {
                    _viewport.FitAll();
                    ShowGestureBadge(MaterialIconKind.Refresh, "Camera Reset", AccentBrush);
                    return true;
                }
                case "tour":
                {
                    var on = root.TryGetProperty("on", out var o) ? o.GetBoolean() : !(_tourToggle.IsChecked == true);
                    _tourToggle.IsChecked = on;
                    ShowGestureBadge(MaterialIconKind.PlayCircleOutline, on ? "Auto-Tour ON" : "Auto-Tour OFF", OkBrush);
                    return true;
                }
                case "labels":
                {
                    _viewport.LabelDisplayMode = _viewport.LabelDisplayMode switch
                    {
                        LabelMode.SideList => LabelMode.AllLines,
                        LabelMode.AllLines => LabelMode.Off,
                        _ => LabelMode.SideList
                    };
                    _viewport.FitAll();
                    ShowGestureBadge(MaterialIconKind.FormatListBulleted, $"Labels: {_viewport.LabelDisplayMode}", AccentBrush);
                    return true;
                }
                case "status":
                {
                    var msg = root.TryGetProperty("message", out var m) ? m.GetString() : null;
                    var gesture = root.TryGetProperty("gesture", out var g) ? g.GetString() : null;
                    var hands = root.TryGetProperty("hands", out var h) ? h.GetInt32() : 0;
                    var cleanMsg = StripLeadingEmoji(msg);
                    var text = !string.IsNullOrWhiteSpace(cleanMsg)
                        ? cleanMsg
                        : hands > 0
                            ? $"{gesture ?? "tracking"} ({hands} hand{(hands == 1 ? "" : "s")})"
                            : "Hand camera ready";
                    ShowGestureBadge(
                        hands > 0 ? MaterialIconKind.HandBackRightOutline : MaterialIconKind.CameraOutline,
                        text,
                        hands > 0 ? OkBrush : AccentBrush);
                    if (_handPipCard.IsVisible)
                    {
                        _handPipStatus.Text = text;
                        _handPipDot.Fill = hands > 0 ? OkBrush : AccentBrush;
                    }
                    return true;
                }
            }
        }
        catch
        {
            // Ignore malformed UDP packets.
        }
        return false;
    }

    private static string StripLeadingEmoji(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var trimmed = text.Trim();
        var i = 0;
        while (i < trimmed.Length && (char.IsSurrogate(trimmed[i]) || trimmed[i] > 0x2000 || trimmed[i] == ' '))
            i++;
        return i < trimmed.Length ? trimmed[i..].Trim() : trimmed;
    }

    private void SetGesturePill(MaterialIconKind icon, string text, IBrush brush)
    {
        _gestureIcon.Kind = icon;
        _gestureIcon.Foreground = brush;
        _gesturePill.Text = text;
        _gesturePill.Foreground = brush;
    }

    private void ShowGestureBadge(MaterialIconKind icon, string text, IBrush brush)
    {
        _activeGestureText = text;
        SetGesturePill(icon, text, brush);
    }

    private void UpdateGesturePillDecay()
    {
        if (string.IsNullOrEmpty(_activeGestureText)) return;
        if ((DateTime.UtcNow - _lastGestureAt).TotalSeconds < 4.0) return;
        _activeGestureText = "";
        var running = _usingExternalHandServer || _handProcess is { HasExited: false };
        SetGesturePill(
            running ? MaterialIconKind.CameraOutline : MaterialIconKind.LanConnect,
            running ? "Hand camera active" : $"Bridge :{GestureUdpPort}",
            running ? OkBrush : TextMuted);
    }

    private async Task AutoAttachHostedHandServerAsync()
    {
        try
        {
            using var resp = await PipHttp.GetAsync("http://127.0.0.1:5837/health");
            if (!resp.IsSuccessStatusCode) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_handToggle.IsChecked != true)
                    _handToggle.IsChecked = true;
            });
        }
        catch { }
    }

    private void StartHandPipLoop()
    {
        StopHandPipLoop();
        _handPipCard.IsVisible = true;
        _handPipStatus.Text = "Connecting live camera…";
        _handPipDot.Fill = AccentBrush;
        var cts = new CancellationTokenSource();
        _pipCts = cts;
        var ct = cts.Token;

        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var resp = await PipHttp.GetAsync("http://127.0.0.1:5837/snapshot", ct);
                    if (resp.IsSuccessStatusCode)
                    {
                        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                        if (bytes.Length > 256)
                        {
                            using var ms = new MemoryStream(bytes);
                            var bmp = new global::Avalonia.Media.Imaging.Bitmap(ms);
                            Dispatcher.UIThread.Post(() =>
                            {
                                if (ct.IsCancellationRequested) { bmp.Dispose(); return; }
                                var old = _handPipImage.Source as IDisposable;
                                _handPipImage.Source = bmp;
                                old?.Dispose();
                            });
                        }
                    }
                }
                catch (OperationCanceledException) { break; }
                catch { }
                try { await Task.Delay(80, ct); } catch { break; }
            }
        }, ct);
    }

    private void StopHandPipLoop()
    {
        var cts = _pipCts;
        _pipCts = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }
        _handPipCard.IsVisible = false;
    }

    private void StartHandSidecar()
    {
        _handToggle.Background = new SolidColorBrush(Color.Parse("#0369A1"));
        _ = StartHandSidecarOrAttachAsync();
    }

    private async Task StartHandSidecarOrAttachAsync()
    {
        // 1. If the hosted Neural Hand Server on :5837 is already live, attach cleanly without fighting for /dev/video*
        try
        {
            using var resp = await PipHttp.GetAsync("http://127.0.0.1:5837/health");
            if (resp.IsSuccessStatusCode)
            {
                _usingExternalHandServer = true;
                Dispatcher.UIThread.Post(() =>
                {
                    StartHandPipLoop();
                    ShowGestureBadge(MaterialIconKind.CameraOutline, "Live Neural Hand Cam active", OkBrush);
                });
                return;
            }
        }
        catch { }

        _usingExternalHandServer = false;
        if (_handProcess is { HasExited: false })
        {
            Dispatcher.UIThread.Post(StartHandPipLoop);
            return;
        }

        var (cfgPy, cfgScript, cfgCam, cfgPort) = ReadHandControlConfig();
        var script = (!string.IsNullOrWhiteSpace(cfgScript) && File.Exists(cfgScript))
            ? cfgScript
            : FindHandGestureScript();
        if (script == null)
        {
            Dispatcher.UIThread.Post(() =>
            {
                ShowGestureBadge(MaterialIconKind.AlertCircleOutline, "hand_gesture_server.py not found", WarnBrush);
                _handToggle.IsChecked = false;
            });
            return;
        }

        var python = (!string.IsNullOrWhiteSpace(cfgPy) && File.Exists(cfgPy))
            ? cfgPy
            : FindPythonExecutable();
        var targetPort = cfgPort > 0 ? cfgPort : GestureUdpPort;
        try
        {
            var psi = new ProcessStartInfo(python, $"\"{script}\" --camera {cfgCam} --port {targetPort} --http-port 5837")
            {
                WorkingDirectory = Path.GetDirectoryName(script) ?? Environment.CurrentDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            var proc = Process.Start(psi);
            if (proc == null)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    ShowGestureBadge(MaterialIconKind.AlertCircleOutline, "Could not start hand tracker", DangerBrush);
                    _handToggle.IsChecked = false;
                });
                return;
            }
            _handProcess = proc;
            Dispatcher.UIThread.Post(() =>
            {
                StartHandPipLoop();
                ShowGestureBadge(MaterialIconKind.CameraOutline, "Starting Neural Hand camera…", AccentBrush);
            });

            _ = Task.Run(async () =>
            {
                var err = await proc.StandardError.ReadToEndAsync();
                await proc.WaitForExitAsync();
                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(_handProcess, proc))
                    {
                        _handProcess = null;
                        if (_handToggle.IsChecked == true)
                        {
                            _handToggle.IsChecked = false;
                            var summary = FirstNonEmptyLine(err);
                            ShowGestureBadge(
                                MaterialIconKind.AlertCircleOutline,
                                string.IsNullOrWhiteSpace(summary)
                                    ? "Hand tracker stopped (check webcam/MediaPipe)"
                                    : summary,
                                WarnBrush);
                        }
                    }
                });
            });
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                ShowGestureBadge(MaterialIconKind.AlertCircleOutline, ex.Message, DangerBrush);
                _handToggle.IsChecked = false;
            });
        }
    }

    private void StopHandSidecar()
    {
        _handToggle.Background = new SolidColorBrush(Color.Parse("#1E293B"));
        StopHandPipLoop();
        _usingExternalHandServer = false;
        var proc = _handProcess;
        _handProcess = null;
        if (proc != null)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            try { proc.Dispose(); } catch { }
        }
        _activeGestureText = "";
        SetGesturePill(MaterialIconKind.LanConnect, $"Bridge :{GestureUdpPort}", TextMuted);
    }

    private static (string PythonPath, string ScriptPath, int CameraIndex, int UdpPort) ReadHandControlConfig()
    {
        try
        {
            var cfgPath = Environment.GetEnvironmentVariable("DWSIM_ASSISTANT_CONFIG");
            if (string.IsNullOrWhiteSpace(cfgPath))
                cfgPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DWSIM", "assistant.json");
            if (!File.Exists(cfgPath)) return ("", "", 0, GestureUdpPort);
            using var doc = JsonDocument.Parse(File.ReadAllText(cfgPath));
            var root = doc.RootElement;
            if (!root.TryGetProperty("HandControl", out var hc) && !root.TryGetProperty("handControl", out hc))
                return ("", "", 0, GestureUdpPort);
            string StrProp(string a, string b) =>
                hc.TryGetProperty(a, out var x) ? x.GetString() ?? "" :
                hc.TryGetProperty(b, out var y) ? y.GetString() ?? "" : "";
            int IntProp(string a, string b, int def) =>
                hc.TryGetProperty(a, out var x) && x.TryGetInt32(out var iv) ? iv :
                hc.TryGetProperty(b, out var y) && y.TryGetInt32(out var jv) ? jv : def;
            return (
                StrProp("PythonPath", "pythonPath"),
                StrProp("ScriptPath", "scriptPath"),
                IntProp("CameraIndex", "cameraIndex", 0),
                IntProp("UdpPort", "udpPort", GestureUdpPort));
        }
        catch
        {
            return ("", "", 0, GestureUdpPort);
        }
    }

    private static string? FindHandGestureScript()
    {
        var env = Environment.GetEnvironmentVariable("DWSIM_HAND_SCRIPT");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;

        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "hand_gesture_server.py"),
            Path.Combine(AppContext.BaseDirectory, "tools", "DWSIM.HandControl", "hand_gesture_server.py")
        };

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            candidates.Add(Path.Combine(dir.FullName, "tools", "DWSIM.HandControl", "hand_gesture_server.py"));
            if (File.Exists(Path.Combine(dir.FullName, "DWSIM.slnx"))) break;
            dir = dir.Parent;
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    private static string FindPythonExecutable()
    {
        var env = Environment.GetEnvironmentVariable("DWSIM_HAND_PYTHON");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var venvCandidates = new[]
        {
            Path.Combine(home, ".dwsim-hand-env", "bin", "python3"),
            Path.Combine(home, "hand_env", "bin", "python3"),
            Path.Combine(home, "voice_env", "bin", "python3"),
            Path.Combine(home, ".dwsim-hand-env", "Scripts", "python.exe")
        };
        return venvCandidates.FirstOrDefault(File.Exists) ?? (OperatingSystem.IsWindows() ? "python" : "python3");
    }

    private static string FirstNonEmptyLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        foreach (var raw in text.Split('\n').Reverse())
        {
            var line = raw.Trim();
            if (!string.IsNullOrEmpty(line))
                return line.Length > 72 ? line[..72] + "…" : line;
        }
        return "";
    }

    // ── Flowsheet -> 3D Scene Builder ──────────────────────────────────────────────────────

    private static List<Flow3DNode> BuildSceneNodes(IFlowsheet? fs, out List<Flow3DEdge> edges)
    {
        edges = new List<Flow3DEdge>();
        var nodes = new List<Flow3DNode>();
        if (fs == null || fs.SimulationObjects == null || fs.SimulationObjects.Count == 0)
            return nodes;

        var units = fs.FlowsheetOptions?.SelectedUnitSystem;
        var nf = fs.FlowsheetOptions?.NumberFormat ?? "G4";
        var byName = new Dictionary<string, Flow3DNode>(StringComparer.OrdinalIgnoreCase);

        var rawItems = new List<(ISimulationObject Obj, double X, double Y)>();
        foreach (var obj in fs.SimulationObjects.Values)
        {
            if (obj?.GraphicObject == null) continue;
            var go = obj.GraphicObject;
            var otype = go.ObjectType;
            // Skip purely decorative / non-process objects
            if (otype == ObjectType.GO_Text ||
                otype == ObjectType.GO_Table ||
                otype == ObjectType.GO_MasterTable ||
                otype == ObjectType.GO_SpreadsheetTable ||
                otype == ObjectType.GO_Image ||
                otype == ObjectType.GO_Rectangle ||
                otype == ObjectType.GO_Button ||
                otype == ObjectType.GO_Chart ||
                otype == ObjectType.GO_HTMLText ||
                otype == ObjectType.GO_FloatingTable)
                continue;

            rawItems.Add((obj, go.X + go.Width * 0.5, go.Y + go.Height * 0.5));
        }

        if (rawItems.Count == 0) return nodes;

        var minX = rawItems.Min(r => r.X);
        var maxX = rawItems.Max(r => r.X);
        var minY = rawItems.Min(r => r.Y);
        var maxY = rawItems.Max(r => r.Y);
        var cx = (minX + maxX) * 0.5;
        var spanX = Math.Max(140.0, maxX - minX);
        var spanY = Math.Max(60.0, maxY - minY);
        // Clean, airy horizontal plant footprint so every equipment unit and orthogonal pipe run breathes clearly
        var targetSpanX = Math.Clamp(5.0 + rawItems.Count * 0.56, 7.2, 13.2);
        var scaleX = targetSpanX / spanX;

        foreach (var (obj, rx, ry) in rawItems)
        {
            var go = obj.GraphicObject;
            var wx = (rx - cx) * scaleX;
            // normTop: 1.0 = TOP of flowsheet (overhead condensers / distillate / recycle), 0.0 = BOTTOM (reboilers / bottoms)
            var normTop = 1.0 - Math.Clamp((ry - minY) / spanY, 0.0, 1.0);

            var kind = ClassifyKind(obj, go.ObjectType);
            var tag = string.IsNullOrWhiteSpace(go.Tag) ? (obj.Name ?? "Object") : go.Tag;
            var lowerTag = tag.ToLowerInvariant();

            // Initial multi-tier 3D process plant vertical elevation (Y) + clean spine depth (Z)
            double wy;
            double wz = 0.0;
            switch (kind)
            {
                case Node3DKind.Column:
                    wy = 0.0;
                    wz = 0.0;
                    break;
                case Node3DKind.Reactor:
                    wy = 0.0;
                    wz = 0.0;
                    break;
                case Node3DKind.Vessel:
                    wy = (normTop > 0.68 || lowerTag.Contains("reflux") || lowerTag.Contains("overhead") || lowerTag.Contains("condenser"))
                        ? 1.65
                        : 0.0;
                    wz = 0.0;
                    break;
                case Node3DKind.EnergyStream:
                    wy = lowerTag.Contains("condenser") || lowerTag.Contains("overhead")
                        ? 2.60
                        : (lowerTag.Contains("reboiler") || lowerTag.Contains("bottom") ? 0.36 : 0.45 + normTop * 1.90);
                    wz = 0.95;
                    break;
                case Node3DKind.MaterialStream:
                    if (lowerTag.Contains("bottom"))
                        wy = 0.36;
                    else if (lowerTag.Contains("distillate") || lowerTag.Contains("overhead"))
                        wy = Math.Max(2.35, 0.35 + normTop * 2.25);
                    else
                        wy = 0.36 + normTop * 2.20;
                    wz = 0.0;
                    break;
                case Node3DKind.Rotating:
                    wy = normTop > 0.55 ? 1.45 : 0.0;
                    wz = 0.0;
                    break;
                default:
                    if (lowerTag.Contains("reboiler") || normTop < 0.30)
                        wy = 0.0;
                    else if (lowerTag.Contains("condenser"))
                        wy = 2.15;
                    else
                        wy = Math.Clamp((normTop - 0.16) * 2.30, 0.55, 2.25);
                    wz = 0.0;
                    break;
            }

            var node = new Flow3DNode
            {
                Name = obj.Name ?? "",
                Tag = tag,
                TypeLabel = FriendlyTypeName(obj, go.ObjectType),
                Kind = kind,
                X = wx,
                Z = wz,
                Y = wy,
                IsCalculated = go.Calculated,
                HasError = !string.IsNullOrWhiteSpace(obj.ErrorMessage),
                ErrorMessage = obj.ErrorMessage ?? ""
            };

            PopulateMetrics(obj, node, units, nf);
            nodes.Add(node);
            byName[node.Name] = node;
        }

        // Build directed edges from connectors (capturing exact port indices for top/bottom/feed nozzles)
        var edgeSet = new HashSet<(string, string)>();
        var inDegree = nodes.ToDictionary(n => n.Name, _ => 0, StringComparer.OrdinalIgnoreCase);
        var adj = nodes.ToDictionary(n => n.Name, _ => new List<string>(), StringComparer.OrdinalIgnoreCase);

        foreach (var (obj, _, _) in rawItems)
        {
            var srcName = obj.Name ?? "";
            if (!byName.TryGetValue(srcName, out var srcNode)) continue;
            var outs = obj.GraphicObject?.OutputConnectors;
            if (outs == null) continue;

            for (var outIdx = 0; outIdx < outs.Count; outIdx++)
            {
                var cp = outs[outIdx];
                if (cp == null || !cp.IsAttached || cp.AttachedConnector?.AttachedTo == null) continue;
                var dstGo = cp.AttachedConnector.AttachedTo;
                var dstName = dstGo.Name ?? "";
                if (string.Equals(srcName, dstName, StringComparison.OrdinalIgnoreCase)) continue;
                if (!byName.TryGetValue(dstName, out var dstNode)) continue;
                if (!edgeSet.Add((srcName, dstName))) continue;

                var toIdx = 0;
                if (dstGo.InputConnectors != null)
                {
                    for (var k = 0; k < dstGo.InputConnectors.Count; k++)
                    {
                        var icp = dstGo.InputConnectors[k];
                        if (icp?.IsAttached == true &&
                            string.Equals(icp.AttachedConnector?.AttachedFrom?.Name, srcName, StringComparison.OrdinalIgnoreCase))
                        {
                            toIdx = k;
                            break;
                        }
                    }
                }

                var isEnergy = srcNode.Kind == Node3DKind.EnergyStream || dstNode.Kind == Node3DKind.EnergyStream;
                var streamSource = srcNode.Kind == Node3DKind.MaterialStream ? srcNode
                    : dstNode.Kind == Node3DKind.MaterialStream ? dstNode : srcNode;

                edges.Add(new Flow3DEdge
                {
                    From = srcNode,
                    To = dstNode,
                    FromPortIndex = outIdx,
                    ToPortIndex = toIdx,
                    IsEnergy = isEnergy,
                    TemperatureK = streamSource.TemperatureK,
                    PressurePa = streamSource.PressurePa,
                    VaporFraction = streamSource.VaporFraction,
                    MassFlowKgS = streamSource.MassFlowKgS
                });

                adj[srcName].Add(dstName);
                inDegree[dstName]++;
            }
        }

        // ── Topology-aware PFD Layout Refinement (clean IN/OUT lanes, overhead recycle rack, utility lane) ──
        var hasColumns = nodes.Any(n => n.Kind == Node3DKind.Column);
        var overheadRackY = hasColumns ? 3.55 : 2.55;

        // 1. Identify backward/recycle streams and recycle blocks -> elevate onto clean overhead back pipe-rack
        var recycleNodes = new HashSet<Flow3DNode>();
        foreach (var n in nodes)
        {
            if (n.Tag.Contains("recycle", StringComparison.OrdinalIgnoreCase) ||
                n.TypeLabel.Contains("recycle", StringComparison.OrdinalIgnoreCase))
                recycleNodes.Add(n);
        }
        foreach (var e in edges)
        {
            if (e.IsEnergy) continue;
            if (e.From.X > e.To.X + 0.35)
            {
                if (e.From.Kind == Node3DKind.MaterialStream || e.From.Kind == Node3DKind.UnitGeneric)
                    recycleNodes.Add(e.From);
                if (e.To.Kind == Node3DKind.MaterialStream || e.To.Kind == Node3DKind.UnitGeneric)
                    recycleNodes.Add(e.To);
            }
        }
        foreach (var rn in recycleNodes)
        {
            var feedsColumn = edges.Any(e => !e.IsEnergy && ReferenceEquals(e.From, rn) && e.To.Kind == Node3DKind.Column);
            if (feedsColumn && rn.Kind == Node3DKind.MaterialStream)
            {
                // Return stream entering the upper-left feed manifold of a column
                rn.Y = 2.15;
                rn.Z = -0.35;
            }
            else if (rn.Kind == Node3DKind.MaterialStream)
            {
                rn.Y = overheadRackY + 0.15;
                rn.Z = -1.15;
            }
            else
            {
                // Recycle block sits cleanly on an elevated overhead steel platform above the columns
                rn.Y = overheadRackY - 0.15;
                rn.Z = -1.15;
            }
        }

        // 2. Align column direct material outlets (Port 0 = overhead distillate, Port 1 = bottoms) cleanly
        foreach (var e in edges)
        {
            if (e.IsEnergy) continue;
            if (e.From.Kind == Node3DKind.Column && e.To.Kind == Node3DKind.MaterialStream && !recycleNodes.Contains(e.To))
            {
                if (e.FromPortIndex == 0)
                {
                    // Overhead distillate stream: upper horizontal lane
                    e.To.Y = 2.10;
                    e.To.Z = 0.0;
                    // If this feeds a pump/exchanger immediately downstream, line up that unit cleanly!
                    var nextEdge = edges.FirstOrDefault(ne => !ne.IsEnergy && ReferenceEquals(ne.From, e.To));
                    if (nextEdge != null && nextEdge.To.Kind is Node3DKind.Rotating or Node3DKind.HeatExchanger or Node3DKind.Heater or Node3DKind.Cooler)
                    {
                        nextEdge.To.Y = 1.65;
                        nextEdge.To.Z = 0.0;
                        var afterEdge = edges.FirstOrDefault(ae => !ae.IsEnergy && ReferenceEquals(ae.From, nextEdge.To));
                        if (afterEdge != null && afterEdge.To.Kind == Node3DKind.MaterialStream)
                        {
                            afterEdge.To.Y = 2.10;
                            afterEdge.To.Z = 0.0;
                        }
                    }
                }
                else
                {
                    // Bottoms product stream: cleanly at the bottom-right base of the column
                    e.To.Y = 0.36;
                    e.To.Z = 0.0;
                }
            }
            else if (e.To.Kind == Node3DKind.Column && e.From.Kind == Node3DKind.MaterialStream && !recycleNodes.Contains(e.From))
            {
                // Primary feed entering left middle of column
                if (e.From.Y < 1.80) e.From.Y = 1.25;
                e.From.Z = 0.0;
            }
        }

        // 3. Snap every Energy Stream neatly into the front utility lane right beside its attached unit's port
        foreach (var e in edges)
        {
            if (!e.IsEnergy) continue;
            var es = e.From.Kind == Node3DKind.EnergyStream ? e.From : e.To;
            var unit = ReferenceEquals(es, e.From) ? e.To : e.From;
            var lt = es.Tag.ToLowerInvariant();
            if (unit.Kind == Node3DKind.Column)
            {
                var isCondenser = ReferenceEquals(unit, e.From) || lt.Contains("condenser");
                es.X = unit.X + 1.05;
                es.Y = isCondenser ? 2.55 : 0.34;
                es.Z = unit.Z + 0.95;
            }
            else
            {
                es.X = unit.X;
                es.Y = unit.Y + 0.30;
                es.Z = unit.Z + 0.95;
            }
        }

        // 4. Clean horizontal & depth separation so equipment meshes & pipe flanges never collide
        var spineNodes = nodes
            .Where(n => n.Kind != Node3DKind.EnergyStream && Math.Abs(n.Z) < 0.45)
            .OrderBy(n => n.X)
            .ToList();
        for (var i = 1; i < spineNodes.Count; i++)
        {
            var prev = spineNodes[i - 1];
            var cur = spineNodes[i];
            if (Math.Abs(cur.Y - prev.Y) < 0.95 && (cur.X - prev.X) < 1.15)
            {
                var shift = 1.15 - (cur.X - prev.X);
                for (var k = i; k < spineNodes.Count; k++)
                    spineNodes[k].X += shift;
            }
        }
        if (spineNodes.Count > 0)
        {
            var midX = (spineNodes.First().X + spineNodes.Last().X) * 0.5;
            foreach (var n in nodes) n.X -= midX;
        }
        // Re-snap Energy Streams onto their parent unit's updated X
        foreach (var e in edges)
        {
            if (!e.IsEnergy) continue;
            var es = e.From.Kind == Node3DKind.EnergyStream ? e.From : e.To;
            var unit = ReferenceEquals(es, e.From) ? e.To : e.From;
            var lt = es.Tag.ToLowerInvariant();
            if (unit.Kind == Node3DKind.Column)
            {
                var isCondenser = ReferenceEquals(unit, e.From) || lt.Contains("condenser");
                es.X = unit.X + 1.08;
                es.Y = isCondenser ? 2.55 : 0.34;
                es.Z = unit.Z + 1.05;
            }
            else
            {
                es.X = unit.X;
                es.Y = unit.Y + 0.30;
                es.Z = unit.Z + 1.05;
            }
        }
        for (var i = 0; i < nodes.Count; i++)
        {
            for (var j = i + 1; j < nodes.Count; j++)
            {
                var a = nodes[i];
                var b = nodes[j];
                var dx = b.X - a.X;
                var dy = b.Y - a.Y;
                var dz = b.Z - a.Z;
                if (Math.Abs(dx) < 0.85 && Math.Abs(dy) < 0.65 && Math.Abs(dz) < 0.70)
                {
                    var push = (0.82 - Math.Abs(dz)) * 0.55;
                    if (b.Kind is Node3DKind.Column or Node3DKind.Reactor)
                        a.Z += (a.Z >= b.Z ? push : -push);
                    else
                        b.Z += (b.Z >= a.Z ? push : -push);
                }
            }
        }

        // Topological ordering (left-to-right tie-breaking) for step-by-step exploration
        var ordered = new List<Flow3DNode>(nodes.Count);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ready = nodes
            .Where(n => inDegree[n.Name] == 0)
            .OrderBy(n => n.X).ThenBy(n => n.Z)
            .ToList();

        while (ordered.Count < nodes.Count)
        {
            if (ready.Count == 0)
            {
                // Break recycle loops by picking the leftmost unvisited node
                var fallback = nodes
                    .Where(n => !visited.Contains(n.Name))
                    .OrderBy(n => inDegree[n.Name]).ThenBy(n => n.X).ThenBy(n => n.Z)
                    .First();
                ready.Add(fallback);
            }

            var current = ready[0];
            ready.RemoveAt(0);
            if (!visited.Add(current.Name)) continue;

            current.StepIndex = ordered.Count;
            ordered.Add(current);

            foreach (var nextName in adj[current.Name])
            {
                inDegree[nextName]--;
                if (inDegree[nextName] <= 0 && !visited.Contains(nextName))
                {
                    var nextNode = byName[nextName];
                    ready.Add(nextNode);
                    ready.Sort((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Z.CompareTo(b.Z));
                }
            }
        }

        return ordered;
    }

    private static void PopulateMetrics(ISimulationObject obj, Flow3DNode node, IUnitsOfMeasure? units, string nf)
    {
        if (obj is IMaterialStream ms)
        {
            try
            {
                var p0 = ms.Phases[0].Properties;
                if (p0.temperature.HasValue && !double.IsNaN(p0.temperature.Value))
                    node.TemperatureK = p0.temperature.Value;
                if (p0.pressure.HasValue && !double.IsNaN(p0.pressure.Value))
                    node.PressurePa = p0.pressure.Value;
                if (p0.massflow.HasValue && !double.IsNaN(p0.massflow.Value))
                    node.MassFlowKgS = p0.massflow.Value;

                var vf = ms.Phases[2].Properties.molarfraction;
                if (vf.HasValue && !double.IsNaN(vf.Value))
                    node.VaporFraction = Math.Clamp(vf.Value, 0.0, 1.0);

                AddProp(obj, node, "Temperature", "PROP_MS_0", units, nf);
                AddProp(obj, node, "Pressure", "PROP_MS_1", units, nf);
                AddProp(obj, node, "Mass Flow", "PROP_MS_2", units, nf);
                AddProp(obj, node, "Molar Flow", "PROP_MS_3", units, nf);
                if (node.VaporFraction.HasValue)
                    node.Metrics.Add(("Vapor Fraction", node.VaporFraction.Value.ToString("0.###", CultureInfo.InvariantCulture)));

                // Top 3 compounds by mole fraction
                var comps = ms.Phases[0].Compounds?.Values
                    .Where(c => c.MoleFraction.GetValueOrDefault() > 0.001)
                    .OrderByDescending(c => c.MoleFraction.GetValueOrDefault())
                    .Take(3)
                    .ToList();
                if (comps is { Count: > 0 })
                {
                    var summary = string.Join(", ", comps.Select(c =>
                        $"{c.Name}: {c.MoleFraction.GetValueOrDefault() * 100:0.#}%"));
                    node.Metrics.Add(("Composition", summary));
                }
            }
            catch { }
        }
        else if (obj is IEnergyStream)
        {
            AddProp(obj, node, "Energy Flow", "PROP_ES_0", units, nf);
        }
        else
        {
            // Unit operation: grab first 4 meaningful non-empty properties
            try
            {
                var props = obj.GetProperties(DWSIM.Interfaces.Enums.PropertyType.ALL);
                if (props != null)
                {
                    foreach (var p in props)
                    {
                        if (node.Metrics.Count >= 4) break;
                        var val = obj.GetPropertyValue(p, units);
                        if (val == null) continue;
                        if (val is double d && (double.IsNaN(d) || double.IsInfinity(d))) continue;
                        var text = val is double dv ? dv.ToString(nf, CultureInfo.InvariantCulture) : val.ToString() ?? "";
                        if (string.IsNullOrWhiteSpace(text)) continue;
                        var u = obj.GetPropertyUnit(p, units) ?? "";
                        var label = obj.GetFlowsheet()?.GetTranslatedString(p) ?? p;
                        if (label.Length > 22) label = label[..22] + "…";
                        node.Metrics.Add((label, string.IsNullOrWhiteSpace(u) ? text : $"{text} {u}"));
                    }
                }
            }
            catch { }
        }
    }

    private static void AddProp(
        ISimulationObject obj,
        Flow3DNode node,
        string label,
        string propKey,
        IUnitsOfMeasure? units,
        string nf)
    {
        try
        {
            var val = obj.GetPropertyValue(propKey, units);
            if (val == null) return;
            if (val is double d)
            {
                if (double.IsNaN(d) || double.IsInfinity(d)) return;
                var u = obj.GetPropertyUnit(propKey, units) ?? "";
                node.Metrics.Add((label, string.IsNullOrWhiteSpace(u)
                    ? d.ToString(nf, CultureInfo.InvariantCulture)
                    : $"{d.ToString(nf, CultureInfo.InvariantCulture)} {u}"));
            }
            else
            {
                var s = val.ToString();
                if (!string.IsNullOrWhiteSpace(s)) node.Metrics.Add((label, s));
            }
        }
        catch { }
    }

    private static Node3DKind ClassifyKind(ISimulationObject obj, ObjectType otype)
    {
        if (obj is IMaterialStream || otype == ObjectType.MaterialStream) return Node3DKind.MaterialStream;
        if (obj is IEnergyStream || otype == ObjectType.EnergyStream) return Node3DKind.EnergyStream;
        return otype switch
        {
            ObjectType.DistillationColumn or ObjectType.AbsorptionColumn or ObjectType.RefluxedAbsorber
                or ObjectType.ReboiledAbsorber or ObjectType.ShortcutColumn => Node3DKind.Column,
            ObjectType.Vessel or ObjectType.Tank or ObjectType.ComponentSeparator
                or ObjectType.Filter or ObjectType.SolidSeparator => Node3DKind.Vessel,
            ObjectType.Heater => Node3DKind.Heater,
            ObjectType.Cooler => Node3DKind.Cooler,
            ObjectType.HeatExchanger => Node3DKind.HeatExchanger,
            ObjectType.Pump or ObjectType.Compressor or ObjectType.Expander => Node3DKind.Rotating,
            ObjectType.Valve => Node3DKind.Valve,
            ObjectType.NodeIn or ObjectType.NodeOut => Node3DKind.Manifold,
            ObjectType.RCT_Conversion or ObjectType.RCT_Equilibrium or ObjectType.RCT_Gibbs
                or ObjectType.RCT_CSTR or ObjectType.RCT_PFR => Node3DKind.Reactor,
            _ => Node3DKind.UnitGeneric
        };
    }

    private static string FriendlyTypeName(ISimulationObject obj, ObjectType otype)
    {
        var desc = obj.GetDisplayName();
        return !string.IsNullOrWhiteSpace(desc) ? desc : otype.ToString();
    }

    // ── Small UI helpers ───────────────────────────────────────────────────────────────────

    private static Control IconLabel(MaterialIconKind kind, string label)
    {
        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            Children =
            {
                new MaterialIcon { Kind = kind, Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = label, FontSize = 11, VerticalAlignment = VerticalAlignment.Center }
            }
        };
    }

    private static Button ToolbarButton(MaterialIconKind kind, string text, string tip, Action click)
    {
        var btn = new Button
        {
            Content = IconLabel(kind, text),
            Padding = new Thickness(9, 4),
            MinHeight = 0,
            Background = new SolidColorBrush(Color.Parse("#1E293B")),
            Foreground = TextPrimary,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center
        };
        ShadowAssist.SetShadowDepth(btn, ShadowDepth.Depth0);
        ToolTip.SetTip(btn, tip);
        btn.Click += (_, _) => click();
        return btn;
    }

    private static Button CompactPresetButton(string text, Action click)
    {
        var btn = new Button
        {
            Content = text,
            FontSize = 11,
            Padding = new Thickness(8, 4),
            MinHeight = 0,
            Background = new SolidColorBrush(Color.Parse("#1E293B")),
            Foreground = TextPrimary,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center
        };
        ShadowAssist.SetShadowDepth(btn, ShadowDepth.Depth0);
        btn.Click += (_, _) => click();
        return btn;
    }

    // ── Data Types ─────────────────────────────────────────────────────────────────────────

    internal enum FlowColorMode { Temperature, VaporFraction, Pressure, Type }
    internal enum CameraPreset { Iso, Top, Front }
    internal enum LabelMode { SideList, AllLines, Off }

    internal enum Node3DKind
    {
        MaterialStream,
        EnergyStream,
        Column,
        Vessel,
        Heater,
        Cooler,
        HeatExchanger,
        Rotating,
        Valve,
        Manifold,
        Reactor,
        UnitGeneric
    }

    internal sealed class Flow3DNode
    {
        public string Name = "";
        public string Tag = "";
        public string TypeLabel = "";
        public Node3DKind Kind;
        public int StepIndex;
        public double X, Y, Z;
        public bool IsCalculated;
        public bool HasError;
        public string ErrorMessage = "";
        public double? TemperatureK;
        public double? PressurePa;
        public double? VaporFraction;
        public double? MassFlowKgS;
        public List<(string Key, string Value)> Metrics { get; } = new();
    }

    internal sealed class Flow3DEdge
    {
        public Flow3DNode From = null!;
        public Flow3DNode To = null!;
        public int FromPortIndex;
        public int ToPortIndex;
        public bool IsEnergy;
        public double? TemperatureK;
        public double? PressurePa;
        public double? VaporFraction;
        public double? MassFlowKgS;
        public Vector3 OutPort;
        public Vector3 OutDir;
        public Vector3 InPort;
        public Vector3 InDir;
        public List<Vector3> PathPoints { get; } = new();
    }

    // ── SkiaSharp 3D Viewport Renderer ─────────────────────────────────────────────────────

    private sealed class Flow3DViewport : Control
    {
        private WriteableBitmap? _bitmap;
        private readonly SoftZRenderer _zRenderer = new();
        private List<Flow3DNode> _nodes = new();
        private List<Flow3DEdge> _edges = new();
        private readonly Dictionary<string, float> _nodeYaw = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(Flow3DNode Node, float Sx, float Sy, float Radius)> _hitBoxes = new();
        private readonly List<(Flow3DNode Node, SKRect Rect)> _calloutHits = new();
        private Flow3DNode? _hoveredNode;

        public static string CategoryForKind(Node3DKind kind) => kind switch
        {
            Node3DKind.Column => "column",
            Node3DKind.Vessel => "vessel",
            Node3DKind.Reactor => "reactor",
            Node3DKind.HeatExchanger => "exchanger",
            Node3DKind.Heater => "heater",
            Node3DKind.Cooler => "cooler",
            Node3DKind.Rotating => "pump",
            Node3DKind.Valve => "valve",
            Node3DKind.Manifold => "manifold",
            Node3DKind.MaterialStream => "stream",
            Node3DKind.EnergyStream => "energy",
            _ => "unit"
        };

        private const float ModelScale = 1.15f;

        // Camera state (spring-damped towards targets)
        private double _yaw = -0.26, _targetYaw = -0.26;
        private double _pitch = 0.22, _targetPitch = 0.22;
        private double _dist = 9.5, _targetDist = 9.5;
        private double _camX, _targetCamX;
        private double _camY = 1.35, _targetCamY = 1.35;
        private double _camZ, _targetCamZ;
        private double _animTime;
        private bool _needsInitialFit = true;

        private bool _dragging;
        private bool _panning;
        private Point _lastPointer;
        private Point _pressPointer;
        private bool _pointerMoved;

        public FlowColorMode ColorMode { get; set; } = FlowColorMode.Temperature;
        public LabelMode LabelDisplayMode { get; set; } = LabelMode.SideList;
        public int SelectedIndex { get; private set; } = -1;
        public int StepCount => _nodes.Count;
        public Flow3DNode? SelectedNode => SelectedIndex >= 0 && SelectedIndex < _nodes.Count ? _nodes[SelectedIndex] : null;

        public event Action<Flow3DNode?>? SelectedStepChanged;
        public event Action<bool>? FocusStateChanged;
        public bool IsFocusedOnNode => _focusedOnNode;

        public Flow3DViewport()
        {
            ClipToBounds = true;
            Focusable = true;
            PointerPressed += OnPointerPressed;
            PointerMoved += OnPointerMoved;
            PointerReleased += OnPointerReleased;
            PointerCaptureLost += (_, _) =>
            {
                _dragging = false;
                _pressedInList = false;
            };
            PointerWheelChanged += OnPointerWheel;
        }

        public void SetScene(List<Flow3DNode> nodes, List<Flow3DEdge> edges)
        {
            var prevName = SelectedNode?.Name;
            var wasEmpty = _nodes.Count == 0;
            _nodes = nodes;
            _edges = edges;
            _nodeYaw.Clear();
            foreach (var n in _nodes)
            {
                // Snap horizontal equipment cleanly to orthogonal plant axes (0 / 180 deg) so nozzles align dead-straight with PFD pipes
                if (n.Kind is Node3DKind.MaterialStream or Node3DKind.EnergyStream)
                {
                    var dx = 0.0;
                    var dz = 0.0;
                    foreach (var e in _edges)
                    {
                        if (e.IsEnergy && n.Kind != Node3DKind.EnergyStream) continue;
                        if (ReferenceEquals(e.From, n)) { dx += e.To.X - n.X; dz += e.To.Z - n.Z; }
                        else if (ReferenceEquals(e.To, n)) { dx += n.X - e.From.X; dz += n.Z - e.From.Z; }
                    }
                    // Snap stream spool to nearest 90° orthogonal axis (never crooked 37° angles)
                    if (Math.Abs(dz) > Math.Abs(dx) * 1.4 && Math.Abs(dz) > 0.1)
                        _nodeYaw[n.Name] = dz >= 0 ? MathF.PI * 0.5f : -MathF.PI * 0.5f;
                    else
                        _nodeYaw[n.Name] = dx < -0.1 ? MathF.PI : 0f;
                }
                else
                {
                    _nodeYaw[n.Name] = 0f;
                }
            }

            // Build 3D obstacle AABBs from exact rendered mesh bounds for collision-free orthogonal pipe routing
            var maxColTop = 3.25f;
            var obstacles = new List<(Vector3 Min, Vector3 Max, Flow3DNode Node)>();
            foreach (var n in _nodes)
            {
                var m = GlbLoader.GetModel(CategoryForKind(n.Kind)) ?? GlbLoader.GetModel("unit");
                var h = (m?.Height ?? 1.0f) * ModelScale;
                var rx = (m?.HalfX ?? 0.45f) * ModelScale;
                var rz = (m?.HalfZ ?? 0.45f) * ModelScale;
                if (n.Kind == Node3DKind.Column)
                    maxColTop = MathF.Max(maxColTop, (float)n.Y + h);
                if (n.Kind is not (Node3DKind.MaterialStream or Node3DKind.EnergyStream))
                {
                    const float pad = 0.14f;
                    obstacles.Add((
                        new Vector3((float)n.X - rx - pad, (float)n.Y - 0.05f, (float)n.Z - rz - pad),
                        new Vector3((float)n.X + rx + pad, (float)n.Y + h + pad, (float)n.Z + rz + pad),
                        n));
                }
            }

            foreach (var e in _edges)
                BuildEdgeOrthogonalRoute(e, maxColTop, obstacles, _nodeYaw);
            if (prevName != null)
                SelectedIndex = _nodes.FindIndex(n => string.Equals(n.Name, prevName, StringComparison.OrdinalIgnoreCase));
            else if (_nodes.Count > 0 && SelectedIndex >= _nodes.Count)
                SelectedIndex = 0;

            if (wasEmpty && _nodes.Count > 0)
            {
                _needsInitialFit = true;
                FitAll(snap: true);
            }
            InvalidateVisual();
        }

        private bool _focusedOnNode;

        public void ClearSelection()
        {
            if (SelectedIndex == -1 && !_focusedOnNode) return;
            SelectedIndex = -1;
            if (_focusedOnNode)
            {
                _focusedOnNode = false;
                FocusStateChanged?.Invoke(false);
            }
            SelectedStepChanged?.Invoke(null);
            InvalidateVisual();
        }

        public void SelectStep(int index, bool flyTo)
        {
            if (index < 0 || index >= _nodes.Count) return;
            SelectedIndex = index;
            if (flyTo)
            {
                var n = _nodes[index];
                var mesh = GlbLoader.GetModel(CategoryForKind(n.Kind));
                var centerY = n.Y + (mesh != null ? mesh.Height * ModelScale * 0.5 : 0.55);
                _targetCamX = n.X;
                _targetCamY = centerY;
                _targetCamZ = n.Z;
                _targetDist = Math.Clamp(_targetDist, 5.2, 8.8);
                if (!_focusedOnNode)
                {
                    _focusedOnNode = true;
                    FocusStateChanged?.Invoke(true);
                }
            }
            SelectedStepChanged?.Invoke(_nodes[index]);
            InvalidateVisual();
        }

        public void SelectByTag(string tagOrName, bool flyTo)
        {
            var idx = _nodes.FindIndex(n =>
                string.Equals(n.Tag, tagOrName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(n.Name, tagOrName, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) SelectStep(idx, flyTo);
        }

        public void SetPreset(CameraPreset preset)
        {
            switch (preset)
            {
                case CameraPreset.Iso:
                    _targetYaw = -0.26;
                    _targetPitch = 0.22;
                    break;
                case CameraPreset.Top:
                    _targetYaw = 0.0;
                    _targetPitch = 1.48;
                    break;
                case CameraPreset.Front:
                    _targetYaw = 0.0;
                    _targetPitch = 0.08;
                    break;
            }
            InvalidateVisual();
        }

        public void FitAll() => FitAll(snap: false, invalidate: true);

        public void FitAll(bool snap, bool invalidate = true)
        {
            if (_focusedOnNode)
            {
                _focusedOnNode = false;
                FocusStateChanged?.Invoke(false);
            }
            _targetYaw = -0.26;
            _targetPitch = 0.22;

            if (_nodes.Count == 0)
            {
                _targetCamX = 0;
                _targetCamY = 1.2;
                _targetCamZ = 0;
                _targetDist = 10.0;
            }
            else
            {
                var minX = double.MaxValue; var maxX = double.MinValue;
                var minY = 0.0;             var maxY = 1.6;
                var minZ = double.MaxValue; var maxZ = double.MinValue;

                foreach (var n in _nodes)
                {
                    var mesh = GlbLoader.GetModel(CategoryForKind(n.Kind));
                    var h = (mesh?.Height ?? 1.0f) * ModelScale;
                    minX = Math.Min(minX, n.X - 0.75);
                    maxX = Math.Max(maxX, n.X + 0.75);
                    maxY = Math.Max(maxY, n.Y + h + 0.35);
                    minZ = Math.Min(minZ, n.Z - 0.75);
                    maxZ = Math.Max(maxZ, n.Z + 0.75);
                }

                _targetCamX = (minX + maxX) * 0.5;
                // Bias vertical center slightly lower so the plant sits cleanly above the bottom-right step card
                _targetCamY = (minY + maxY) * 0.36;
                _targetCamZ = (minZ + maxZ) * 0.5;

                var bw = Math.Max(2.8, maxX - minX);
                var bh = Math.Max(2.2, maxY - minY);
                var bd = Math.Max(1.6, maxZ - minZ);

                var vw = Bounds.Width > 60 ? (float)Bounds.Width : 920f;
                var vh = Bounds.Height > 60 ? (float)Bounds.Height : 600f;
                var fov = SoftZRenderer.ComputeFov(vw, vh);

                // Reserve left margin for the unified Equipment Index panel so the 3D plant sits cleanly to its right
                var listReserve = LabelDisplayMode != LabelMode.Off && vw > 520 ? 225f : 0f;
                var usableW = MathF.Max(260f, vw - listReserve);

                var projW = bw * Math.Cos(Math.Abs(_targetYaw)) + bd * Math.Sin(Math.Abs(_targetYaw));
                var projH = bh * Math.Cos(_targetPitch) + bd * Math.Sin(_targetPitch);
                var distW = (projW * 0.5 * fov) / (usableW * 0.43);
                var distH = (projH * 0.5 * fov) / (vh * 0.36);
                _targetDist = Math.Clamp(Math.Max(distW, distH) + bd * 0.35, 5.4, 26.0);

                // Shift camera target slightly left so the plant projects centered in the open canvas right of the side list
                if (listReserve > 0)
                {
                    var shiftPx = listReserve * 0.46;
                    var worldShift = shiftPx * _targetDist / Math.Max(1.0, fov);
                    _targetCamX -= worldShift * Math.Cos(_targetYaw);
                    _targetCamZ += worldShift * Math.Sin(_targetYaw);
                }
            }

            if (snap)
            {
                _yaw = _targetYaw;
                _pitch = _targetPitch;
                _dist = _targetDist;
                _camX = _targetCamX;
                _camY = _targetCamY;
                _camZ = _targetCamZ;
            }
            if (invalidate) InvalidateVisual();
        }

        private static (Vector3 Pos, Vector3 Dir) GetEquipmentPort(
            Flow3DNode node,
            Flow3DNode other,
            bool isOutlet,
            int portIndex,
            bool isEnergy,
            Dictionary<string, float> nodeYaws)
        {
            var mesh = GlbLoader.GetModel(CategoryForKind(node.Kind)) ?? GlbLoader.GetModel("unit");
            var h = (mesh?.Height ?? 1.0f) * ModelScale;
            var rx = Math.Clamp((mesh?.HalfX ?? 0.46f) * ModelScale, 0.24f, 0.72f);
            var rz = Math.Clamp((mesh?.HalfZ ?? 0.46f) * ModelScale, 0.24f, 0.72f);
            var otherMesh = GlbLoader.GetModel(CategoryForKind(other.Kind)) ?? GlbLoader.GetModel("unit");
            var otherMidY = (float)(other.Y + (otherMesh?.Height ?? 0.6f) * ModelScale * 0.45f);
            var nx = (float)node.X;
            var ny = (float)node.Y;
            var nz = (float)node.Z;
            var meshOrigin = new Vector3(nx, ny, nz);
            var yaw = (node.Kind is Node3DKind.MaterialStream or Node3DKind.EnergyStream)
                      && nodeYaws.TryGetValue(node.Name, out var nyaw) ? nyaw : 0f;

            // Helper: weld port onto exact triangle surface of the loaded .glb mesh via Möller–Trumbore raycast
            (Vector3 Pos, Vector3 Dir) Weld(Vector3 aimCenter, Vector3 outDir, Vector3 fallbackPos)
            {
                var unitDir = outDir.LengthSquared() > 1e-6f ? Vector3.Normalize(outDir) : Vector3.UnitX;
                if (mesh != null && mesh.TryRaycastSurface(meshOrigin, ModelScale, yaw, aimCenter, unitDir, out var hit))
                    return (hit, unitDir);
                return (fallbackPos, unitDir);
            }

            if (node.Kind == Node3DKind.Column)
            {
                if (isEnergy)
                {
                    var py = isOutlet ? ny + h * 0.84f : ny + MathF.Max(0.36f, h * 0.18f);
                    var dir = Vector3.Normalize(new Vector3(0.58f, 0f, 0.81f));
                    return Weld(new Vector3(nx, py, nz), dir, new Vector3(nx + dir.X * rx, py, nz + dir.Z * rz));
                }

                if (isOutlet)
                {
                    // Port 0 = Overhead vapor dome (+Y top); Port 1+ = Bottoms liquid nozzle (+X lower right)
                    if (portIndex == 0 || otherMidY >= ny + h * 0.52f)
                        return Weld(new Vector3(nx, ny + h * 0.5f, nz), Vector3.UnitY, new Vector3(nx, ny + h - 0.02f, nz));
                    var pyBot = ny + MathF.Max(0.34f, h * 0.16f);
                    return Weld(new Vector3(nx, pyBot, nz), Vector3.UnitX, new Vector3(nx + rx, pyBot, nz));
                }
                else
                {
                    // Process feeds enter cleanly on the LEFT feed manifold (-X), spread cleanly by tray height
                    var preferredY = portIndex > 0 ? ny + h * Math.Clamp(0.42f + portIndex * 0.22f, 0.36f, 0.76f) : otherMidY;
                    var py = Math.Clamp(preferredY, ny + h * 0.28f, ny + h * 0.78f);
                    return Weld(new Vector3(nx, py, nz), -Vector3.UnitX, new Vector3(nx - rx, py, nz));
                }
            }

            if (node.Kind is Node3DKind.Reactor or Node3DKind.Vessel)
            {
                if (isEnergy)
                    return Weld(new Vector3(nx, ny + h * 0.48f, nz), Vector3.UnitZ, new Vector3(nx, ny + h * 0.48f, nz + rz));
                if (isOutlet && portIndex == 0 && otherMidY > ny + h * 0.85f)
                    return Weld(new Vector3(nx, ny + h * 0.5f, nz), Vector3.UnitY, new Vector3(nx, ny + h - 0.02f, nz));
                var py = Math.Clamp(otherMidY, ny + h * 0.26f, ny + h * 0.76f);
                var dir = new Vector3(isOutlet ? 1f : -1f, 0f, 0f);
                return Weld(new Vector3(nx, py, nz), dir, new Vector3(nx + dir.X * rx, py, nz));
            }

            if (node.Kind == Node3DKind.Rotating)
            {
                if (isEnergy)
                    return Weld(new Vector3(nx, ny + h * 0.44f, nz), Vector3.UnitZ, new Vector3(nx, ny + h * 0.44f, nz + rz));
                var dirX = isOutlet ? 1f : -1f;
                if (isOutlet && other.X < node.X - 0.6) dirX = -1f;
                if (!isOutlet && other.X > node.X + 0.6) dirX = 1f;
                var py = isOutlet ? ny + h * 0.64f : ny + h * 0.38f;
                var dir = new Vector3(dirX, 0f, 0f);
                return Weld(new Vector3(nx, py, nz), dir, new Vector3(nx + dirX * rx, py, nz));
            }

            if (node.Kind is Node3DKind.MaterialStream or Node3DKind.EnergyStream)
            {
                var d = new Vector3((float)(other.X - node.X), 0f, (float)(other.Z - node.Z));
                if (MathF.Abs(d.X) >= MathF.Abs(d.Z))
                    d = new Vector3(d.X >= 0 ? 1f : -1f, 0f, 0f);
                else
                    d = new Vector3(0f, 0f, d.Z >= 0 ? 1f : -1f);
                var r = node.Kind == Node3DKind.EnergyStream ? MathF.Min(0.24f, rx) : MathF.Min(0.30f, rx);
                var py = ny + h * 0.46f;
                return Weld(new Vector3(nx, py, nz), d, new Vector3(nx + d.X * r, py, nz + d.Z * r));
            }

            // Exchangers, heaters, coolers, valves, manifolds, recycle units: clean opposing IN/OUT flanges
            if (isEnergy)
                return Weld(new Vector3(nx, ny + h * 0.45f, nz), Vector3.UnitZ, new Vector3(nx, ny + h * 0.45f, nz + rz));

            var side = isOutlet
                ? (other.X < node.X - 0.5 ? -1f : 1f)
                : (other.X > node.X + 0.5 ? 1f : -1f);
            var sideDir = new Vector3(side, 0f, 0f);
            return Weld(new Vector3(nx, ny + h * 0.48f, nz), sideDir, new Vector3(nx + side * rx, ny + h * 0.48f, nz));
        }

        private static bool SegmentIntersectsAabb(Vector3 a, Vector3 b, Vector3 bMin, Vector3 bMax)
        {
            var d = b - a;
            float tmin = 0f, tmax = 1f;
            for (var axis = 0; axis < 3; axis++)
            {
                var orig = axis == 0 ? a.X : axis == 1 ? a.Y : a.Z;
                var dir = axis == 0 ? d.X : axis == 1 ? d.Y : d.Z;
                var lo = axis == 0 ? bMin.X : axis == 1 ? bMin.Y : bMin.Z;
                var hi = axis == 0 ? bMax.X : axis == 1 ? bMax.Y : bMax.Z;
                if (MathF.Abs(dir) < 1e-6f)
                {
                    if (orig < lo || orig > hi) return false;
                }
                else
                {
                    var ood = 1f / dir;
                    var t1 = (lo - orig) * ood;
                    var t2 = (hi - orig) * ood;
                    if (t1 > t2) (t1, t2) = (t2, t1);
                    tmin = MathF.Max(tmin, t1);
                    tmax = MathF.Min(tmax, t2);
                    if (tmin > tmax) return false;
                }
            }
            return true;
        }

        private static int CountPathCollisions(
            List<Vector3> pts,
            List<(Vector3 Min, Vector3 Max, Flow3DNode Node)> obstacles,
            Flow3DNode fromNode,
            Flow3DNode toNode)
        {
            var hits = 0;
            // Skip first & last nozzle stub segments which intentionally enter fromNode / toNode
            for (var i = 2; i < pts.Count - 1; i++)
            {
                var a = pts[i - 1];
                var b = pts[i];
                if (Vector3.DistanceSquared(a, b) < 1e-5f) continue;
                foreach (var (bMin, bMax, node) in obstacles)
                {
                    if (ReferenceEquals(node, fromNode) || ReferenceEquals(node, toNode)) continue;
                    if (SegmentIntersectsAabb(a, b, bMin, bMax))
                        hits++;
                }
            }
            return hits;
        }

        private static void BuildEdgeOrthogonalRoute(
            Flow3DEdge edge,
            float maxColTop,
            List<(Vector3 Min, Vector3 Max, Flow3DNode Node)> obstacles,
            Dictionary<string, float> nodeYaws)
        {
            edge.PathPoints.Clear();
            var (pOut, outDir) = GetEquipmentPort(edge.From, edge.To, isOutlet: true, edge.FromPortIndex, edge.IsEnergy, nodeYaws);
            var (pIn, inDir) = GetEquipmentPort(edge.To, edge.From, isOutlet: false, edge.ToPortIndex, edge.IsEnergy, nodeYaws);
            edge.OutPort = pOut;
            edge.OutDir = outDir;
            edge.InPort = pIn;
            edge.InDir = inDir;

            var stubLen = edge.IsEnergy ? 0.24f : 0.34f;
            var sOut = pOut + outDir * stubLen;
            var sIn = pIn + inDir * stubLen;

            List<Vector3> MakeCandidate(params Vector3[] midWaypoints)
            {
                var list = new List<Vector3>(midWaypoints.Length + 4) { pOut, sOut };
                foreach (var w in midWaypoints) list.Add(w);
                list.Add(sIn);
                list.Add(pIn);
                return list;
            }

            var candidates = new List<List<Vector3>>();
            var isBackward = pIn.X < pOut.X - 0.30f;

            if (edge.IsEnergy)
            {
                var frontZ = MathF.Max(MathF.Max(sOut.Z, sIn.Z), 1.05f);
                candidates.Add(MakeCandidate(
                    new Vector3(sOut.X, sOut.Y, frontZ),
                    new Vector3(sIn.X, sOut.Y, frontZ),
                    new Vector3(sIn.X, sIn.Y, frontZ)));
            }
            else if (outDir.Y > 0.5f)
            {
                // Overhead dome exit: rise cleanly straight UP, travel overhead, drop cleanly into inlet
                var topY = MathF.Max(sOut.Y, sIn.Y) + (isBackward ? 0.40f : 0.20f);
                if (isBackward) topY = MathF.Max(topY, maxColTop + 0.44f);
                candidates.Add(MakeCandidate(
                    new Vector3(sOut.X, topY, sOut.Z),
                    new Vector3(sOut.X, topY, sIn.Z),
                    new Vector3(sIn.X, topY, sIn.Z)));
                // Alternate high overhead clear of all columns
                var hiY = MathF.Max(topY, maxColTop + 0.46f);
                candidates.Add(MakeCandidate(
                    new Vector3(sOut.X, hiY, sOut.Z),
                    new Vector3(sOut.X, hiY, sIn.Z),
                    new Vector3(sIn.X, hiY, sIn.Z)));
            }
            else if (isBackward)
            {
                // Recycle return: strictly along the back overhead pipe-rack so it NEVER cuts across foreground columns
                var rackZ = MathF.Min(MathF.Min(sOut.Z, sIn.Z), -1.18f);
                var rackY = MathF.Max(MathF.Max(sOut.Y, sIn.Y), maxColTop + 0.32f);
                candidates.Add(MakeCandidate(
                    new Vector3(sOut.X, sOut.Y, rackZ),
                    new Vector3(sOut.X, rackY, rackZ),
                    new Vector3(sIn.X, rackY, rackZ),
                    new Vector3(sIn.X, sIn.Y, rackZ)));
                candidates.Add(MakeCandidate(
                    new Vector3(sOut.X, sOut.Y, rackZ),
                    new Vector3(sIn.X, sOut.Y, rackZ),
                    new Vector3(sIn.X, sIn.Y, rackZ)));
            }
            else
            {
                var midX = (sOut.X + sIn.X) * 0.5f;
                // Candidate 1: clean direct orthogonal X -> Z -> Y -> X
                candidates.Add(MakeCandidate(
                    new Vector3(midX, sOut.Y, sOut.Z),
                    new Vector3(midX, sOut.Y, sIn.Z),
                    new Vector3(midX, sIn.Y, sIn.Z)));
                // Candidate 2: rise/drop immediately after nozzle stub, then clean straight X run
                candidates.Add(MakeCandidate(
                    new Vector3(sOut.X, sIn.Y, sOut.Z),
                    new Vector3(sOut.X, sIn.Y, sIn.Z)));
                // Candidate 3: neat rear pipe-rack bypass (Z = -1.18) if another column/pump sits in between!
                var backZ = -1.18f;
                candidates.Add(MakeCandidate(
                    new Vector3(sOut.X, sOut.Y, backZ),
                    new Vector3(sIn.X, sOut.Y, backZ),
                    new Vector3(sIn.X, sIn.Y, backZ)));
                // Candidate 4: overhead pipe-rack clear of all tall equipment
                var hiY = maxColTop + 0.40f;
                candidates.Add(MakeCandidate(
                    new Vector3(sOut.X, hiY, sOut.Z),
                    new Vector3(sIn.X, hiY, sIn.Z)));
            }

            // Pick the lowest-collision, cleanest candidate path
            var bestRaw = candidates[0];
            var bestScore = float.MaxValue;
            foreach (var cand in candidates)
            {
                var hits = CountPathCollisions(cand, obstacles, edge.From, edge.To);
                var len = 0f;
                for (var i = 1; i < cand.Count; i++) len += Vector3.Distance(cand[i - 1], cand[i]);
                var score = hits * 1000f + len;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestRaw = cand;
                    if (hits == 0 && ReferenceEquals(cand, candidates[0])) break;
                }
            }

            // Deduplicate consecutive near-identical waypoints
            var clean = new List<Vector3>(bestRaw.Count);
            foreach (var pt in bestRaw)
            {
                if (clean.Count == 0 || Vector3.Distance(clean[^1], pt) > 0.03f)
                    clean.Add(pt);
            }

            // Round every sharp 90° bend with a crisp 3-segment industrial pipe elbow fillet
            const float filletR = 0.14f;
            if (clean.Count <= 2)
            {
                edge.PathPoints.AddRange(clean);
                return;
            }

            edge.PathPoints.Add(clean[0]);
            for (var i = 1; i < clean.Count - 1; i++)
            {
                var a = clean[i - 1];
                var b = clean[i];
                var c = clean[i + 1];
                var v1 = a - b;
                var v2 = c - b;
                var l1 = v1.Length();
                var l2 = v2.Length();
                if (l1 < 0.06f || l2 < 0.06f)
                {
                    edge.PathPoints.Add(b);
                    continue;
                }
                v1 /= l1;
                v2 /= l2;
                if (Vector3.Dot(v1, v2) < -0.96f)
                    continue;
                var r = MathF.Min(filletR, MathF.Min(l1, l2) * 0.42f);
                var pA = b + v1 * r;
                var pC = b + v2 * r;
                edge.PathPoints.Add(pA);
                for (var s = 1; s <= 2; s++)
                {
                    var t = s / 3f;
                    var omt = 1f - t;
                    edge.PathPoints.Add(omt * omt * pA + 2f * omt * t * b + t * t * pC);
                }
                edge.PathPoints.Add(pC);
            }
            edge.PathPoints.Add(clean[^1]);
        }

        private static Vector3 SamplePolyline(List<Vector3> pts, float u)
        {
            if (pts.Count == 0) return Vector3.Zero;
            if (pts.Count == 1) return pts[0];
            var total = 0f;
            for (var i = 1; i < pts.Count; i++) total += Vector3.Distance(pts[i - 1], pts[i]);
            if (total < 1e-4f) return pts[0];
            var target = Math.Clamp(u, 0f, 1f) * total;
            var acc = 0f;
            for (var i = 1; i < pts.Count; i++)
            {
                var seg = Vector3.Distance(pts[i - 1], pts[i]);
                if (acc + seg >= target || i == pts.Count - 1)
                {
                    var f = seg > 1e-4f ? (target - acc) / seg : 0f;
                    return Vector3.Lerp(pts[i - 1], pts[i], Math.Clamp(f, 0f, 1f));
                }
                acc += seg;
            }
            return pts[^1];
        }

        public void ApplyOrbitDelta(double dyaw, double dpitch)
        {
            _targetYaw += dyaw;
            _targetPitch = Math.Clamp(_targetPitch + dpitch, 0.04, 1.52);
            InvalidateVisual();
        }

        public void ApplyZoomDelta(double delta)
        {
            _targetDist = Math.Clamp(_targetDist * Math.Exp(delta), 3.6, 36.0);
            InvalidateVisual();
        }

        public void ApplyPanDelta(double dx, double dy)
        {
            var rightX = Math.Cos(_yaw);
            var rightZ = -Math.Sin(_yaw);
            var fwdX = Math.Sin(_yaw);
            var fwdZ = Math.Cos(_yaw);
            var scale = _dist * 0.0022;
            _targetCamX += (-dx * rightX + dy * fwdX) * scale;
            _targetCamZ += (-dx * rightZ + dy * fwdZ) * scale;
            InvalidateVisual();
        }

        public void TickAnimation(double dt)
        {
            _animTime += dt;
            var k = 1.0 - Math.Exp(-10.0 * dt);
            _yaw += (_targetYaw - _yaw) * k;
            _pitch += (_targetPitch - _pitch) * k;
            _dist += (_targetDist - _dist) * k;
            _camX += (_targetCamX - _camX) * k;
            _camY += (_targetCamY - _camY) * k;
            _camZ += (_targetCamZ - _camZ) * k;
            InvalidateVisual();
        }

        private DateTime _lastClickAt = DateTime.MinValue;
        private int _lastClickStep = -1;
        private bool _pressedInList;

        private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            Focus();
            var props = e.GetCurrentPoint(this).Properties;
            _lastPointer = e.GetPosition(this);
            _pressPointer = _lastPointer;
            _pointerMoved = false;

            var dpi = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
            var px = (float)(_lastPointer.X * dpi);
            var py = (float)(_lastPointer.Y * dpi);
            _pressedInList = _calloutHits.Any(h => h.Rect.Contains(px, py));

            _dragging = !_pressedInList;
            _panning = props.IsRightButtonPressed || props.IsMiddleButtonPressed ||
                       e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            e.Pointer.Capture(this);
            e.Handled = true;
        }

        private void OnPointerMoved(object? sender, PointerEventArgs e)
        {
            var pos = e.GetPosition(this);
            if (!_dragging)
            {
                // Highlight hovered equipment row in the left-side directory and light up its leader line
                var dpi = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
                var px = (float)(pos.X * dpi);
                var py = (float)(pos.Y * dpi);
                Flow3DNode? hit = null;
                foreach (var (node, rect) in _calloutHits)
                {
                    if (rect.Contains(px, py)) { hit = node; break; }
                }
                if (!ReferenceEquals(hit, _hoveredNode))
                {
                    _hoveredNode = hit;
                    InvalidateVisual();
                }
                return;
            }
            var dx = pos.X - _lastPointer.X;
            var dy = pos.Y - _lastPointer.Y;
            _lastPointer = pos;
            if (Math.Abs(pos.X - _pressPointer.X) + Math.Abs(pos.Y - _pressPointer.Y) > 4)
                _pointerMoved = true;

            if (_panning) ApplyPanDelta(dx, dy);
            else ApplyOrbitDelta(dx * 0.008, dy * 0.008);
            e.Handled = true;
        }

        private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            var wasActive = _dragging || _pressedInList;
            _dragging = false;
            _pressedInList = false;
            e.Pointer.Capture(null);
            if (!wasActive) return;
            e.Handled = true;

            if (!_pointerMoved)
            {
                var pt = e.GetPosition(this);
                var dpi = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
                var px = (float)(pt.X * dpi);
                var py = (float)(pt.Y * dpi);
                Flow3DNode? best = null;
                var bestDist = float.MaxValue;
                foreach (var (node, rect) in _calloutHits)
                {
                    if (rect.Contains(px, py))
                    {
                        best = node;
                        bestDist = 0f;
                        break;
                    }
                }
                if (best == null)
                {
                    foreach (var (node, sx, sy, rad) in _hitBoxes)
                    {
                        var ddx = px - sx;
                        var ddy = py - sy;
                        var d = MathF.Sqrt(ddx * ddx + ddy * ddy);
                        if (d <= rad && d < bestDist)
                        {
                            bestDist = d;
                            best = node;
                        }
                    }
                }
                if (best != null)
                {
                    var now = DateTime.UtcNow;
                    var isDoubleClick = best.StepIndex == _lastClickStep && (now - _lastClickAt).TotalMilliseconds < 420;
                    _lastClickStep = best.StepIndex;
                    _lastClickAt = now;

                    if (isDoubleClick)
                    {
                        // Double-click zooms in (or exits focus back to full plant if already focused here)
                        if (_focusedOnNode && best.StepIndex == SelectedIndex)
                            FitAll();
                        else
                            SelectStep(best.StepIndex, flyTo: true);
                    }
                    else if (best.StepIndex == SelectedIndex && !_focusedOnNode)
                    {
                        // Clicking the already-selected item again cleanly deselects it!
                        ClearSelection();
                    }
                    else
                    {
                        // Single-click selects & lights up the leader line + step card without locking the camera
                        SelectStep(best.StepIndex, flyTo: false);
                    }
                }
                else
                {
                    // Clicking any empty space clears selection & restores the full plant overview!
                    var wasFocused = _focusedOnNode;
                    ClearSelection();
                    if (wasFocused) FitAll();
                }
            }
        }

        private void OnPointerWheel(object? sender, PointerWheelEventArgs e)
        {
            ApplyZoomDelta(-e.Delta.Y * 0.14);
            e.Handled = true;
        }

        public override void Render(DrawingContext context)
        {
            var bounds = Bounds;
            if (bounds.Width < 2 || bounds.Height < 2) return;

            if (_needsInitialFit && _nodes.Count > 0 && bounds.Width > 80 && bounds.Height > 80)
            {
                _needsInitialFit = false;
                FitAll(snap: true, invalidate: false);
            }

            var dpi = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
            var w = Math.Max(1, (int)Math.Ceiling(bounds.Width * dpi));
            var h = Math.Max(1, (int)Math.Ceiling(bounds.Height * dpi));

            if (_bitmap == null || _bitmap.PixelSize.Width != w || _bitmap.PixelSize.Height != h)
            {
                _bitmap?.Dispose();
                _bitmap = new WriteableBitmap(
                    new PixelSize(w, h),
                    new global::Avalonia.Vector(96 * dpi, 96 * dpi),
                    PixelFormat.Bgra8888,
                    AlphaFormat.Premul);
            }

            using (var fb = _bitmap.Lock())
            {
                DrawZBufferedScene(fb.Address, fb.RowBytes, w, h, (float)dpi);
            }

            context.DrawImage(_bitmap, new Rect(0, 0, bounds.Width, bounds.Height));
        }

        // ── Real Z-Buffered GLB 3D Engine + Crisp 2D HUD Overlay ───────────────────────────

        private struct Proj
        {
            public float X, Y, Depth, Scale;
            public bool Visible;
        }

        private Proj Project(double wx, double wy, double wz, float w, float h)
        {
            var dx = wx - _camX;
            var dy = wy - _camY;
            var dz = wz - _camZ;

            var cosY = Math.Cos(_yaw);
            var sinY = Math.Sin(_yaw);
            var x1 = dx * cosY - dz * sinY;
            var z1 = dx * sinY + dz * cosY;

            var cosP = Math.Cos(_pitch);
            var sinP = Math.Sin(_pitch);
            var y2 = dy * cosP + z1 * sinP;
            var z2 = -dy * sinP + z1 * cosP;

            var depth = _dist + z2;
            if (depth < 0.35) return new Proj { Visible = false, Depth = (float)depth };

            var fov = SoftZRenderer.ComputeFov(w, h);
            var scale = fov / depth;
            return new Proj
            {
                X = (float)(w * 0.5 + x1 * scale),
                Y = (float)(h * 0.5 - y2 * scale),
                Depth = (float)depth,
                Scale = (float)scale,
                Visible = true
            };
        }

        private void DrawZBufferedScene(IntPtr fbAddress, int rowBytes, int w, int h, float dpi)
        {
            _hitBoxes.Clear();

            // 1. Begin per-pixel Z-buffered studio frame
            _zRenderer.BeginFrame(w, h, _camX, _camY, _camZ, _yaw, _pitch, _dist);

            // 2. Industrial concrete plant pad & tightly framed engineering floor grid
            var padMinX = _nodes.Count > 0 ? (float)_nodes.Min(n => n.X) - 1.4f : -5f;
            var padMaxX = _nodes.Count > 0 ? (float)_nodes.Max(n => n.X) + 1.4f : 5f;
            var padMinZ = _nodes.Count > 0 ? (float)_nodes.Min(n => n.Z) - 1.4f : -3f;
            var padMaxZ = _nodes.Count > 0 ? (float)_nodes.Max(n => n.Z) + 1.4f : 3f;

            var padCx = (padMinX + padMaxX) * 0.5f;
            var padCz = (padMinZ + padMaxZ) * 0.5f;
            var padW = MathF.Max(4.5f, padMaxX - padMinX);
            var padD = MathF.Max(3.2f, padMaxZ - padMinZ);

            // Subtle raised concrete/steel plant base slab
            _zRenderer.DrawBox3D(
                new Vector3(padCx, -0.045f, padCz),
                new Vector3(padW, 0.08f, padD),
                0.14f, 0.19f, 0.27f, metallic: 0.25f, roughness: 0.78f);

            var gx0 = (int)MathF.Floor(padMinX) - 2;
            var gx1 = (int)MathF.Ceiling(padMaxX) + 2;
            var gz0 = (int)MathF.Floor(padMinZ) - 2;
            var gz1 = (int)MathF.Ceiling(padMaxZ) + 2;
            for (var x = gx0; x <= gx1; x++)
            {
                var a = (x % 2 == 0) ? 46 : 20;
                _zRenderer.DrawLine3D(new Vector3(x, 0.002f, gz0), new Vector3(x, 0.002f, gz1), 56, 189, 248, a);
            }
            for (var z = gz0; z <= gz1; z++)
            {
                var a = (z % 2 == 0) ? 46 : 20;
                _zRenderer.DrawLine3D(new Vector3(gx0, 0.002f, z), new Vector3(gx1, 0.002f, z), 56, 189, 248, a);
            }

            if (_nodes.Count > 0)
            {
                var temps = _nodes.Where(n => n.TemperatureK.HasValue).Select(n => n.TemperatureK!.Value).ToList();
                var tMin = temps.Count > 0 ? temps.Min() : 298.15;
                var tMax = temps.Count > 0 ? Math.Max(tMin + 1.0, temps.Max()) : 398.15;

                var press = _nodes.Where(n => n.PressurePa.HasValue).Select(n => n.PressurePa!.Value).ToList();
                var pMin = press.Count > 0 ? press.Min() : 101325.0;
                var pMax = press.Count > 0 ? Math.Max(pMin + 100.0, press.Max()) : 500000.0;

                var selected = SelectedNode;

                // 3. Structural steel support decks under elevated equipment & pipe stanchions under high streams
                foreach (var node in _nodes)
                {
                    if (node.Y <= 0.14) continue;
                    if (node.Kind is Node3DKind.MaterialStream or Node3DKind.EnergyStream)
                    {
                        // Slender vertical pipe-rack support post from floor pad up to the stream hub
                        _zRenderer.DrawTubeSegment(
                            new Vector3((float)node.X, 0f, (float)node.Z),
                            new Vector3((float)node.X, (float)node.Y, (float)node.Z),
                            radius: 0.018f, 0.28f, 0.35f, 0.45f, metallic: 0.72f, roughness: 0.42f, highlight: false, segs: 5);
                    }
                    else
                    {
                        // Full steel mezzanine platform + 4 structural legs reaching the ground pad
                        var deckW = node.Kind is Node3DKind.HeatExchanger or Node3DKind.Heater or Node3DKind.Cooler or Node3DKind.Rotating ? 1.35f : 1.05f;
                        var deckD = 0.95f;
                        _zRenderer.DrawSupportDeck((float)node.X, (float)node.Z, (float)node.Y, deckW, deckD);
                    }
                }

                // 4. Clean orthogonal 3D industrial piping with bolted nozzle flanges, rounded elbows & directional flow cones
                foreach (var edge in _edges)
                {
                    var pts = edge.PathPoints;
                    if (pts.Count < 2) continue;

                    var highlighted = selected != null &&
                                      (ReferenceEquals(edge.From, selected) || ReferenceEquals(edge.To, selected));
                    var col = EdgeColor(edge, tMin, tMax, pMin, pMax);
                    var rF = col.Red / 255f;
                    var gF = col.Green / 255f;
                    var bF = col.Blue / 255f;
                    var tubeRadius = edge.IsEnergy ? 0.026f : (highlighted ? 0.064f : 0.048f);

                    // Physically welded steel nozzle necks (penetrating 0.14 inside shell so ZERO air gap is ever visible) + bolted flange collars
                    var flangeR = tubeRadius * 1.70f;
                    _zRenderer.DrawTubeSegment(edge.OutPort - edge.OutDir * 0.14f, edge.OutPort + edge.OutDir * 0.04f, tubeRadius * 1.15f,
                        0.58f, 0.65f, 0.74f, metallic: 0.85f, roughness: 0.25f, highlight: highlighted, segs: 8);
                    _zRenderer.DrawTubeSegment(edge.OutPort + edge.OutDir * 0.02f, edge.OutPort + edge.OutDir * 0.09f, flangeR,
                        0.72f, 0.78f, 0.86f, metallic: 0.90f, roughness: 0.20f, highlight: highlighted, segs: 8);

                    _zRenderer.DrawTubeSegment(edge.InPort - edge.InDir * 0.14f, edge.InPort + edge.InDir * 0.04f, tubeRadius * 1.15f,
                        0.58f, 0.65f, 0.74f, metallic: 0.85f, roughness: 0.25f, highlight: highlighted, segs: 8);
                    _zRenderer.DrawTubeSegment(edge.InPort + edge.InDir * 0.02f, edge.InPort + edge.InDir * 0.09f, flangeR,
                        0.72f, 0.78f, 0.86f, metallic: 0.90f, roughness: 0.20f, highlight: highlighted, segs: 8);

                    var bestSegIdx = 0;
                    var bestSegLen = 0f;
                    for (var i = 1; i < pts.Count; i++)
                    {
                        var a = pts[i - 1];
                        var b = pts[i];
                        var len = Vector3.Distance(a, b);
                        if (len > bestSegLen)
                        {
                            bestSegLen = len;
                            bestSegIdx = i;
                        }

                        if (edge.IsEnergy && len > 0.16f)
                        {
                            // Sleek dashed amber-gold utility conduit so energy lines never look like process pipes
                            var dashes = Math.Max(2, (int)(len / 0.14f));
                            for (var d = 0; d < dashes; d++)
                            {
                                var t0 = d / (float)dashes;
                                var t1 = (d + 0.58f) / (float)dashes;
                                _zRenderer.DrawTubeSegment(
                                    Vector3.Lerp(a, b, t0),
                                    Vector3.Lerp(a, b, MathF.Min(1f, t1)),
                                    tubeRadius, rF, gF, bF,
                                    metallic: 0.78f, roughness: 0.24f, highlight: highlighted, segs: 6);
                            }
                        }
                        else
                        {
                            _zRenderer.DrawTubeSegment(a, b, tubeRadius, rF, gF, bF,
                                metallic: 0.76f, roughness: 0.24f, highlight: highlighted, segs: 8);
                        }
                    }

                    // Solid 3D directional flow arrow cone on the longest straight segment showing exact IN -> OUT flow
                    if (bestSegIdx > 0 && bestSegLen > 0.24f)
                    {
                        var sa = pts[bestSegIdx - 1];
                        var sb = pts[bestSegIdx];
                        var dir = Vector3.Normalize(sb - sa);
                        var mid = (sa + sb) * 0.5f;
                        var arrowLen = edge.IsEnergy ? 0.18f : 0.25f;
                        var arrowR = edge.IsEnergy ? 0.068f : 0.105f;
                        _zRenderer.DrawCone3D(
                            mid - dir * (arrowLen * 0.45f),
                            mid + dir * (arrowLen * 0.55f),
                            arrowR,
                            MathF.Min(1f, rF * 1.18f + 0.12f),
                            MathF.Min(1f, gF * 1.18f + 0.12f),
                            MathF.Min(1f, bF * 1.18f + 0.12f),
                            metallic: 0.55f, roughness: 0.22f, highlight: highlighted, segs: 8);
                    }
                }

                // 5. Real CAD / AI-generated .glb 3D equipment models rasterized at their true multi-tier elevations
                foreach (var node in _nodes)
                {
                    var isSelected = ReferenceEquals(node, selected);
                    var category = CategoryForKind(node.Kind);
                    var mesh = GlbLoader.GetModel(category) ?? GlbLoader.GetModel("unit");
                    var yaw = (node.Kind is Node3DKind.MaterialStream or Node3DKind.EnergyStream)
                        && _nodeYaw.TryGetValue(node.Name, out var ny)
                        ? ny
                        : 0f;

                    var yPos = (float)node.Y;

                    Vector3? tint = null;
                    var tintWeight = 0f;
                    if (node.HasError)
                    {
                        tint = new Vector3(0.95f, 0.25f, 0.25f);
                        tintWeight = 0.55f;
                    }
                    else if (node.Kind == Node3DKind.MaterialStream)
                    {
                        var sc = NodeColor(node, tMin, tMax, pMin, pMax);
                        tint = new Vector3(sc.Red / 255f, sc.Green / 255f, sc.Blue / 255f);
                        tintWeight = 0.45f;
                    }

                    if (mesh != null)
                    {
                        _zRenderer.DrawGlbMesh(
                            mesh,
                            new Vector3((float)node.X, yPos, (float)node.Z),
                            scale: ModelScale,
                            rotY: yaw,
                            tint: tint,
                            tintWeight: tintWeight,
                            highlight: isSelected);
                    }

                    var centerH = mesh != null ? yPos + mesh.Height * ModelScale * 0.5f : (float)(node.Y + 0.55);
                    var cp = Project(node.X, centerH, node.Z, w, h);
                    if (cp.Visible)
                    {
                        var hitR = Math.Clamp(cp.Scale * 0.65f, 18f * dpi, 64f * dpi);
                        _hitBoxes.Add((node, cp.X, cp.Y, hitR));
                    }
                }
            }

            // 6. Blit Z-buffered 3D image into the bitmap, then draw crisp vector 2D overlay with SkiaSharp
            _zRenderer.BlitTo(fbAddress, rowBytes);

            var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info, fbAddress, rowBytes);
            if (surface == null) return;
            var canvas = surface.Canvas;

            if (_nodes.Count == 0)
            {
                using var emptyPaint = new SKPaint
                {
                    Color = new SKColor(148, 163, 184),
                    TextSize = 15 * dpi,
                    TextAlign = SKTextAlign.Center,
                    IsAntialias = true
                };
                canvas.DrawText("Open or build a flowsheet to explore it in 3D",
                    w * 0.5f, h * 0.5f, emptyPaint);
                DrawAxisGizmo(canvas, 44 * dpi, 44 * dpi, 22 * dpi, dpi);
                return;
            }

            var sel = SelectedNode;

            // Subtle selection beacon ring right beneath the selected object (at its deck elevation)
            if (sel != null)
            {
                var gp = Project(sel.X, sel.Y + 0.02, sel.Z, w, h);
                if (gp.Visible)
                {
                    var pulse = 1.0f + 0.07f * (float)Math.Sin(_animTime * 4.2);
                    var r = Math.Clamp(gp.Scale * 0.72f * pulse, 14f * dpi, 84f * dpi);
                    using var ring = new SKPaint
                    {
                        Style = SKPaintStyle.Stroke,
                        Color = new SKColor(56, 189, 248, 220),
                        StrokeWidth = 2.2f * dpi,
                        IsAntialias = true
                    };
                    canvas.DrawOval(gp.X, gp.Y, r, r * 0.36f, ring);
                }
            }

            // Animated flow indicator pulses traveling along the exact orthogonal pipe paths
            using (var particlePaint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true })
            {
                foreach (var edge in _edges)
                {
                    if (edge.PathPoints.Count < 2) continue;
                    var highlighted = sel != null && (ReferenceEquals(edge.From, sel) || ReferenceEquals(edge.To, sel));
                    var speed = edge.IsEnergy ? 0.45 : 0.24;
                    for (var p = 0; p < 2; p++)
                    {
                        var u = (float)((_animTime * speed + p * 0.5) % 1.0);
                        var pt = SamplePolyline(edge.PathPoints, u);
                        var pr = Project(pt.X, pt.Y, pt.Z, w, h);
                        if (!pr.Visible) continue;
                        particlePaint.Color = edge.IsEnergy
                            ? new SKColor(254, 240, 138, (byte)(highlighted ? 240 : 185))
                            : SKColors.White.WithAlpha((byte)(highlighted ? 240 : 185));
                        canvas.DrawCircle(pr.X, pr.Y, (highlighted ? 3.5f : 2.3f) * dpi, particlePaint);
                    }
                }
            }

            // Unified left-side color-coded Equipment Index panel + numbered 3D pins + active/all leader lines
            _calloutHits.Clear();
            if (LabelDisplayMode != LabelMode.Off)
                DrawSideEquipmentIndex(canvas, sel, w, h, dpi);

            DrawAxisGizmo(canvas, w - 42 * dpi, 42 * dpi, 22 * dpi, dpi);
        }

        private static readonly SKColor[] CalloutPalette =
        {
            new(56, 189, 248),  // Sky Cyan
            new(251, 191, 36),  // Amber Gold
            new(52, 211, 153),  // Emerald
            new(251, 113, 133), // Coral Rose
            new(167, 139, 250), // Soft Violet
            new(251, 146, 60),  // Tangerine
            new(45, 212, 191),  // Teal
            new(244, 114, 182), // Pink
            new(163, 230, 53),  // Lime
            new(129, 140, 248), // Indigo
        };

        private static SKColor CalloutColor(Flow3DNode node) =>
            node.HasError
                ? new SKColor(248, 113, 113)
                : CalloutPalette[Math.Abs(node.StepIndex) % CalloutPalette.Length];

        private void DrawSideEquipmentIndex(SKCanvas canvas, Flow3DNode? sel, int w, int h, float dpi)
        {
            if (_nodes.Count == 0) return;

            // Project 3D anchor pin for every node
            var pinPos = new Dictionary<string, (float X, float Y)>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in _nodes)
            {
                var mesh = GlbLoader.GetModel(CategoryForKind(n.Kind));
                var mh = (mesh?.Height ?? 0.9f) * ModelScale;
                var p = Project(n.X, n.Y + mh * 0.62, n.Z, w, h);
                if (p.Visible) pinPos[n.Name] = (p.X, p.Y);
            }

            // Compute compact left-side Equipment Index panel geometry (one single clean place on the left!)
            var padX = 10f * dpi;
            var panelX = 12f * dpi;
            var panelY = 12f * dpi;
            var maxPanelH = MathF.Max(140f * dpi, h - 78f * dpi);
            var headerH = 26f * dpi;
            var availRowsH = MathF.Max(60f * dpi, maxPanelH - headerH - 10f * dpi);
            var rowH = Math.Clamp(availRowsH / Math.Max(1, _nodes.Count), 16.5f * dpi, 23f * dpi);
            var fontSize = Math.Clamp(rowH * 0.50f, 8.8f * dpi, 10.8f * dpi);

            using var titlePaint = new SKPaint
            {
                Color = new SKColor(148, 163, 184),
                TextSize = 9.5f * dpi,
                IsAntialias = true,
                FakeBoldText = true
            };
            using var rowTextPaint = new SKPaint
            {
                Color = new SKColor(226, 232, 240),
                TextSize = fontSize,
                IsAntialias = true
            };
            using var numPaint = new SKPaint
            {
                Color = new SKColor(9, 14, 26),
                TextSize = MathF.Max(8f * dpi, fontSize * 0.86f),
                TextAlign = SKTextAlign.Center,
                IsAntialias = true,
                FakeBoldText = true
            };

            // Measure widest label so the panel stays sleek and never wastes space
            var maxLabelW = 120f * dpi;
            foreach (var n in _nodes)
                maxLabelW = MathF.Max(maxLabelW, rowTextPaint.MeasureText(n.Tag));
            var panelW = Math.Clamp(maxLabelW + 46f * dpi, 170f * dpi, MathF.Min(232f * dpi, w * 0.30f));
            var visibleCount = Math.Min(_nodes.Count, Math.Max(1, (int)(availRowsH / rowH)));
            var panelH = headerH + visibleCount * rowH + 8f * dpi;
            var panelRect = new SKRect(panelX, panelY, panelX + panelW, panelY + panelH);

            // 1. Draw thin color-coded bent leader lines FIRST (underneath panel & pins)
            using var linePaint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeCap = SKStrokeCap.Round,
                StrokeJoin = SKStrokeJoin.Round,
                IsAntialias = true
            };
            for (var i = 0; i < visibleCount; i++)
            {
                var n = _nodes[i];
                if (!pinPos.TryGetValue(n.Name, out var anchor)) continue;
                var isSel = ReferenceEquals(n, sel);
                var isHov = ReferenceEquals(n, _hoveredNode);
                var drawLine = LabelDisplayMode == LabelMode.AllLines || isSel || isHov;
                if (!drawLine) continue;

                var accent = CalloutColor(n);
                var startX = panelRect.Right;
                var startY = panelY + headerH + i * rowH + rowH * 0.5f;
                var railX = startX + (14f + (i % 5) * 6f) * dpi;

                linePaint.Color = accent.WithAlpha((byte)(isSel || isHov ? 240 : 120));
                linePaint.StrokeWidth = (isSel || isHov ? 1.8f : 1.0f) * dpi;

                using var path = new SKPath();
                path.MoveTo(startX, startY);
                path.LineTo(railX, startY);
                path.LineTo(anchor.X, anchor.Y);
                canvas.DrawPath(path, linePaint);
            }

            // 2. Draw crisp color-coded numbered circular pins (1..N) right on the 3D equipment (zero text blocking!)
            using var haloPaint = new SKPaint { Style = SKPaintStyle.Fill, Color = new SKColor(9, 14, 26, 235), IsAntialias = true };
            using var pinFill = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
            using var pinRing = new SKPaint { Style = SKPaintStyle.Stroke, Color = SKColors.White, StrokeWidth = 1.6f * dpi, IsAntialias = true };

            foreach (var n in _nodes)
            {
                if (!pinPos.TryGetValue(n.Name, out var anchor)) continue;
                var isSel = ReferenceEquals(n, sel);
                var isHov = ReferenceEquals(n, _hoveredNode);
                var accent = CalloutColor(n);
                var r = (isSel || isHov ? 9.5f : 7.5f) * dpi;

                canvas.DrawCircle(anchor.X, anchor.Y, r + 1.8f * dpi, haloPaint);
                pinFill.Color = accent;
                canvas.DrawCircle(anchor.X, anchor.Y, r, pinFill);
                if (isSel || isHov)
                    canvas.DrawCircle(anchor.X, anchor.Y, r + 1.2f * dpi, pinRing);

                numPaint.TextSize = (isSel || isHov ? 9.5f : 8.2f) * dpi;
                canvas.DrawText((n.StepIndex + 1).ToString(), anchor.X, anchor.Y + numPaint.TextSize * 0.36f, numPaint);
            }

            // 3. Draw the unified left-side Equipment Index card (one place, one side!)
            using var panelBg = new SKPaint { Style = SKPaintStyle.Fill, Color = new SKColor(11, 18, 32, 232), IsAntialias = true };
            using var panelBorder = new SKPaint { Style = SKPaintStyle.Stroke, Color = new SKColor(51, 65, 85, 210), StrokeWidth = 1f * dpi, IsAntialias = true };
            using var divPaint = new SKPaint { Color = new SKColor(30, 41, 59, 220), StrokeWidth = 1f * dpi };
            using var rowHiPaint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };

            canvas.DrawRoundRect(panelRect, 10f * dpi, 10f * dpi, panelBg);
            canvas.DrawRoundRect(panelRect, 10f * dpi, 10f * dpi, panelBorder);

            canvas.DrawText($"EQUIPMENT ({_nodes.Count})", panelX + padX, panelY + 17f * dpi, titlePaint);
            canvas.DrawLine(panelX + 6f * dpi, panelY + headerH - 2f * dpi, panelRect.Right - 6f * dpi, panelY + headerH - 2f * dpi, divPaint);

            for (var i = 0; i < visibleCount; i++)
            {
                var n = _nodes[i];
                var isSel = ReferenceEquals(n, sel);
                var isHov = ReferenceEquals(n, _hoveredNode);
                var accent = CalloutColor(n);

                var ry = panelY + headerH + i * rowH;
                var rowRect = new SKRect(panelX + 4f * dpi, ry + 1f * dpi, panelRect.Right - 4f * dpi, ry + rowH - 1f * dpi);
                _calloutHits.Add((n, rowRect));

                if (isSel || isHov)
                {
                    rowHiPaint.Color = isSel ? accent.WithAlpha(55) : accent.WithAlpha(32);
                    canvas.DrawRoundRect(rowRect, 5f * dpi, 5f * dpi, rowHiPaint);
                    rowHiPaint.Color = accent;
                    canvas.DrawRoundRect(new SKRect(rowRect.Left, rowRect.Top + 2f * dpi, rowRect.Left + 3f * dpi, rowRect.Bottom - 2f * dpi), 1.5f * dpi, 1.5f * dpi, rowHiPaint);
                }

                // Numbered color badge matching the 3D pin
                var badgeR = MathF.Min(7.5f * dpi, rowH * 0.38f);
                var badgeCx = panelX + 18f * dpi;
                var badgeCy = ry + rowH * 0.5f;
                pinFill.Color = accent;
                canvas.DrawCircle(badgeCx, badgeCy, badgeR, pinFill);

                numPaint.TextSize = MathF.Max(7.5f * dpi, badgeR * 1.15f);
                canvas.DrawText((n.StepIndex + 1).ToString(), badgeCx, badgeCy + numPaint.TextSize * 0.36f, numPaint);

                // Equipment tag (cleanly ellipsized if needed)
                var textX = badgeCx + badgeR + 7f * dpi;
                var maxTextW = panelRect.Right - textX - 8f * dpi;
                var tag = n.Tag;
                if (rowTextPaint.MeasureText(tag) > maxTextW)
                {
                    while (tag.Length > 3 && rowTextPaint.MeasureText(tag + "…") > maxTextW)
                        tag = tag[..^1];
                    tag += "…";
                }
                rowTextPaint.Color = isSel || isHov ? SKColors.White : new SKColor(203, 213, 225);
                rowTextPaint.FakeBoldText = isSel;
                canvas.DrawText(tag, textX, badgeCy + fontSize * 0.35f, rowTextPaint);
            }
        }

        private void DrawAxisGizmo(SKCanvas canvas, float cx, float cy, float len, float dpi)
        {
            var axes = new (double X, double Y, double Z, SKColor Color, string Name)[]
            {
                (1, 0, 0, new SKColor(248, 113, 113), "X"),
                (0, 1, 0, new SKColor(52, 211, 153), "Y"),
                (0, 0, 1, new SKColor(56, 189, 248), "Z")
            };

            var cosY = Math.Cos(_yaw);
            var sinY = Math.Sin(_yaw);
            var cosP = Math.Cos(_pitch);
            var sinP = Math.Sin(_pitch);

            using var line = new SKPaint { StrokeWidth = 2f * dpi, IsAntialias = true, StrokeCap = SKStrokeCap.Round };
            using var txt = new SKPaint { TextSize = 10f * dpi, TextAlign = SKTextAlign.Center, IsAntialias = true };

            foreach (var (ax, ay, az, col, name) in axes)
            {
                var x1 = ax * cosY - az * sinY;
                var z1 = ax * sinY + az * cosY;
                var y2 = ay * cosP + z1 * sinP;
                var ex = cx + (float)(x1 * len);
                var ey = cy - (float)(y2 * len);
                line.Color = col;
                txt.Color = col;
                canvas.DrawLine(cx, cy, ex, ey, line);
                canvas.DrawText(name, ex + (ex - cx) * 0.28f, ey + (ey - cy) * 0.28f + 3f * dpi, txt);
            }
        }

        private SKColor NodeColor(Flow3DNode node, double tMin, double tMax, double pMin, double pMax)
        {
            if (node.HasError) return new SKColor(239, 68, 68);
            if (node.Kind == Node3DKind.EnergyStream) return new SKColor(251, 191, 36);

            if (node.Kind == Node3DKind.MaterialStream)
            {
                return ColorMode switch
                {
                    FlowColorMode.Temperature when node.TemperatureK.HasValue =>
                        ThermalRamp((node.TemperatureK.Value - tMin) / Math.Max(1.0, tMax - tMin)),
                    FlowColorMode.Pressure when node.PressurePa.HasValue =>
                        PressureRamp((node.PressurePa.Value - pMin) / Math.Max(100.0, pMax - pMin)),
                    FlowColorMode.VaporFraction when node.VaporFraction.HasValue =>
                        PhaseRamp(node.VaporFraction.Value),
                    _ => new SKColor(56, 189, 248)
                };
            }

            return node.Kind switch
            {
                Node3DKind.Column => new SKColor(99, 102, 241),
                Node3DKind.Vessel => new SKColor(59, 130, 246),
                Node3DKind.Heater => new SKColor(249, 115, 22),
                Node3DKind.Cooler => new SKColor(6, 182, 212),
                Node3DKind.HeatExchanger => new SKColor(236, 72, 153),
                Node3DKind.Rotating => new SKColor(16, 185, 129),
                Node3DKind.Reactor => new SKColor(168, 85, 247),
                Node3DKind.Valve => new SKColor(234, 179, 8),
                _ => new SKColor(100, 116, 139)
            };
        }

        private SKColor EdgeColor(Flow3DEdge edge, double tMin, double tMax, double pMin, double pMax)
        {
            if (edge.IsEnergy) return new SKColor(251, 191, 36);
            return ColorMode switch
            {
                FlowColorMode.Temperature when edge.TemperatureK.HasValue =>
                    ThermalRamp((edge.TemperatureK.Value - tMin) / Math.Max(1.0, tMax - tMin)),
                FlowColorMode.Pressure when edge.PressurePa.HasValue =>
                    PressureRamp((edge.PressurePa.Value - pMin) / Math.Max(100.0, pMax - pMin)),
                FlowColorMode.VaporFraction when edge.VaporFraction.HasValue =>
                    PhaseRamp(edge.VaporFraction.Value),
                _ => new SKColor(56, 189, 248)
            };
        }

        private static SKColor ThermalRamp(double u)
        {
            u = Math.Clamp(u, 0, 1);
            return u < 0.5
                ? LerpColor(new SKColor(56, 189, 248), new SKColor(250, 204, 21), u * 2.0)
                : LerpColor(new SKColor(250, 204, 21), new SKColor(239, 68, 68), (u - 0.5) * 2.0);
        }

        private static SKColor PressureRamp(double u)
        {
            u = Math.Clamp(u, 0, 1);
            return LerpColor(new SKColor(45, 212, 191), new SKColor(168, 85, 247), u);
        }

        private static SKColor PhaseRamp(double vf)
        {
            vf = Math.Clamp(vf, 0, 1);
            return LerpColor(new SKColor(37, 99, 235), new SKColor(251, 146, 60), vf);
        }

        private static SKColor LerpColor(SKColor a, SKColor b, double t)
        {
            return new SKColor(
                (byte)(a.Red + (b.Red - a.Red) * t),
                (byte)(a.Green + (b.Green - a.Green) * t),
                (byte)(a.Blue + (b.Blue - a.Blue) * t));
        }
    }
}
