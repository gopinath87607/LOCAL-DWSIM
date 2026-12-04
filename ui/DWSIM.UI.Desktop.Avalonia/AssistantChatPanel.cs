using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Material.Icons;
using Material.Icons.Avalonia;

namespace DWSIM.UI.Desktop.Avalonia;

/// <summary>
/// Native side panel for the LOCAL-DWSIM Assistant. It talks to the local open assistant server
/// (tools/DWSIM.Assistant) over the same HTTP/SSE API the browser page used, so no WebView or
/// WebKitGTK is involved.
/// </summary>
public sealed class AssistantChatPanel : UserControl
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly SolidColorBrush PageBrush = Brush("#F6F8FC");
    private static readonly SolidColorBrush PanelBrush = Brush("#EEF2F8");
    private static readonly SolidColorBrush BorderBrush = Brush("#E2E8F0");
    private static readonly SolidColorBrush TextBrush = Brush("#0F172A");
    private static readonly SolidColorBrush MutedBrush = Brush("#64748B");
    private static readonly SolidColorBrush UserBrush = Brush("#DBEAFE");
    private static readonly SolidColorBrush AssistantBrush = Brush("#FFFFFF");
    private static readonly SolidColorBrush AccentBrush = Brush("#2563EB");
    private static readonly SolidColorBrush Accent2Brush = Brush("#1E40AF");
    private static readonly SolidColorBrush HoverBrush = Brush("#EFF6FF");
    private static readonly SolidColorBrush OkBrush = Brush("#16A34A");
    private static readonly SolidColorBrush WarnBrush = Brush("#D97706");
    private static readonly SolidColorBrush DangerBrush = Brush("#DC2626");
    private static readonly SolidColorBrush ToolBrush = Brush("#FEF9E7");
    private static readonly SolidColorBrush OnAccentBrush = Brush("#DBEAFE");
    private static readonly BoxShadows SoftShadow = new(new BoxShadow
    {
        OffsetX = 0,
        OffsetY = 4,
        Blur = 16,
        Color = Color.Parse("#120F172A")
    });

    private readonly Uri _baseUri;
    private readonly string _token;
    private readonly string _shellUrl;
    private readonly string _shellToken;
    private readonly bool _startPage;
    private readonly StackPanel _messageStack;
    private readonly ScrollViewer _scroll;
    private readonly TextBox _input;
    private readonly Button _micButton;
    private readonly Button _sendButton;
    private readonly Button _stopButton;
    private readonly TextBlock _subtitle;
    private readonly TextBlock _mcpStatus;
    private readonly TextBlock _liveStatus;
    private readonly TextBlock _voiceStatus;
    private readonly ComboBox _profileBox;
    private readonly ProgressBar _progress;

    private readonly List<ChatTurn> _history = new();
    private readonly Dictionary<string, ToolCard> _toolCards = new();
    private readonly DispatcherTimer _statusTimer;
    private readonly DispatcherTimer? _askTimer;
    private static string? _lastAskId;
    private bool _voiceEnabled = true;
    private ToggleButton _liveToggle;
    private bool _liveMode;
    private static bool _liveModePreferred =
        Environment.GetEnvironmentVariable("DWSIM_ASSISTANT_LIVE") == "1";

    private ToggleButton? _handsFreeToggle;
    private TextBlock? _handsFreeStatus;
    private HandsFreeVoiceController? _voiceController;
    private DispatcherTimer? _handsFreeTimer;
    private bool _handsFree;
    private bool _keepHandsFreePreference;
    private bool _voiceProcessing;
    private bool _speaking;
    private HandsFreeState _voiceState = HandsFreeState.Stopped;
    private Process? _speakProcess;
    private CancellationTokenSource? _speakCancellation;
    private DateTime _handsFreeHoldUntil = DateTime.MinValue;
    private static bool _handsFreePreferred =
        Environment.GetEnvironmentVariable("DWSIM_ASSISTANT_HANDSFREE") == "1";
    private static readonly bool HandsFreeDebug =
        Environment.GetEnvironmentVariable("DWSIM_ASSISTANT_HANDSFREE_DEBUG") == "1";
    private static readonly string? HandsFreeSelfTest =
        Environment.GetEnvironmentVariable("DWSIM_ASSISTANT_HANDSFREE_SELFTEST");
    private static readonly bool HandsFreeSelfTestOnly =
        Environment.GetEnvironmentVariable("DWSIM_ASSISTANT_HANDSFREE_SELFTEST_ONLY") == "1";
    private static bool _handsFreeSelfTestScheduled;
    private static AssistantChatPanel? _handsFreeOwner;

    private CancellationTokenSource _turnCancellation;
    private SelectableTextBlock _currentAssistantBlock;
    private string _assistantText = "";
    private bool _streaming;
    private string _recordingId;
    private string _lastAssistantText = "";
    private bool _turnNoticeShown;
    private int _profileIndex;
    private Expander _thinkingBubble;
    private TextBlock _thinkingText;
    private ScrollViewer _thinkingScroll;
    private readonly StringBuilder _currentThinking = new();
    private readonly StringBuilder _turnThinking = new();
    private readonly StringBuilder _turnToolContext = new();
    private long _storeRevision;
    private bool _sessionSent;

    public AssistantChatPanel(
        Uri assistantUri,
        string token,
        string shellUrl = null,
        string shellToken = null,
        bool startPage = false)
    {
        _baseUri = new Uri(assistantUri.GetLeftPart(UriPartial.Authority) + "/");
        _token = token ?? "";
        _shellUrl = shellUrl;
        _shellToken = shellToken;
        _startPage = startPage;
        _liveMode = !_startPage && _liveModePreferred;

        Background = PageBrush;
        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto,Auto")
        };

        // ── header ─────────────────────────────────────────────────────────────────────────
        var logoMark = new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(8),
            Background = Brush("#22FFFFFF"),
            BorderBrush = Brush("#66FFFFFF"),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = BrandMark(28)
        };
        var logoOrbit = new Grid
        {
            Width = 38,
            Height = 38,
            RenderTransform = new RotateTransform(),
            RenderTransformOrigin = RelativePoint.Center,
            Classes = { "orbit" }
        };
        logoOrbit.Children.Add(new Ellipse
        {
            Width = 36,
            Height = 36,
            Stroke = Brush("#55FFFFFF"),
            StrokeThickness = 1,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        logoOrbit.Children.Add(new Border
        {
            Width = 5,
            Height = 5,
            CornerRadius = new CornerRadius(2.5),
            Background = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top
        });
        var logo = new Grid
        {
            Width = 38,
            Height = 38,
            VerticalAlignment = VerticalAlignment.Center
        };
        logo.Children.Add(logoOrbit);
        logo.Children.Add(logoMark);
        var headerText = new StackPanel
        {
            Spacing = 1,
            VerticalAlignment = VerticalAlignment.Center,
            ClipToBounds = true
        };
        headerText.Children.Add(new TextBlock
        {
            Text = "LOCAL-DWSIM Assistant",
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap
        });
        _subtitle = new TextBlock
        {
            Text = "connecting…",
            FontSize = 10.5,
            Foreground = OnAccentBrush
        };
        headerText.Children.Add(_subtitle);
        var headerLeft = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
        headerLeft.Children.Add(logo);
        Grid.SetColumn(headerText, 1);
        headerLeft.Children.Add(headerText);

        var headerButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        headerButtons.Children.Add(HeaderIconButton(MaterialIconKind.Add, "New chat", NewChat));
        headerButtons.Children.Add(HeaderIconButton(MaterialIconKind.ContentCopy, "Copy the whole conversation", () => _ = CopyAllAsync()));
        headerButtons.Children.Add(HeaderIconButton(MaterialIconKind.TuneVariant, "AI Models & Connections Hub", () => _ = OpenSettingsAsync()));

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(headerLeft);
        Grid.SetColumn(headerButtons, 1);
        header.Children.Add(headerButtons);
        var headerBorder = new Border
        {
            Background = AccentGradient(),
            Padding = new Thickness(12, 10),
            Child = header
        };
        root.Children.Add(headerBorder);

        _progress = new ProgressBar
        {
            IsIndeterminate = true,
            IsVisible = false,
            Height = 3,
            Foreground = AccentBrush,
            Background = Brushes.Transparent,
            Margin = new Thickness(0)
        };
        var progressHost = new Border { Height = 3, Background = PageBrush, Child = _progress };
        Grid.SetRow(progressHost, 1);
        root.Children.Add(progressHost);

        // ── profile + status row ───────────────────────────────────────────────────────────
        var profileRow = new StackPanel { Spacing = 6 };
        _profileBox = new ComboBox
        {
            MinWidth = 180,
            MaxWidth = 260,
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = PanelBrush,
            BorderBrush = BorderBrush
        };
        _profileBox.SelectionChanged += (_, _) => _profileIndex = Math.Max(0, _profileBox.SelectedIndex);
        var profileStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        profileStack.Children.Add(new TextBlock
        {
            Text = "Model",
            FontSize = 10,
            Foreground = MutedBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        profileStack.Children.Add(_profileBox);

        var modeRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (!_startPage)
        {
            _liveToggle = new ToggleButton
            {
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    Children =
                    {
                        new MaterialIcon
                        {
                            Kind = MaterialIconKind.Eye,
                            Width = 13,
                            Height = 13,
                            VerticalAlignment = VerticalAlignment.Center
                        },
                        new TextBlock { Text = "Live", FontSize = 10, VerticalAlignment = VerticalAlignment.Center }
                    }
                },
                IsChecked = _liveMode,
                Padding = new Thickness(8, 3),
                MinHeight = 0,
                VerticalAlignment = VerticalAlignment.Center,
                Background = PageBrush,
                BorderBrush = BorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12)
            };
            ToolTip.SetTip(_liveToggle, "Live edit: the assistant works on the open flowsheet canvas; headless tools are disabled");
            _liveToggle.Checked += (_, _) =>
            {
                StyleModeToggle(_liveToggle, true);
                SetLiveMode(true);
            };
            _liveToggle.Unchecked += (_, _) =>
            {
                StyleModeToggle(_liveToggle, false);
                SetLiveMode(false);
            };
            StyleModeToggle(_liveToggle, _liveMode);
            modeRow.Children.Add(_liveToggle);
        }

        _handsFreeToggle = new ToggleButton
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children =
                {
                    new MaterialIcon
                    {
                        Kind = MaterialIconKind.Headphones,
                        Width = 13,
                        Height = 13,
                        VerticalAlignment = VerticalAlignment.Center
                    },
                    new TextBlock { Text = "Hands-free", FontSize = 10, VerticalAlignment = VerticalAlignment.Center }
                }
            },
            IsChecked = _handsFreePreferred,
            Padding = new Thickness(8, 3),
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Center,
            Background = PageBrush,
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12)
        };
        ToolTip.SetTip(_handsFreeToggle, "Hands-free: speak directly (no wake word needed) and hear replies spoken back");
        _handsFreeToggle.Checked += (_, _) =>
        {
            StyleModeToggle(_handsFreeToggle, true);
            SetHandsFree(true);
        };
        _handsFreeToggle.Unchecked += (_, _) =>
        {
            StyleModeToggle(_handsFreeToggle, false);
            SetHandsFree(false);
        };
        StyleModeToggle(_handsFreeToggle, _handsFreePreferred);
        modeRow.Children.Add(_handsFreeToggle);

        profileRow.Children.Add(profileStack);
        if (modeRow.Children.Count > 0) profileRow.Children.Add(modeRow);
        var statusRow = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        _mcpStatus = StatusPill("MCP: …");
        _liveStatus = StatusPill("Flowsheet: …");
        _voiceStatus = StatusPill("Voice: …");
        _handsFreeStatus = StatusPill("Hands-free: off");
        _handsFreeStatus.IsVisible = false;
        statusRow.Children.Add(_mcpStatus);
        statusRow.Children.Add(_liveStatus);
        statusRow.Children.Add(_voiceStatus);
        statusRow.Children.Add(_handsFreeStatus);
        profileRow.Children.Add(statusRow);

        var profileBorder = new Border
        {
            Background = PanelBrush,
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 7),
            Child = profileRow
        };
        Grid.SetRow(profileBorder, 2);
        root.Children.Add(profileBorder);

        // ── messages ──────────────────────────────────────────────────────────────────────
        _messageStack = new StackPanel { Spacing = 10, Margin = new Thickness(12) };
        _scroll = new ScrollViewer
        {
            Content = _messageStack,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = PageBrush
        };
        RestoreHistory();
        Grid.SetRow(_scroll, 3);
        root.Children.Add(_scroll);
        // ── composer ──────────────────────────────────────────────────────────────────────
        _micButton = IconButton(MaterialIconKind.Microphone, "Push to talk", ToggleMicAsync);
        _input = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Watermark = "Ask about the flowsheet…",
            MinHeight = 52,
            MaxHeight = 140,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = TextBrush,
            VerticalContentAlignment = VerticalAlignment.Top
        };
        // Tunnel the handler so Enter is intercepted before the TextBox's own key handling
        // inserts a newline (its class handler runs before bubbling instance handlers).
        _input.AddHandler(InputElement.KeyDownEvent, async (_, e) =>
        {
            if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                e.Handled = true;
                await SendAsync();
            }
        }, RoutingStrategies.Tunnel);
        _stopButton = SmallButton("Stop", (_, _) => StopStreaming());
        _stopButton.IsVisible = false;
        _sendButton = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new MaterialIcon
                    {
                        Kind = MaterialIconKind.Send,
                        Width = 16,
                        Height = 16,
                        Foreground = Brushes.White,
                        VerticalAlignment = VerticalAlignment.Center
                    },
                    new TextBlock { Text = "Send", VerticalAlignment = VerticalAlignment.Center }
                }
            },
            Background = AccentBrush,
            Foreground = Brushes.White,
            BorderBrush = AccentBrush,
            Padding = new Thickness(16, 8),
            FontWeight = FontWeight.SemiBold
        };
        AddHover(_sendButton, AccentBrush, Accent2Brush);
        _sendButton.Click += async (_, _) => await SendAsync();

        var composer = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto") };
        composer.Children.Add(_micButton);
        Grid.SetColumn(_input, 1);
        _input.Margin = new Thickness(6, 0);
        composer.Children.Add(_input);
        Grid.SetColumn(_stopButton, 2);
        _stopButton.Margin = new Thickness(0, 0, 6, 0);
        composer.Children.Add(_stopButton);
        Grid.SetColumn(_sendButton, 3);
        composer.Children.Add(_sendButton);

        var composerShell = new Border
        {
            Background = PanelBrush,
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(6),
            BoxShadow = SoftShadow,
            Child = composer
        };

        var composerBorder = new Border
        {
            Background = PageBrush,
            Padding = new Thickness(12, 10),
            Child = composerShell
        };
        Grid.SetRow(composerBorder, 4);
        root.Children.Add(composerBorder);

        var hint = new TextBlock
        {
            Text = "Enter sends · Shift+Enter for a new line",
            FontSize = 10,
            Foreground = MutedBrush,
            Margin = new Thickness(12, 0, 12, 8)
        };
        Grid.SetRow(hint, 5);
        root.Children.Add(hint);

        Content = root;

        // Demo recording hook: a flowsheet panel can type and send a prompt by itself when the
        // environment asks for it. It is inert unless DWSIM_ASSISTANT_DEMO_PROMPT is set.
        var demoPrompt = Environment.GetEnvironmentVariable("DWSIM_ASSISTANT_DEMO_PROMPT");
        if (!_startPage && _liveMode && !string.IsNullOrWhiteSpace(demoPrompt))
        {
            var delayMs = int.TryParse(
                Environment.GetEnvironmentVariable("DWSIM_ASSISTANT_DEMO_DELAY_MS"), out var ms)
                ? ms : 8000;
            var demoDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delayMs) };
            demoDelay.Tick += (_, _) =>
            {
                demoDelay.Stop();
                _ = TypeDemoPromptAsync(demoPrompt);
            };
            demoDelay.Start();
        }

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _statusTimer.Tick += async (_, _) => await RefreshStatusAsync();
        _statusTimer.Start();

        if (!_startPage)
        {
            _askTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
            _askTimer.Tick += async (_, _) => await PollAskAsync();
            _askTimer.Start();
        }

        _handsFreeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _handsFreeTimer.Tick += (_, _) => UpdateHandsFreeStatus();

        AttachedToVisualTree += (_, _) =>
        {
            SyncHistoryFromStore();
            if (_handsFreeToggle?.IsChecked == true && !_handsFree) SetHandsFree(true);
            _ = InitializeAsync();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _turnCancellation?.Cancel();
            _statusTimer.Stop();
            _askTimer?.Stop();
            _handsFreeTimer?.Stop();
            _keepHandsFreePreference = true;
            try
            {
                if (_handsFreeToggle?.IsChecked == true) _handsFreeToggle.IsChecked = false;
                else if (_handsFree) SetHandsFree(false);
            }
            finally
            {
                _keepHandsFreePreference = false;
            }
        };
    }

    private async Task InitializeAsync()
    {
        await SendSessionAsync();
        await RefreshStatusAsync();
        await RefreshVoiceAsync();
        if (!_startPage) await PollAskAsync();
    }

    /// <summary>Hands the bridge tokens to the assistant server; retried until the server is up.</summary>
    private async Task SendSessionAsync()
    {
        if (_sessionSent) return;
        if (string.IsNullOrWhiteSpace(_token) && string.IsNullOrWhiteSpace(_shellToken))
        {
            _sessionSent = true;
            return;
        }

        try
        {
            using var session = await PostJsonAsync("api/session", new
            {
                token = _token,
                shellUrl = _shellUrl,
                shellToken = _shellToken
            });
            _sessionSent = true;
        }
        catch
        {
            // The server may still be starting; RefreshStatus retries this.
        }
    }

    // ── status and profiles ────────────────────────────────────────────────────────────────

    private async Task RefreshStatusAsync()
    {
        try
        {
            using var status = await GetJsonAsync("api/status");
            var root = status.RootElement;
            var mcp = root.GetProperty("mcp").GetString() ?? "";
            var live = root.GetProperty("live").GetString() ?? "";
            var toolCount = root.TryGetProperty("tools", out var toolsElement) &&
                            toolsElement.ValueKind == JsonValueKind.Array
                ? toolsElement.GetArrayLength()
                : 0;
            var liveReady = live == "ready";
            _voiceEnabled = !root.TryGetProperty("voice", out var voiceElement) ||
                            !voiceElement.TryGetProperty("enabled", out var voiceEnabledElement) ||
                            voiceEnabledElement.GetBoolean();

            var stateLabel = mcp.StartsWith("ready") || mcp.StartsWith("disabled")
                ? "Online"
                : mcp.StartsWith("failed")
                    ? "MCP error"
                    : "Starting…";
            _subtitle.Text = stateLabel +
                             (toolCount > 0 ? " · " + toolCount + " tools" : "");
            PaintPill(_mcpStatus, "MCP: " + mcp,
                mcp.StartsWith("ready") ? OkBrush
                : mcp.StartsWith("failed") ? DangerBrush
                : mcp.StartsWith("disabled") ? MutedBrush
                : WarnBrush);
            PaintPill(_liveStatus, "Flowsheet: " + live, live == "ready" ? OkBrush : WarnBrush);
            if (_startPage)
            {
                var ready = !string.IsNullOrWhiteSpace(_shellToken);
                PaintPill(_liveStatus, "Start page: " + (ready ? "ready" : "connecting"), ready ? OkBrush : WarnBrush);
            }

            if (!_sessionSent) await SendSessionAsync();

            var names = new List<string>();
            if (root.TryGetProperty("profiles", out var profiles) && profiles.ValueKind == JsonValueKind.Array)
            {
                foreach (var profile in profiles.EnumerateArray())
                {
                    var name = profile.TryGetProperty("name", out var value) ? value.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
                }
            }

            var selected = _profileBox.SelectedItem as string;
            if (names.Count > 0)
            {
                _profileBox.ItemsSource = names;
                if (selected != null && names.Contains(selected))
                    _profileBox.SelectedItem = selected;
                else if (root.TryGetProperty("activeProfile", out var active) && names.Contains(active.GetString()))
                    _profileBox.SelectedItem = active.GetString();
                else
                    _profileBox.SelectedIndex = _profileIndex < names.Count ? _profileIndex : 0;
            }
        }
        catch (Exception ex)
        {
            _subtitle.Text = "assistant server unreachable";
            PaintPill(_mcpStatus, "MCP: offline", DangerBrush);
            ToolTip.SetTip(_mcpStatus, ex.Message);
        }
    }

    private async Task RefreshVoiceAsync()
    {
        if (!_voiceEnabled)
        {
            PaintPill(_voiceStatus, "Voice: off", MutedBrush);
            return;
        }
        try
        {
            using var health = await GetJsonAsync("api/voice/health");
            var ok = health.RootElement.TryGetProperty("ok", out var value) && value.GetBoolean();
            PaintPill(_voiceStatus, "Voice: " + (ok ? "ready" : "offline"), ok ? OkBrush : DangerBrush);
        }
        catch
        {
            PaintPill(_voiceStatus, "Voice: offline", DangerBrush);
        }
    }

    private async Task PollAskAsync()
    {
        if (_streaming) return;
        try
        {
            using var doc = await GetJsonAsync("api/ask");
            if (!doc.RootElement.TryGetProperty("ask", out var ask) || ask.ValueKind != JsonValueKind.Object)
                return;
            var id = ask.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            if (string.IsNullOrEmpty(id) || string.Equals(id, _lastAskId, StringComparison.Ordinal))
                return;
            _lastAskId = id;
            var prompt = FormatAskPrompt(ask);
            if (string.IsNullOrWhiteSpace(prompt)) return;
            _input.Text = prompt;
            await SendAsync();
        }
        catch
        {
            // Best-effort poll; ignore transient errors.
        }
    }

    private static string FormatAskPrompt(JsonElement ask)
    {
        var msg = ask.TryGetProperty("message", out var msgEl) ? (msgEl.GetString() ?? "").Trim() : "";
        if (ask.TryGetProperty("object", out var obj) && obj.ValueKind == JsonValueKind.Object)
        {
            var tag = obj.TryGetProperty("tag", out var tagEl) ? tagEl.GetString() : null;
            var type = obj.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;
            if (!string.IsNullOrWhiteSpace(tag))
            {
                var label = string.IsNullOrWhiteSpace(type) ? tag : $"{tag} ({type})";
                return string.IsNullOrWhiteSpace(msg)
                    ? $"Help me diagnose the error on {label}."
                    : $"Help me with {label}: {msg}";
            }
        }
        return msg;
    }

    // ── live edit mode ───────────────────────────────────────────────────────────────────

    private void SetLiveMode(bool on)
    {
        _liveMode = on;
        _liveModePreferred = on;
        // The open flowsheet canvas is the live view. Live mode only changes how the
        // assistant works (live_* tools, headless tools disabled, expanded tool cards);
        // it does not open a second, read-only canvas window.
    }

    // ── chat ──────────────────────────────────────────────────────────────────────────────

    private async Task TypeDemoPromptAsync(string prompt)
    {
        if (_streaming) return;
        _input.Text = "";
        foreach (var ch in prompt)
        {
            _input.Text += ch;
            _input.CaretIndex = _input.Text.Length;
            await Task.Delay(28);
        }
        await Task.Delay(500);
        await SendAsync();
    }

    private async Task SendAsync()
    {
        if (_streaming) return;
        var text = (_input.Text ?? "").Trim();
        if (text.Length == 0) return;

        _input.Text = "";
        AddUserMessage(text);
        _history.Add(new ChatTurn("user", text));
        _storeRevision = AssistantChatStore.Add(new AssistantChatEntry { Role = "user", Content = text });

        _streaming = true;
        _assistantText = "";
        _currentAssistantBlock = null;
        _toolCards.Clear();
        _currentThinking.Clear();
        _turnThinking.Clear();
        _turnToolContext.Clear();
        _turnNoticeShown = false;
        _sendButton.IsVisible = false;
        _stopButton.IsVisible = true;
        _turnCancellation = new CancellationTokenSource();
        _progress.IsVisible = true;
        ShowThinking();

        if (_handsFree)
        {
            _voiceController?.Pause();
            UpdateHandsFreeStatus();
        }

        var canceled = false;
        var failed = false;

        try
        {
            var body = new Dictionary<string, object>
            {
                ["messages"] = _history.Select(h => new
                {
                    role = h.Role,
                    content = ModelContent(h)
                }).ToArray(),
                ["profile"] = _profileBox.SelectedItem as string,
                ["liveOnly"] = _liveMode
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUri, "api/chat"))
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
            };
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, _turnCancellation.Token);
            if (!response.IsSuccessStatusCode)
            {
                var detail = await response.Content.ReadAsStringAsync(_turnCancellation.Token);
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(detail) ? response.ReasonPhrase : detail);
            }

            using var stream = await response.Content.ReadAsStreamAsync(_turnCancellation.Token);
            using var reader = new StreamReader(stream);
            // Never test StreamReader.EndOfStream here: it performs a synchronous read and blocks
            // the UI thread until the next SSE event arrives, freezing the whole window between
            // tokens. Read asynchronously until the server closes the stream (null line).
            while (true)
            {
                var line = await reader.ReadLineAsync(_turnCancellation.Token);
                if (line == null) break;
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var json = line.Substring(5).Trim();
                if (json.Length == 0) continue;

                using var document = JsonDocument.Parse(json);
                HandleEvent(document.RootElement);
            }
        }
        catch (OperationCanceledException)
        {
            // Stop pressed or the panel was closed.
            canceled = true;
        }
        catch (Exception ex)
        {
            failed = true;
            AddErrorMessage(ex.Message);
        }
        finally
        {
            _streaming = false;
            _turnCancellation?.Dispose();
            _turnCancellation = null;
            _sendButton.IsVisible = true;
            _stopButton.IsVisible = false;
            _progress.IsVisible = false;
            FinishThinking();
            if (_currentAssistantBlock != null && !string.IsNullOrEmpty(_currentAssistantBlock.Text))
                ApplyMarkdown(_currentAssistantBlock, _currentAssistantBlock.Text);
            _currentAssistantBlock = null;
            var answer = _assistantText.Trim();
            var toolContext = _turnToolContext.ToString().Trim();
            if (!canceled && !failed && !_turnNoticeShown &&
                answer.Length == 0 && _toolCards.Count > 0)
            {
                AddAssistantMessage("The tool run finished without a final summary. " +
                                    "Ask me to continue and I'll report the results.");
            }
            if (!canceled && !failed && (answer.Length > 0 || toolContext.Length > 0))
            {
                _history.Add(new ChatTurn("assistant", answer, toolContext));
                _storeRevision = AssistantChatStore.Add(new AssistantChatEntry
                {
                    Role = "assistant",
                    Content = answer.Length > 0 ? answer : "(Tool run completed.)",
                    Thinking = _turnThinking.ToString().Trim(),
                    ToolContext = toolContext
                });
            }
            _lastAssistantText = answer;

            if (_handsFree)
            {
                if (!canceled && !failed && answer.Length > 0)
                    await SpeakForHandsFreeAsync(answer);

                if (_handsFree && _voiceController != null)
                {
                    // Brief room-echo drain while mic remains muted so trailing speaker reverb
                    // never re-triggers the microphone.
                    try { await Task.Delay(240); } catch { }
                    if (_handsFree && _voiceController != null && !_streaming && !_speaking && !_voiceProcessing)
                    {
                        _voiceState = HandsFreeState.Listening;
                        _voiceController.Resume();
                        UpdateHandsFreeStatus();
                    }
                }
            }
        }
    }

    /// <summary>
    /// The model gets the visible answer plus the compact tool results captured for that turn;
    /// the UI shows only the answer. This is what lets a later turn (or a later flowsheet)
    /// refer back to numbers that were produced by tools.
    /// </summary>
    private static string ModelContent(ChatTurn turn)
    {
        if (string.IsNullOrWhiteSpace(turn.ToolContext)) return turn.Content;
        return turn.Content + "\n\nTool results from this turn (for your context):\n" + turn.ToolContext;
    }

    private void HandleEvent(JsonElement evt)
    {
        var type = evt.TryGetProperty("type", out var typeValue) ? typeValue.GetString() : null;
        switch (type)
        {
            case "text":
            {
                FinishThinking();
                var piece = evt.GetProperty("text").GetString() ?? "";
                if (_currentAssistantBlock == null)
                    _currentAssistantBlock = AddAssistantMessage("");
                _currentAssistantBlock.Text += piece;
                _currentAssistantBlock.Tag = _currentAssistantBlock.Text;
                _assistantText += piece;
                ScrollToEnd();
                break;
            }
            case "thinking":
            {
                // Reasoning is shown in a collapsible "Thinking" expander. It streams open
                // while the model reasons, then collapses when the answer starts, so it stays
                // in the transcript without crowding the answer.
                var piece = evt.TryGetProperty("text", out var thinkingValue) ? thinkingValue.GetString() : null;
                if (string.IsNullOrEmpty(piece)) break;

                _turnThinking.Append(piece);
                if (_thinkingBubble == null) ShowThinking();
                _currentThinking.Append(piece);
                if (_currentThinking.Length > 20_000)
                    _currentThinking.Remove(0, _currentThinking.Length - 20_000);
                if (_turnThinking.Length > 20_000)
                    _turnThinking.Remove(0, _turnThinking.Length - 20_000);
                if (_thinkingText != null)
                    _thinkingText.Text = _currentThinking.ToString();
                _thinkingScroll?.ScrollToEnd();
                ScrollToEnd();
                break;
            }
            case "tool_start":
            {
                FinishThinking();
                if (_currentAssistantBlock != null && !string.IsNullOrEmpty(_currentAssistantBlock.Text))
                    ApplyMarkdown(_currentAssistantBlock, _currentAssistantBlock.Text);
                _currentAssistantBlock = null;
                var id = evt.GetProperty("id").GetString() ?? Guid.NewGuid().ToString("N");
                var name = evt.GetProperty("name").GetString() ?? "tool";
                var arguments = evt.TryGetProperty("arguments", out var args) ? args.GetString() : "";
                AddToolCard(id, name, arguments ?? "");
                break;
            }
            case "tool_end":
            {
                var id = evt.GetProperty("id").GetString() ?? "";
                var ok = evt.TryGetProperty("ok", out var okValue) && okValue.GetBoolean();
                var content = evt.TryGetProperty("content", out var contentValue) ? contentValue.GetString() : "";
                FinishToolCard(id, ok, content ?? "");
                break;
            }
            case "done":
            {
                var stop = evt.TryGetProperty("stop", out var stopValue) ? stopValue.GetString() : null;
                if (string.Equals(stop, "max_tool_rounds", StringComparison.OrdinalIgnoreCase))
                {
                    _turnNoticeShown = true;
                    AddAssistantMessage("I reached the tool-call limit before finishing this run. " +
                                        "The tool results above are real; ask me to continue and I'll pick up from there.");
                }
                break;
            }
            case "error":
            {
                FinishThinking();
                var message = evt.TryGetProperty("message", out var messageValue) ? messageValue.GetString() : "The assistant failed.";
                AddErrorMessage(message ?? "The assistant failed.");
                break;
            }
        }
    }

    private void StopStreaming()
    {
        _turnCancellation?.Cancel();
        if (_speaking) StopSpeaking();
    }

    private void NewChat()
    {
        _turnCancellation?.Cancel();
        _storeRevision = AssistantChatStore.Clear();
        _history.Clear();
        _messageStack.Children.Clear();
        _toolCards.Clear();
        _assistantText = "";
        _lastAssistantText = "";
        _currentThinking.Clear();
        _turnThinking.Clear();
        _turnToolContext.Clear();
        _thinkingBubble = null;
        _thinkingText = null;
        _thinkingScroll = null;
        AddWelcome();
    }

    private async Task CopyAllAsync()
    {
        var builder = new StringBuilder();
        foreach (var turn in _history)
            builder.AppendLine(turn.Role == "user" ? "You: " : "Assistant: ").AppendLine(turn.Content).AppendLine();
        var top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard != null)
            await top.Clipboard.SetTextAsync(builder.ToString());
    }

    // ── messages and tool cards ───────────────────────────────────────────────────────────

    private void RestoreHistory()
    {
        var (entries, revision) = AssistantChatStore.Snapshot();
        _storeRevision = revision;
        if (entries.Count == 0)
        {
            AddWelcome();
            return;
        }
        RenderEntries(entries);
    }

    private void RenderEntries(List<AssistantChatEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (string.Equals(entry.Role, "user", StringComparison.OrdinalIgnoreCase))
            {
                AddUserMessage(entry.Content);
                _history.Add(new ChatTurn("user", entry.Content));
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(entry.Thinking))
                    _messageStack.Children.Add(BuildThinkingExpander(entry.Thinking, expanded: false));
                AddAssistantMessage(entry.Content);
                _history.Add(new ChatTurn("assistant", entry.Content, entry.ToolContext));
            }
        }
        Dispatcher.UIThread.Post(ScrollToEnd, DispatcherPriority.Background);
    }

    /// <summary>
    /// Another panel (the welcome screen or a different flowsheet) may have advanced the shared
    /// conversation while this panel was detached. Re-render it when the panel is shown again.
    /// </summary>
    private void SyncHistoryFromStore()
    {
        if (_streaming) return;

        var (entries, revision) = AssistantChatStore.Snapshot();
        if (revision == _storeRevision) return;

        _storeRevision = revision;
        _history.Clear();
        _toolCards.Clear();
        _messageStack.Children.Clear();
        _currentAssistantBlock = null;
        _thinkingBubble = null;
        _thinkingText = null;
        _thinkingScroll = null;
        _currentThinking.Clear();

        if (entries.Count == 0) AddWelcome();
        else RenderEntries(entries);
    }

    private void AddWelcome()
    {
        var stack = new StackPanel { Spacing = 10, Margin = new Thickness(4, 18, 4, 6) };
        var badge = new Border
        {
            Width = 56,
            Height = 56,
            CornerRadius = new CornerRadius(16),
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = BrandMark(56)
        };
        var badgeOrbit = new Grid
        {
            Width = 66,
            Height = 66,
            RenderTransform = new RotateTransform(),
            RenderTransformOrigin = RelativePoint.Center,
            Classes = { "orbit" }
        };
        badgeOrbit.Children.Add(new Ellipse
        {
            Width = 64,
            Height = 64,
            Stroke = Brush("#551A73E8"),
            StrokeThickness = 1,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        badgeOrbit.Children.Add(new Border
        {
            Width = 6,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Background = AccentBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top
        });
        var badgeHost = new Grid
        {
            Width = 66,
            Height = 66,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        badgeHost.Children.Add(badgeOrbit);
        badgeHost.Children.Add(badge);
        stack.Children.Add(badgeHost);
        stack.Children.Add(new TextBlock
        {
            Text = _startPage
                ? "What would you like to work on?"
                : "How can I help with this flowsheet?",
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            Foreground = TextBrush,
            TextWrapping = TextWrapping.Wrap
        });
        stack.Children.Add(new TextBlock
        {
            Text = _startPage
                ? "I can look through your recent files, samples and case library, recommend one, and open it — or create a new simulation."
                : "I can inspect it, build and connect units, set feeds, solve it, or design a new process from scratch.",
            FontSize = 12,
            Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap
        });

        var chips = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        var prompts = _startPage
            ? new[]
            {
                ("What should I open?", MaterialIconKind.Search),
                ("Open my most recent simulation", MaterialIconKind.History),
                ("Create a new simulation", MaterialIconKind.Add)
            }
            : new[]
            {
                ("Summarize this flowsheet", MaterialIconKind.Text),
                ("Check and solve it", MaterialIconKind.CheckCircleOutline),
                ("List compounds and property packages", MaterialIconKind.Flask)
            };

        foreach (var (prompt, icon) in prompts)
        {
            var chip = StyledChip(prompt, icon);
            var text = prompt;
            chip.Click += async (_, _) =>
            {
                _input.Text = text;
                await SendAsync();
            };
            chips.Children.Add(chip);
        }
        stack.Children.Add(chips);

        _messageStack.Children.Add(stack);
        AnimateIn(stack);
    }

    private void ShowThinking()
    {
        if (_thinkingBubble != null) FinishThinking();
        _currentThinking.Clear();
        _thinkingText = new TextBlock
        {
            Text = "Assistant is thinking…",
            FontSize = 11,
            Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap
        };
        _thinkingScroll = new ScrollViewer
        {
            Content = _thinkingText,
            MaxHeight = 260,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        _thinkingBubble = new Expander
        {
            Header = ThinkingHeader(),
            Content = _thinkingScroll,
            IsExpanded = true,
            Background = AssistantBrush,
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 2, 10, 8),
            Margin = new Thickness(0, 0, 0, 6),
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            MaxWidth = 540
        };
        AnimateIn(_thinkingBubble);
        _messageStack.Children.Add(_thinkingBubble);
        ScrollToEnd();
    }

    private Control ThinkingHeader()
    {
        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children =
            {
                new MaterialIcon
                {
                    Kind = MaterialIconKind.Lightbulb,
                    Width = 14,
                    Height = 14,
                    Foreground = MutedBrush,
                    VerticalAlignment = VerticalAlignment.Center
                },
                new TextBlock
                {
                    Text = "Thinking",
                    FontSize = 11,
                    Foreground = MutedBrush,
                    VerticalAlignment = VerticalAlignment.Center
                }
            }
        };
    }

    private Expander BuildThinkingExpander(string text, bool expanded)
    {
        var body = new TextBlock
        {
            Text = text,
            FontSize = 11,
            Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap
        };
        var scroll = new ScrollViewer
        {
            Content = body,
            MaxHeight = 260,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        return new Expander
        {
            Header = ThinkingHeader(),
            Content = scroll,
            IsExpanded = expanded,
            Background = AssistantBrush,
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 2, 10, 8),
            Margin = new Thickness(0, 0, 0, 6),
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            MaxWidth = 540
        };
    }

    private void FinishThinking()
    {
        if (_thinkingBubble == null) return;

        if (_currentThinking.Length > 0)
        {
            if (_thinkingText != null)
                _thinkingText.Text = _currentThinking.ToString();
            _thinkingBubble.IsExpanded = false;
        }
        else
        {
            _messageStack.Children.Remove(_thinkingBubble);
        }

        _thinkingBubble = null;
        _thinkingText = null;
        _thinkingScroll = null;
        _currentThinking.Clear();
    }

    private void AddUserMessage(string text)
    {
        _messageStack.Children.Add(Bubble(text, true));
        ScrollToEnd();
    }

    private SelectableTextBlock AddAssistantMessage(string text)
    {
        var block = new SelectableTextBlock
        {
            Text = text,
            Tag = text,
            TextWrapping = TextWrapping.Wrap,
            Foreground = TextBrush,
            FontSize = 13
        };
        if (!string.IsNullOrEmpty(text))
            ApplyMarkdown(block, text);
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(block);
        stack.Children.Add(SpeakButton(() => (block.Tag as string) ?? block.Text ?? ""));
        var bubble = new Border
        {
            Background = AssistantBrush,
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12, 9),
            MaxWidth = 540,
            HorizontalAlignment = HorizontalAlignment.Left,
            BoxShadow = SoftShadow,
            Child = stack
        };
        AnimateIn(bubble);
        _messageStack.Children.Add(bubble);
        ScrollToEnd();
        return block;
    }

    private Control Bubble(string text, bool isUser)
    {
        var block = new SelectableTextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            Foreground = TextBrush,
            FontSize = 13
        };
        var bubble = new Border
        {
            Background = isUser ? UserBrush : AssistantBrush,
            BorderBrush = isUser ? Brush("#cfdefc") : BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12, 9),
            MaxWidth = 540,
            BoxShadow = SoftShadow,
            Child = block
        };
        var wrap = new Grid { Margin = new Thickness(0) };
        wrap.Children.Add(bubble);
        bubble.HorizontalAlignment = isUser ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        AnimateIn(wrap);
        return wrap;
    }

    private void AddErrorMessage(string message)
    {
        var block = new SelectableTextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            Foreground = DangerBrush,
            FontSize = 12
        };
        var bubble = new Border
        {
            Background = Brush("#fdecec"),
            BorderBrush = Brush("#f3c4c4"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 9),
            MaxWidth = 540,
            HorizontalAlignment = HorizontalAlignment.Left,
            BoxShadow = SoftShadow,
            Child = block
        };
        AnimateIn(bubble);
        _messageStack.Children.Add(bubble);
        ScrollToEnd();
    }

    private void AddToolCard(string id, string name, string arguments)
    {
        var status = new TextBlock { Text = "running…", FontSize = 10, Foreground = WarnBrush, Margin = new Thickness(8, 0, 0, 0) };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        header.Children.Add(new TextBlock { Text = name, FontFamily = new FontFamily("monospace"), FontSize = 11, Foreground = TextBrush });
        header.Children.Add(status);

        var body = new StackPanel { Spacing = 4 };
        body.Children.Add(new TextBlock { Text = "Arguments", FontSize = 10, Foreground = MutedBrush });
        body.Children.Add(new SelectableTextBlock
        {
            Text = PrettyJson(arguments),
            FontFamily = new FontFamily("monospace"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = TextBrush
        });
        var result = new SelectableTextBlock
        {
            IsVisible = false,
            FontFamily = new FontFamily("monospace"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = TextBrush
        };
        body.Children.Add(result);

        var expander = new Expander
        {
            Header = header,
            Content = body,
            IsExpanded = _liveMode,
            Background = ToolBrush,
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(9, 7),
            HorizontalAlignment = HorizontalAlignment.Left,
            MaxWidth = 560
        };

        AnimateIn(expander);
        _messageStack.Children.Add(expander);
        _toolCards[id] = new ToolCard(name, expander, status, result);
        ScrollToEnd();
    }

    private void FinishToolCard(string id, bool ok, string content)
    {
        if (!_toolCards.TryGetValue(id, out var card)) return;
        card.Status.Text = ok ? "ok" : "error";
        card.Status.Foreground = ok ? OkBrush : DangerBrush;
        card.Result.Text = content;
        card.Result.IsVisible = true;
        card.Expander.IsExpanded = _liveMode || !ok;
        ScrollToEnd();

        // Keep a compact copy for the model's later turns. Without it the assistant can see
        // its own prose in the transcript but not the numbers a tool returned.
        var snippet = content.Length > 2000 ? content[..2000] + "…" : content;
        _turnToolContext.Append('[').Append(card.Name).Append(ok ? " ok" : " error").Append("] ")
            .Append(snippet).Append('\n');
        if (_turnToolContext.Length > 12_000)
            _turnToolContext.Remove(0, _turnToolContext.Length - 12_000);
    }

    private Button SpeakButton(Func<string> getText)
    {
        var button = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children =
                {
                    new MaterialIcon
                    {
                        Kind = MaterialIconKind.VolumeHigh,
                        Width = 12,
                        Height = 12,
                        Foreground = MutedBrush,
                        VerticalAlignment = VerticalAlignment.Center
                    },
                    new TextBlock { Text = "Speak", VerticalAlignment = VerticalAlignment.Center }
                }
            },
            FontSize = 10,
            Padding = new Thickness(8, 2),
            Background = PageBrush,
            BorderBrush = BorderBrush,
            Foreground = MutedBrush,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        button.Click += async (_, _) => await SpeakAsync(getText(), button);
        return button;
    }

    private async Task SpeakAsync(string text, Button button)
    {
        await SpeakTextAsync(text, button, waitForPlayback: false);
    }

    private async Task<byte[]?> SynthesizeSpeechAsync(string text, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUri, "api/voice/speak"))
        {
            Content = new StringContent(JsonSerializer.Serialize(new { text }), Encoding.UTF8, "application/json")
        };
        using var response = await Http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(await response.Content.ReadAsStringAsync(ct));

        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    private async Task<bool> SpeakTextAsync(string text, Button? button, bool waitForPlayback)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        if (button != null) button.IsEnabled = false;
        var pausedHandsFree = false;
        if (button != null && _handsFree && !_speaking && !_streaming && !_voiceProcessing)
        {
            _speaking = true;
            pausedHandsFree = true;
            _voiceController?.Pause();
            UpdateHandsFreeStatus();
        }

        try
        {
            var ct = _speakCancellation?.Token ?? CancellationToken.None;
            var audio = await SynthesizeSpeechAsync(text, ct);
            if (audio == null || audio.Length == 0) return false;
            if (waitForPlayback && (!_handsFree || ct.IsCancellationRequested)) return false;

            var path = Path.Combine(Path.GetTempPath(), "dwsim-assistant-" + Guid.NewGuid().ToString("N") + ".wav");
            await File.WriteAllBytesAsync(path, audio, ct);

            if (waitForPlayback || pausedHandsFree) await PlayAudioAndWaitAsync(path, ct);
            else PlayAudio(path);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            if (button != null)
                AddErrorMessage("Speech playback failed: " + ex.Message);
            else if (_handsFreeStatus != null)
                PaintPill(_handsFreeStatus, "Hands-free: speech unavailable", WarnBrush);
            return false;
        }
        finally
        {
            if (pausedHandsFree)
            {
                _speaking = false;
                if (_handsFree && _voiceController != null && !_streaming && !_voiceProcessing)
                {
                    try { await Task.Delay(240); } catch { }
                    if (_handsFree && _voiceController != null && !_streaming && !_voiceProcessing)
                    {
                        _voiceState = HandsFreeState.Listening;
                        _voiceController.Resume();
                        UpdateHandsFreeStatus();
                    }
                }
            }
            if (button != null) button.IsEnabled = true;
        }
    }

    private static ProcessStartInfo BuildAudioPlayerStartInfo(string path)
    {
        // Prefer native PipeWire pw-play on Linux for minimal latency and automatic sink routing.
        string command;
        string arguments;
        if (File.Exists("/usr/bin/pw-play"))
        {
            command = "pw-play";
            arguments = "\"" + path + "\"";
        }
        else if (File.Exists("/usr/bin/aplay"))
        {
            command = "aplay";
            arguments = "-q \"" + path + "\"";
        }
        else
        {
            command = "ffplay";
            arguments = "-nodisp -autoexit -loglevel quiet \"" + path + "\"";
        }

        return new ProcessStartInfo(command, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
    }

    private async Task PlayAudioAndWaitAsync(string path, CancellationToken ct = default)
    {
        Process? process = null;
        try
        {
            if (ct.IsCancellationRequested) return;
            process = Process.Start(BuildAudioPlayerStartInfo(path));
            if (process == null) return;

            _ = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            _speakProcess = process;
            using var reg = ct.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            });
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { if (process != null && !process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        }
        finally
        {
            _speakProcess = null;
            process?.Dispose();
            try { File.Delete(path); } catch { }
        }
    }

    private static void PlayAudio(string path)
    {
        try
        {
            var process = Process.Start(BuildAudioPlayerStartInfo(path));
            if (process != null)
            {
                _ = process.StandardOutput.ReadToEndAsync();
                _ = process.StandardError.ReadToEndAsync();
                process.EnableRaisingEvents = true;
                process.Exited += (_, _) =>
                {
                    try { File.Delete(path); } catch { }
                    try { process.Dispose(); } catch { }
                };
            }
        }
        catch
        {
            try { File.Delete(path); } catch { }
        }
    }

    // ── hands-free voice ─────────────────────────────────────────────────────────────────

    private void SetHandsFree(bool on)
    {
        if (on)
        {
            if (_handsFree) return;
            _handsFree = true;
            _handsFreePreferred = true;
            if (_micButton != null) _micButton.IsEnabled = false;

            if (_voiceController == null)
            {
                _voiceController = new HandsFreeVoiceController();
                _voiceController.UtteranceReady += OnVoiceUtterance;
                _voiceController.StateChanged += OnVoiceState;
            }

            try
            {
                _voiceController.Start();
            }
            catch (Exception ex)
            {
                _handsFree = false;
                _handsFreePreferred = false;
                if (_micButton != null) _micButton.IsEnabled = true;
                if (_handsFreeToggle != null) _handsFreeToggle.IsChecked = false;
                AddErrorMessage("Hands-free could not start: " + ex.Message);
                return;
            }

            _voiceState = HandsFreeState.Listening;
            if (_handsFreeStatus != null) _handsFreeStatus.IsVisible = true;
            _handsFreeTimer?.Start();
            UpdateHandsFreeStatus();

            // One microphone owner only: a new panel (for example the flowsheet panel that
            // replaces the start-page panel) takes over and silences the previous listener.
            var previous = _handsFreeOwner;
            _handsFreeOwner = this;
            if (previous != null && !ReferenceEquals(previous, this)) previous.DisableHandsFree();

            ScheduleHandsFreeSelfTest();
        }
        else
        {
            if (!_handsFree) return;
            _handsFree = false;
            _voiceState = HandsFreeState.Stopped;
            if (!_keepHandsFreePreference) _handsFreePreferred = false;
            if (ReferenceEquals(_handsFreeOwner, this)) _handsFreeOwner = null;
            _handsFreeTimer?.Stop();
            if (_handsFreeStatus != null) _handsFreeStatus.IsVisible = false;
            if (_micButton != null) _micButton.IsEnabled = true;
            StopSpeaking();

            var controller = _voiceController;
            _voiceController = null;
            if (controller != null)
            {
                controller.UtteranceReady -= OnVoiceUtterance;
                controller.StateChanged -= OnVoiceState;
                _ = controller.DisposeAsync().AsTask();
            }
        }
    }

    private void DisableHandsFree()
    {
        _keepHandsFreePreference = true;
        try
        {
            if (_handsFreeToggle?.IsChecked == true) _handsFreeToggle.IsChecked = false;
            else SetHandsFree(false);
        }
        finally
        {
            _keepHandsFreePreference = false;
        }
    }

    private void ScheduleHandsFreeSelfTest()
    {
        var path = HandsFreeSelfTest;
        if (_handsFreeSelfTestScheduled ||
            string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        _handsFreeSelfTestScheduled = true;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            if (!_handsFree) return;
            try
            {
                var wav = await File.ReadAllBytesAsync(path);
                await HandleVoiceUtteranceAsync(wav);
            }
            catch (Exception ex)
            {
                AddErrorMessage("Hands-free self-test: " + ex.Message);
            }
        };
        timer.Start();
    }

    private void UpdateHandsFreeStatus()
    {
        if (!_handsFree || _handsFreeStatus == null) return;

        // Single source of truth for half-duplex voice status: never let the 1-second timer or
        // background Pause() events overwrite active speaking, thinking, transcribing, or hearing.
        if (_speaking)
        {
            PaintPill(_handsFreeStatus, "Hands-free: speaking…", AccentBrush);
            return;
        }
        if (_streaming)
        {
            PaintPill(_handsFreeStatus, "Hands-free: thinking…", AccentBrush);
            return;
        }
        if (_voiceProcessing)
        {
            PaintPill(_handsFreeStatus, "Hands-free: transcribing…", WarnBrush);
            return;
        }
        if (DateTime.UtcNow < _handsFreeHoldUntil) return;

        switch (_voiceState)
        {
            case HandsFreeState.Hearing:
                PaintPill(_handsFreeStatus, "Hands-free: hearing you…", AccentBrush);
                break;
            case HandsFreeState.Error:
                PaintPill(_handsFreeStatus, "Hands-free: microphone error", DangerBrush);
                break;
            default:
                PaintPill(_handsFreeStatus, "Hands-free: listening", OkBrush);
                break;
        }
    }

    private void OnVoiceState(HandsFreeState state, string? message)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_handsFree || _handsFreeStatus == null) return;
            _voiceState = state;

            switch (state)
            {
                case HandsFreeState.Listening:
                case HandsFreeState.Paused:
                    UpdateHandsFreeStatus();
                    break;
                case HandsFreeState.Hearing:
                    // Never speak over the user while actively listening.
                    if (_speakProcess != null) StopSpeaking();
                    _handsFreeHoldUntil = DateTime.MinValue;
                    UpdateHandsFreeStatus();
                    break;
                case HandsFreeState.Error:
                    UpdateHandsFreeStatus();
                    AddErrorMessage("Hands-free microphone: " + message);
                    if (_handsFreeToggle != null) _handsFreeToggle.IsChecked = false;
                    break;
            }
        });
    }

    private void OnVoiceUtterance(byte[] wav)
    {
        Dispatcher.UIThread.Post(() => _ = HandleVoiceUtteranceAsync(wav));
    }

    private async Task HandleVoiceUtteranceAsync(byte[] wav)
    {
        if (!_handsFree || !ReferenceEquals(_handsFreeOwner, this) ||
            _voiceProcessing || _streaming || _speaking) return;

        _voiceProcessing = true;
        var handedOffToSend = false;
        try
        {
            if (HandsFreeDebug)
            {
                try
                {
                    var wavPath = Path.Combine(Path.GetTempPath(),
                        "dwsim-handsfree-" + DateTime.Now.ToString("HHmmssfff") + ".wav");
                    await File.WriteAllBytesAsync(wavPath, wav);
                    Console.WriteLine($"[hands-free] wav={wavPath}");
                }
                catch
                {
                    // Diagnostics only.
                }
            }

            // Mute mic immediately while transcribing, thinking, and speaking back.
            _voiceController?.Pause();
            UpdateHandsFreeStatus();

            var text = await TranscribeWavAsync(wav);
            if (string.IsNullOrWhiteSpace(text))
            {
                if (HandsFreeDebug) Console.WriteLine("[hands-free] empty transcript (ignored)");
                _voiceProcessing = false;
                _voiceState = HandsFreeState.Listening;
                _voiceController?.Resume();
                UpdateHandsFreeStatus();
                return;
            }

            var command = text.Trim();
            if (HandsFreeDebug)
                Console.WriteLine($"[hands-free] stt='{command}'");

            // Ignore tiny single-word background noise/fillers so accidental coughs or clicks do not
            // fire a prompt, while accepting natural 2+ word phrases and short commands directly.
            if (!LooksLikeCommand(command))
            {
                if (HandsFreeDebug) Console.WriteLine("[hands-free] ignored short noise utterance");
                _voiceProcessing = false;
                _voiceState = HandsFreeState.Listening;
                _voiceController?.Resume();
                UpdateHandsFreeStatus();
                return;
            }

            _handsFreeHoldUntil = DateTime.MinValue;
            if (HandsFreeSelfTestOnly)
            {
                Console.WriteLine($"[hands-free] selftest command='{command}' (not sent)");
                _voiceProcessing = false;
                _voiceState = HandsFreeState.Listening;
                _voiceController?.Resume();
                UpdateHandsFreeStatus();
                return;
            }

            _input.Text = command;
            if (HandsFreeDebug) Console.WriteLine($"[hands-free] send='{command}'");
            // Hand off ownership to SendAsync (mic remains paused until LLM + TTS finish).
            _voiceProcessing = false;
            handedOffToSend = true;
            await SendAsync();
        }
        catch (Exception ex)
        {
            AddErrorMessage("Voice input failed: " + ex.Message);
            _voiceProcessing = false;
            if (!handedOffToSend && _handsFree && !_streaming && !_speaking)
            {
                _voiceState = HandsFreeState.Listening;
                _voiceController?.Resume();
                UpdateHandsFreeStatus();
            }
        }
        finally
        {
            _voiceProcessing = false;
        }
    }

    private async Task<string> TranscribeWavAsync(byte[] wav)
    {
        using var form = new MultipartFormDataContent();
        var audio = new ByteArrayContent(wav);
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(audio, "file", "speech.wav");

        using var response = await Http.PostAsync(new Uri(_baseUri, "api/voice/transcribe"), form);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(body);

        using var document = JsonDocument.Parse(body);
        return document.RootElement.TryGetProperty("text", out var value)
            ? value.GetString() ?? ""
            : "";
    }

    private static bool LooksLikeCommand(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        var words = Regex.Matches(text, @"[\p{L}\p{N}]+").Count;
        if (words >= 2) return true;

        var bare = text.Trim().TrimEnd('.', '!', '?').ToLowerInvariant();
        return bare is "stop" or "pause" or "resume" or "solve" or "status" or "summary"
            or "help" or "reset" or "yes" or "no" or "cancel" or "continue";
    }

    private static string CleanForSpeech(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        var clean = Regex.Replace(text, @"```.*?```", " ", RegexOptions.Singleline);
        clean = Regex.Replace(clean, @"`([^`]*)`", "$1");
        clean = Regex.Replace(clean, @"\*\*|__|\*|_", "");
        clean = Regex.Replace(clean, @"#{1,6}\s*", "");
        clean = Regex.Replace(clean, @"!\[[^\]]*\]\([^)]*\)", " ");
        clean = Regex.Replace(clean, @"\[([^\]]*)\]\([^)]*\)", "$1");
        clean = Regex.Replace(clean, @"^\s*[-*•]\s*", "", RegexOptions.Multiline);
        clean = Regex.Replace(clean, @"\s+", " ").Trim();

        if (clean.Length > 900)
        {
            var cut = clean.LastIndexOfAny(new[] { '.', '!', '?' }, 899);
            clean = cut > 300 ? clean[..(cut + 1)] : clean[..900];
        }

        return clean;
    }

    private static List<string> SplitIntoSpeechChunks(string text)
    {
        var chunks = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return chunks;

        // Split on sentence boundaries so the first sentence starts playing immediately while the
        // next chunk synthesizes in parallel.
        var sentences = Regex.Split(text.Trim(), @"(?<=[.!?])\s+");
        var current = new StringBuilder();
        var maxLen = 160; // keep first chunk short for lowest time-to-first-audio

        foreach (var raw in sentences)
        {
            var s = raw.Trim();
            if (s.Length == 0) continue;

            if (current.Length > 0 && current.Length + 1 + s.Length > maxLen)
            {
                chunks.Add(current.ToString());
                current.Clear();
                maxLen = 240;
            }

            if (current.Length > 0) current.Append(' ');
            current.Append(s);
        }

        if (current.Length > 0) chunks.Add(current.ToString());
        return chunks;
    }

    private async Task SpeakForHandsFreeAsync(string text)
    {
        if (!_handsFree) return;
        var spoken = CleanForSpeech(text);
        if (spoken.Length == 0) return;

        var chunks = SplitIntoSpeechChunks(spoken);
        if (chunks.Count == 0) return;

        _speaking = true;
        _voiceController?.Pause();
        _speakCancellation?.Dispose();
        _speakCancellation = new CancellationTokenSource();
        var ct = _speakCancellation.Token;

        _sendButton.IsVisible = false;
        _stopButton.IsVisible = true;
        UpdateHandsFreeStatus();

        try
        {
            // Pipeline TTS synthesis and playback: while chunk i plays, chunk i+1 synthesizes
            // concurrently so replies begin fast and flow seamlessly without mid-reply pauses.
            Task<byte[]?>? nextSynth = SynthesizeSpeechAsync(chunks[0], ct);

            for (var i = 0; i < chunks.Count; i++)
            {
                if (!_handsFree || ct.IsCancellationRequested) break;

                var audio = await nextSynth!;
                nextSynth = (i + 1 < chunks.Count && !ct.IsCancellationRequested)
                    ? SynthesizeSpeechAsync(chunks[i + 1], ct)
                    : null;

                if (audio == null || audio.Length == 0) continue;
                if (!_handsFree || ct.IsCancellationRequested) break;

                var path = Path.Combine(Path.GetTempPath(), "dwsim-assistant-" + Guid.NewGuid().ToString("N") + ".wav");
                await File.WriteAllBytesAsync(path, audio, ct);
                await PlayAudioAndWaitAsync(path, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped by user or hands-free toggled off.
        }
        catch
        {
            if (_handsFreeStatus != null)
            {
                _handsFreeHoldUntil = DateTime.UtcNow.AddSeconds(3);
                PaintPill(_handsFreeStatus, "Hands-free: speech unavailable", WarnBrush);
            }
        }
        finally
        {
            _speaking = false;
            _speakCancellation?.Dispose();
            _speakCancellation = null;
            if (!_streaming)
            {
                _sendButton.IsVisible = true;
                _stopButton.IsVisible = false;
            }
        }
    }

    private void StopSpeaking()
    {
        try { _speakCancellation?.Cancel(); } catch { }
        try
        {
            if (_speakProcess != null && !_speakProcess.HasExited)
                _speakProcess.Kill(entireProcessTree: true);
        }
        catch
        {
            // Playback already finished.
        }
    }

    // ── microphone ────────────────────────────────────────────────────────────────────────

    private async Task ToggleMicAsync()
    {
        if (!string.IsNullOrEmpty(_recordingId))
        {
            var id = _recordingId;
            _recordingId = null;
            if (_micButton.Content is MaterialIcon busyIcon)
                busyIcon.Kind = MaterialIconKind.MoreHoriz;
            _micButton.IsEnabled = false;
            try
            {
                using var result = await PostJsonAsync("api/voice/record/stop", new { id });
                var text = result.RootElement.TryGetProperty("text", out var value) ? value.GetString() : null;
                if (!string.IsNullOrWhiteSpace(text))
                    _input.Text = (_input.Text ?? "") + (string.IsNullOrEmpty(_input.Text) ? "" : " ") + text;
                else
                    AddErrorMessage("No speech was detected — check the microphone and try again.");
            }
            catch (Exception ex)
            {
                AddErrorMessage("Transcription failed: " + ex.Message);
            }
            finally
            {
                _micButton.IsEnabled = true;
                if (_micButton.Content is MaterialIcon micIcon)
                {
                    micIcon.Kind = MaterialIconKind.Microphone;
                    micIcon.Foreground = TextBrush;
                }
                _micButton.Background = PanelBrush;
            }
            return;
        }

        try
        {
            using var result = await PostJsonAsync("api/voice/record/start", new { });
            var id = result.RootElement.TryGetProperty("id", out var value) ? value.GetString() : null;
            if (string.IsNullOrWhiteSpace(id))
                throw new InvalidOperationException("the recorder did not start");
            _recordingId = id;
            if (_micButton.Content is MaterialIcon recordIcon)
            {
                recordIcon.Kind = MaterialIconKind.Stop;
                recordIcon.Foreground = DangerBrush;
            }
            _micButton.Background = Brush("#FCE8E6");
        }
        catch (Exception ex)
        {
            AddErrorMessage("Microphone: " + ex.Message);
        }
    }

    // ── settings ──────────────────────────────────────────────────────────────────────────

    /// <summary>Opens the native Assistant Settings dialog owned by the active window.</summary>
    public void OpenSettings() => _ = OpenSettingsAsync();

    private async Task OpenSettingsAsync()
    {
        try
        {
            var fallbackOwner = TopLevel.GetTopLevel(this) as Window;
            await OpenSettingsDialogAsync(_baseUri, fallbackOwner, async _ =>
            {
                UpdateHandsFreeStatus();
                await RefreshStatusAsync();
                await RefreshVoiceAsync();
            }, AddErrorMessage);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[AIModelsHub] Failed to open: " + ex);
            AddErrorMessage("Could not open AI Models Hub: " + ex.Message);
        }
    }

    /// <summary>
    /// Opens the single native LOCAL-DWSIM Assistant Settings dialog directly against the local
    /// assistant server (used by the chat panel gear button, Edit -> Assistant Settings, and
    /// SolidCraft import wizards).
    /// </summary>
    public static async Task OpenSettingsDialogAsync(
        Uri assistantUri,
        Window? fallbackOwner = null,
        Func<string, Task>? onSaved = null,
        Action<string>? onError = null)
    {
        var baseUri = new Uri(assistantUri.GetLeftPart(UriPartial.Authority) + "/");
        JsonDocument configDoc;
        try { configDoc = await GetJsonStaticAsync(baseUri, "api/config"); }
        catch (Exception ex)
        {
            onError?.Invoke("Could not load settings: " + ex.Message);
            return;
        }

        var profiles = new List<JsonObject>();
        string? active;
        bool voiceEnabledVal;
        string sttUrlVal, ttsUrlVal, ttsVoiceVal, ttsSpeedVal, recordCommandVal;
        bool mcpEnabledVal, bridgeEnabledVal, useToolsVal;
        string mcpCommandVal, mcpDllVal, mcpWorkingDirVal, bridgeUrlVal, maxRoundsVal, systemPromptVal, configPathVal;
        bool handEnabledVal;
        string handUdpHostVal, handUdpPortVal, handApiUrlVal, handCamIdxVal, handScriptPathVal, handPythonPathVal;
        bool model3dEnabledVal, model3dHasKeyVal;
        string model3dApiUrlVal, model3dApiKeyEnvVal, model3dDirVal;

        using (configDoc)
        {
            var root = configDoc.RootElement;
            if (root.TryGetProperty("profiles", out var profileArray))
            {
                foreach (var profile in profileArray.EnumerateArray())
                {
                    var profileName = profile.GetProperty("name").GetString() ?? "";
                    profiles.Add(new JsonObject
                    {
                        ["name"] = profileName,
                        ["originalName"] = profileName,
                        ["protocol"] = profile.GetProperty("protocol").GetString(),
                        ["baseUrl"] = profile.GetProperty("baseUrl").GetString(),
                        ["model"] = profile.GetProperty("model").GetString(),
                        ["apiKey"] = "",
                        ["apiKeyEnv"] = profile.TryGetProperty("apiKeyEnv", out var env) ? env.GetString() : "",
                        ["maxTokens"] = profile.TryGetProperty("maxTokens", out var max) ? max.GetInt32() : 8192,
                        ["isLocal"] = profile.TryGetProperty("isLocal", out var local) && local.GetBoolean(),
                        ["hasKey"] = profile.TryGetProperty("hasKey", out var hasKey) && hasKey.GetBoolean()
                    });
                }
            }
            if (profiles.Count == 0)
            {
                onError?.Invoke("No provider profiles are configured.");
                return;
            }

            active = root.TryGetProperty("activeProfile", out var activeValue) ? activeValue.GetString() : null;

            var voice = root.GetProperty("voice");
            voiceEnabledVal = !voice.TryGetProperty("enabled", out var ve) || ve.GetBoolean();
            sttUrlVal = voice.TryGetProperty("sttUrl", out var stt) ? stt.GetString() ?? "" : "";
            ttsUrlVal = voice.TryGetProperty("ttsUrl", out var tts) ? tts.GetString() ?? "" : "";
            ttsVoiceVal = voice.TryGetProperty("ttsVoice", out var tv) ? tv.GetString() ?? "af_sarah" : "af_sarah";
            ttsSpeedVal = voice.TryGetProperty("ttsSpeed", out var ts) ? ts.GetDouble().ToString("0.##") : "1";
            recordCommandVal = voice.TryGetProperty("recordCommand", out var rc) && !string.IsNullOrWhiteSpace(rc.GetString())
                ? rc.GetString()!
                : "arecord";

            var mcp = root.GetProperty("mcp");
            mcpEnabledVal = !mcp.TryGetProperty("enabled", out var me) || me.GetBoolean();
            mcpCommandVal = mcp.TryGetProperty("command", out var mc) ? mc.GetString() ?? "" : "";
            mcpDllVal = mcp.TryGetProperty("serverDll", out var dll) ? dll.GetString() ?? "" : "";
            mcpWorkingDirVal = mcp.TryGetProperty("workingDirectory", out var mwd) ? mwd.GetString() ?? "" : "";

            var bridge = root.GetProperty("bridge");
            bridgeEnabledVal = !bridge.TryGetProperty("enabled", out var be) || be.GetBoolean();
            bridgeUrlVal = bridge.TryGetProperty("url", out var bu) ? bu.GetString() ?? "http://127.0.0.1:5002" : "http://127.0.0.1:5002";

            if (root.TryGetProperty("handControl", out var hc))
            {
                handEnabledVal = !hc.TryGetProperty("enabled", out var he) || he.GetBoolean();
                handUdpHostVal = hc.TryGetProperty("udpHost", out var huh) ? huh.GetString() ?? "127.0.0.1" : "127.0.0.1";
                handUdpPortVal = hc.TryGetProperty("udpPort", out var hup) ? hup.GetInt32().ToString() : "5836";
                handApiUrlVal = hc.TryGetProperty("apiUrl", out var hau) ? hau.GetString() ?? "http://127.0.0.1:5837" : "http://127.0.0.1:5837";
                handCamIdxVal = hc.TryGetProperty("cameraIndex", out var hci) ? hci.GetInt32().ToString() : "0";
                handScriptPathVal = hc.TryGetProperty("scriptPath", out var hsp) ? hsp.GetString() ?? "" : "";
                handPythonPathVal = hc.TryGetProperty("pythonPath", out var hpp) ? hpp.GetString() ?? "" : "";
            }
            else
            {
                handEnabledVal = true;
                handUdpHostVal = "127.0.0.1";
                handUdpPortVal = "5836";
                handApiUrlVal = "http://127.0.0.1:5837";
                handCamIdxVal = "0";
                handScriptPathVal = "";
                handPythonPathVal = "";
            }

            if (root.TryGetProperty("model3d", out var m3d))
            {
                model3dEnabledVal = !m3d.TryGetProperty("enabled", out var m3e) || m3e.GetBoolean();
                model3dApiUrlVal = m3d.TryGetProperty("apiUrl", out var m3u) ? m3u.GetString() ?? "http://127.0.0.1:8001/v1/3d/generate" : "http://127.0.0.1:8001/v1/3d/generate";
                model3dApiKeyEnvVal = m3d.TryGetProperty("apiKeyEnv", out var m3env) ? m3env.GetString() ?? "" : "";
                model3dDirVal = m3d.TryGetProperty("modelsDirectory", out var m3dir) ? m3dir.GetString() ?? "" : "";
                model3dHasKeyVal = m3d.TryGetProperty("hasKey", out var m3hk) && m3hk.GetBoolean();
            }
            else
            {
                model3dEnabledVal = true;
                model3dApiUrlVal = "http://127.0.0.1:8001/v1/3d/generate";
                model3dApiKeyEnvVal = "";
                model3dDirVal = "";
                model3dHasKeyVal = false;
            }

            useToolsVal = !root.TryGetProperty("useTools", out var ut) || ut.GetBoolean();
            maxRoundsVal = root.TryGetProperty("maxToolRounds", out var mr) ? mr.GetInt32().ToString() : "24";
            systemPromptVal = root.TryGetProperty("systemPrompt", out var sp) ? sp.GetString() ?? "" : "";
            configPathVal = root.TryGetProperty("configPath", out var cp) ? cp.GetString() ?? "" : "";
        }

        var index = Math.Max(0, profiles.FindIndex(p => Str(p, "name") == active));
        var indexBox = new ComboBox { MinWidth = 220, HorizontalAlignment = HorizontalAlignment.Stretch };
        var addProfileBtn = new Button
        {
            Content = "Add",
            Padding = new Thickness(10, 4),
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        var deleteProfileBtn = new Button
        {
            Content = "Delete",
            Padding = new Thickness(10, 4),
            MinHeight = 0,
            Foreground = DangerBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        var profilePickerRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 6 };
        profilePickerRow.Children.Add(indexBox);
        Grid.SetColumn(addProfileBtn, 1);
        profilePickerRow.Children.Add(addProfileBtn);
        Grid.SetColumn(deleteProfileBtn, 2);
        profilePickerRow.Children.Add(deleteProfileBtn);

        var protocol = new ComboBox { ItemsSource = new[] { "openai", "anthropic" } };
        var name = new TextBox();
        var baseUrl = new TextBox { Watermark = "http://127.0.0.1:8080/v1" };
        var model = new TextBox { Watermark = "model-name" };
        var apiKey = new TextBox { PasswordChar = '●' };
        var apiKeyEnv = new TextBox { Watermark = "ANTHROPIC_API_KEY" };
        var maxTokens = new TextBox();

        var updatingProfiles = false;

        void RefreshProfileList(int selectedIndex)
        {
            updatingProfiles = true;
            try
            {
                indexBox.ItemsSource = profiles
                    .Select(p => $"{Str(p, "name")} · {Str(p, "protocol")}")
                    .ToList();
                indexBox.SelectedIndex = Math.Clamp(selectedIndex, 0, profiles.Count - 1);
                deleteProfileBtn.IsEnabled = profiles.Count > 1;
            }
            finally
            {
                updatingProfiles = false;
            }
        }

        void SaveCurrentProfile()
        {
            if (index < 0 || index >= profiles.Count) return;
            profiles[index]["name"] = (name.Text ?? "").Trim();
            profiles[index]["protocol"] = protocol.SelectedItem as string ?? "openai";
            profiles[index]["baseUrl"] = (baseUrl.Text ?? "").Trim();
            profiles[index]["model"] = (model.Text ?? "").Trim();
            var key = (apiKey.Text ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(key))
            {
                profiles[index]["apiKey"] = key;
                profiles[index]["hasKey"] = true;
            }
            profiles[index]["apiKeyEnv"] = (apiKeyEnv.Text ?? "").Trim();
            profiles[index]["maxTokens"] = int.TryParse(maxTokens.Text, out var tokens) ? tokens : 8192;
        }

        void LoadProfile(int next)
        {
            if (next < 0 || next >= profiles.Count) return;
            index = next;
            var profile = profiles[index];
            protocol.SelectedItem = Str(profile, "protocol");
            name.Text = Str(profile, "name");
            baseUrl.Text = Str(profile, "baseUrl");
            model.Text = Str(profile, "model");
            apiKey.Text = "";
            apiKey.Watermark = Bool(profile, "hasKey") ? "stored — leave blank to keep" : "not set";
            apiKeyEnv.Text = Str(profile, "apiKeyEnv");
            maxTokens.Text = Int(profile, "maxTokens").ToString();
            RefreshProfileList(index);
        }

        LoadProfile(index);

        indexBox.SelectionChanged += (_, _) =>
        {
            if (updatingProfiles) return;
            var next = indexBox.SelectedIndex;
            if (next < 0 || next == index) return;
            SaveCurrentProfile();
            LoadProfile(next);
        };

        addProfileBtn.Click += (_, _) =>
        {
            SaveCurrentProfile();
            profiles.Add(new JsonObject
            {
                ["name"] = "New profile",
                ["originalName"] = "",
                ["protocol"] = "openai",
                ["baseUrl"] = "http://127.0.0.1:8000/v1",
                ["model"] = "",
                ["apiKey"] = "",
                ["apiKeyEnv"] = "",
                ["maxTokens"] = 8192,
                ["isLocal"] = true,
                ["hasKey"] = false
            });
            LoadProfile(profiles.Count - 1);
        };

        deleteProfileBtn.Click += (_, _) =>
        {
            if (profiles.Count <= 1) return;
            profiles.RemoveAt(index);
            LoadProfile(Math.Max(0, index - 1));
        };

        var voiceEnabled = new CheckBox
        {
            Content = "Enable speech input and output",
            IsChecked = voiceEnabledVal
        };
        var sttUrl = new TextBox { Text = sttUrlVal, Watermark = "http://127.0.0.1:8000/v1/audio/transcriptions" };
        var ttsUrl = new TextBox { Text = ttsUrlVal, Watermark = "http://127.0.0.1:8000/v1/audio/speech" };
        var ttsVoice = new ComboBox
        {
            MinWidth = 240,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Tag = ttsVoiceVal
        };
        var voiceHint = new TextBlock
        {
            FontSize = 10,
            Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap,
            Text = "Loading the voices supported by the local TTS server…"
        };
        var reloadVoices = new Button
        {
            Content = "Reload voices",
            Padding = new Thickness(8, 3),
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        var voiceRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        voiceRow.Children.Add(ttsVoice);
        Grid.SetColumn(reloadVoices, 1);
        reloadVoices.Margin = new Thickness(6, 0, 0, 0);
        voiceRow.Children.Add(reloadVoices);
        reloadVoices.Click += async (_, _) => await LoadVoicesStaticAsync(baseUri, ttsVoice, voiceHint);
        ToolTip.SetTip(ttsVoice, "Every voice the configured TTS server supports");

        var testVoiceBtn = new Button
        {
            Content = "Test voice server",
            Padding = new Thickness(10, 4),
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        var voiceTestResult = new TextBlock
        {
            FontSize = 11,
            Foreground = MutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        testVoiceBtn.Click += async (_, _) =>
        {
            voiceTestResult.Text = "checking…";
            voiceTestResult.Foreground = MutedBrush;
            try
            {
                using var health = await GetJsonStaticAsync(baseUri, "api/voice/health");
                var ok = health.RootElement.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
                voiceTestResult.Text = ok ? "voice server reachable" : "voice server not reachable";
                voiceTestResult.Foreground = ok ? OkBrush : DangerBrush;
            }
            catch (Exception ex)
            {
                voiceTestResult.Text = ex.Message;
                voiceTestResult.Foreground = DangerBrush;
            }
        };
        var voiceTestRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { testVoiceBtn, voiceTestResult }
        };

        var ttsSpeed = new TextBox { Text = ttsSpeedVal };
        var recordCmdBox = new TextBox
        {
            Text = recordCommandVal,
            Watermark = "arecord"
        };

        // ── LLM Test Button ──
        var testLlmBtn = new Button
        {
            Content = "Test LLM connection",
            Padding = new Thickness(10, 4),
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        var llmTestResult = new TextBlock
        {
            FontSize = 11,
            Foreground = MutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        testLlmBtn.Click += async (_, _) =>
        {
            llmTestResult.Text = "checking…";
            llmTestResult.Foreground = MutedBrush;
            try
            {
                var pName = Uri.EscapeDataString(Str(profiles[index], "name"));
                using var health = await GetJsonStaticAsync(baseUri, $"api/llm/health?profile={pName}");
                var ok = health.RootElement.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
                var detail = health.RootElement.TryGetProperty("detail", out var detEl) ? detEl.GetString() : "";
                llmTestResult.Text = string.IsNullOrWhiteSpace(detail) ? (ok ? "LLM reachable" : "LLM offline") : detail;
                llmTestResult.Foreground = ok ? OkBrush : DangerBrush;
            }
            catch (Exception ex)
            {
                llmTestResult.Text = ex.Message;
                llmTestResult.Foreground = DangerBrush;
            }
        };
        var llmTestRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { testLlmBtn, llmTestResult }
        };

        // ── Hand Control (ML Gestures) controls ──
        var handEnabled = new CheckBox
        {
            Content = "Enable ML hand-gesture control (MediaPipe / API)",
            IsChecked = handEnabledVal
        };
        var handUdpHost = new TextBox { Text = handUdpHostVal, Watermark = "127.0.0.1" };
        var handUdpPort = new TextBox { Text = handUdpPortVal, Watermark = "5836" };
        var handApiUrl = new TextBox { Text = handApiUrlVal, Watermark = "http://127.0.0.1:5837" };
        var handCamIdx = new TextBox { Text = handCamIdxVal, Watermark = "0" };
        var handPythonBox = new TextBox { Text = handPythonPathVal, Watermark = "blank = auto (~/.dwsim-hand-env/bin/python3)" };
        var handScriptBox = new TextBox { Text = handScriptPathVal, Watermark = "blank = auto (tools/DWSIM.HandControl/hand_gesture_server.py)" };
        var handRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,110,90"), ColumnSpacing = 8 };
        handRow.Children.Add(Field("UDP host", handUdpHost));
        var handPortField = Field("UDP port", handUdpPort);
        Grid.SetColumn(handPortField, 1);
        handRow.Children.Add(handPortField);
        var handCamField = Field("Camera #", handCamIdx);
        Grid.SetColumn(handCamField, 2);
        handRow.Children.Add(handCamField);

        var testHandBtn = new Button
        {
            Content = "Test Hand Bridge & Camera",
            Padding = new Thickness(10, 4),
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        var handTestResult = new TextBlock
        {
            FontSize = 11,
            Foreground = MutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        testHandBtn.Click += async (_, _) =>
        {
            handTestResult.Text = "checking…";
            handTestResult.Foreground = MutedBrush;
            try
            {
                using var health = await GetJsonStaticAsync(baseUri, "api/hand/health");
                await PostJsonStaticAsync(baseUri, "api/hand/test", new { });
                var ok = health.RootElement.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
                var detail = health.RootElement.TryGetProperty("detail", out var detEl) ? detEl.GetString() : "";
                handTestResult.Text = string.IsNullOrWhiteSpace(detail) ? (ok ? "Hand bridge ready" : "Not ready") : detail + " (ping sent)";
                handTestResult.Foreground = ok ? OkBrush : WarnBrush;
            }
            catch (Exception ex)
            {
                handTestResult.Text = ex.Message;
                handTestResult.Foreground = DangerBrush;
            }
        };
        var handTestRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { testHandBtn, handTestResult }
        };

        // ── 3D Model Creator (.glb) controls ──
        var model3dEnabled = new CheckBox
        {
            Content = "Enable 3D model creator API (.glb)",
            IsChecked = model3dEnabledVal
        };
        var model3dApiUrl = new TextBox { Text = model3dApiUrlVal, Watermark = "http://127.0.0.1:8001/v1/3d/generate" };
        var model3dApiKey = new TextBox
        {
            PasswordChar = '●',
            Watermark = model3dHasKeyVal ? "stored — leave blank to keep" : "optional bearer token"
        };
        var model3dApiKeyEnv = new TextBox { Text = model3dApiKeyEnvVal, Watermark = "MODEL3D_API_KEY" };
        var model3dDir = new TextBox { Text = model3dDirVal, Watermark = "blank = ~/.config/DWSIM/models3d" };
        var test3dBtn = new Button
        {
            Content = "Test 3D API",
            Padding = new Thickness(10, 4),
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        var model3dTestResult = new TextBlock
        {
            FontSize = 11,
            Foreground = MutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        test3dBtn.Click += async (_, _) =>
        {
            model3dTestResult.Text = "checking…";
            model3dTestResult.Foreground = MutedBrush;
            try
            {
                using var health = await GetJsonStaticAsync(baseUri, "api/3d/health");
                var ok = health.RootElement.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
                var detail = health.RootElement.TryGetProperty("detail", out var detEl) ? detEl.GetString() : "";
                model3dTestResult.Text = ok
                    ? "3D API reachable"
                    : (string.IsNullOrWhiteSpace(detail) ? "3D API not reachable" : detail);
                model3dTestResult.Foreground = ok ? OkBrush : DangerBrush;
            }
            catch (Exception ex)
            {
                model3dTestResult.Text = ex.Message;
                model3dTestResult.Foreground = DangerBrush;
            }
        };
        var model3dTestRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { test3dBtn, model3dTestResult }
        };

        // ── Tools & Prompt controls ──
        var mcpEnabled = new CheckBox
        {
            Content = "Enable the MCP tool server",
            IsChecked = mcpEnabledVal
        };
        var mcpDll = new TextBox { Text = mcpDllVal, Watermark = "blank = auto-discover DWSIM.MCPServer" };
        var bridgeUrl = new TextBox { Text = bridgeUrlVal };
        var useTools = new CheckBox
        {
            Content = "Let the model call tools",
            IsChecked = useToolsVal
        };
        var maxRounds = new TextBox { Text = maxRoundsVal };
        var systemPrompt = new TextBox
        {
            Text = systemPromptVal,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 130,
            MaxHeight = 240
        };
        var error = new TextBlock { Foreground = DangerBrush, FontSize = 11, TextWrapping = TextWrapping.Wrap };

        var save = new Button
        {
            Content = "Save All Settings",
            Background = AccentBrush,
            Foreground = Brushes.White,
            BorderBrush = AccentBrush,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(18, 8),
            FontWeight = FontWeight.SemiBold,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        var window = new Window
        {
            Title = "LOCAL-DWSIM — AI Models & Connections Hub",
            Width = 880,
            Height = 680,
            MinWidth = 760,
            MinHeight = 560,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = PageBrush,
            Icon = IconHelper.GetWindowIcon()
        };
        var cancelBtn = new Button
        {
            Content = "Close",
            Background = Brushes.White,
            Foreground = TextBrush,
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 8),
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        cancelBtn.Click += (_, _) => window.Close();

        save.Click += async (_, _) =>
        {
            try
            {
                SaveCurrentProfile();
                var selectedVoice = (ttsVoice.SelectedItem as string) ?? (ttsVoice.Tag as string) ?? "af_sarah";
                var savedRecordCmd = string.IsNullOrWhiteSpace(recordCmdBox.Text) ? "arecord" : recordCmdBox.Text.Trim();
                var payload = new
                {
                    activeProfile = Str(profiles[index], "name"),
                    profiles = profiles.Select(p => new
                    {
                        name = Str(p, "name"),
                        originalName = Str(p, "originalName"),
                        protocol = Str(p, "protocol"),
                        baseUrl = Str(p, "baseUrl"),
                        model = Str(p, "model"),
                        apiKey = Str(p, "apiKey"),
                        apiKeyEnv = Str(p, "apiKeyEnv"),
                        maxTokens = Int(p, "maxTokens"),
                        isLocal = Bool(p, "isLocal")
                    }).ToArray(),
                    voice = new
                    {
                        enabled = voiceEnabled.IsChecked == true,
                        sttUrl = sttUrl.Text,
                        ttsUrl = ttsUrl.Text,
                        ttsVoice = selectedVoice,
                        ttsSpeed = double.TryParse(ttsSpeed.Text, out var speed) ? speed : 1.0,
                        wakeWord = "",
                        recordCommand = savedRecordCmd
                    },
                    handControl = new
                    {
                        enabled = handEnabled.IsChecked == true,
                        udpHost = string.IsNullOrWhiteSpace(handUdpHost.Text) ? "127.0.0.1" : handUdpHost.Text.Trim(),
                        udpPort = int.TryParse(handUdpPort.Text, out var hPort) ? hPort : 5836,
                        apiUrl = (handApiUrl.Text ?? "").Trim(),
                        cameraIndex = int.TryParse(handCamIdx.Text, out var camIdx) ? camIdx : 0,
                        scriptPath = (handScriptBox.Text ?? "").Trim(),
                        pythonPath = (handPythonBox.Text ?? "").Trim()
                    },
                    model3d = new
                    {
                        enabled = model3dEnabled.IsChecked == true,
                        apiUrl = (model3dApiUrl.Text ?? "").Trim(),
                        apiKey = (model3dApiKey.Text ?? "").Trim(),
                        apiKeyEnv = (model3dApiKeyEnv.Text ?? "").Trim(),
                        modelsDirectory = (model3dDir.Text ?? "").Trim()
                    },
                    mcp = new
                    {
                        enabled = mcpEnabled.IsChecked == true,
                        command = mcpCommandVal,
                        serverDll = mcpDll.Text,
                        workingDirectory = mcpWorkingDirVal
                    },
                    bridge = new { enabled = bridgeEnabledVal, url = bridgeUrl.Text },
                    systemPrompt = systemPrompt.Text,
                    useTools = useTools.IsChecked == true,
                    maxToolRounds = int.TryParse(maxRounds.Text, out var rounds) ? rounds : 24
                };

                await PostJsonStaticAsync(baseUri, "api/config", payload);
                window.Close();
                if (onSaved != null) await onSaved("");
            }
            catch (Exception ex)
            {
                error.Text = ex.Message;
            }
        };

        // ── Build Silky Sidebar-Organized 6-Section Hub ──
        static ScrollViewer WrapPage(StackPanel content) => new()
        {
            Content = content,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        static Border ElevatedCard(string? title, params Control[] children)
        {
            var stack = new StackPanel { Spacing = 10 };
            if (!string.IsNullOrWhiteSpace(title))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = title,
                    FontSize = 12,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = TextBrush,
                    Margin = new Thickness(0, 0, 0, 2)
                });
            }
            foreach (var c in children) stack.Children.Add(c);
            return new Border
            {
                Background = Brushes.White,
                BorderBrush = BorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(16, 14),
                BoxShadow = SoftShadow,
                Child = stack
            };
        }

        static Control PageHeader(MaterialIconKind icon, string title, string subtitle)
        {
            var iconChip = new Border
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(10),
                Background = HoverBrush,
                BorderBrush = Brush("#BFDBFE"),
                BorderThickness = new Thickness(1),
                Child = new MaterialIcon { Kind = icon, Width = 20, Height = 20, Foreground = AccentBrush, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
            var text = new StackPanel
            {
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = TextBrush },
                    new TextBlock { Text = subtitle, FontSize = 11.5, Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap }
                }
            };
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12, Margin = new Thickness(0, 0, 0, 4) };
            g.Children.Add(iconChip);
            Grid.SetColumn(text, 1);
            g.Children.Add(text);
            return g;
        }

        static Border CmdHintBox(string title, string command) => new()
        {
            Background = Brush("#0F172A"),
            BorderBrush = Brush("#1E293B"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 10),
            Child = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = title, FontSize = 10.5, FontWeight = FontWeight.SemiBold, Foreground = Brush("#94A3B8") },
                    new SelectableTextBlock
                    {
                        Text = command,
                        FontFamily = new FontFamily("monospace"),
                        FontSize = 11,
                        Foreground = Brush("#E2E8F0"),
                        TextWrapping = TextWrapping.Wrap
                    }
                }
            }
        };

        var activeSection = 0;
        var navButtons = new List<(Button Btn, MaterialIcon Icon, TextBlock Label)>();
        var sidebarDots = new Dictionary<string, Ellipse>();
        var overviewCountPillText = new TextBlock { Text = "…", FontSize = 10.5, FontWeight = FontWeight.SemiBold, Foreground = Accent2Brush };
        var pageHost = new ContentControl();
        var pages = new List<Control>();

        void SelectSection(int sectionIndex)
        {
            if (sectionIndex < 0 || sectionIndex >= pages.Count) return;
            activeSection = sectionIndex;
            pageHost.Content = pages[sectionIndex];
            for (var i = 0; i < navButtons.Count; i++)
            {
                var (btn, ic, lbl) = navButtons[i];
                var selected = i == sectionIndex;
                btn.Background = selected ? Brushes.White : Brushes.Transparent;
                btn.BorderBrush = selected ? Brush("#CBD5E1") : Brushes.Transparent;
                btn.BorderThickness = new Thickness(1);
                ic.Foreground = selected ? AccentBrush : MutedBrush;
                lbl.Foreground = selected ? TextBrush : Brush("#475569");
                lbl.FontWeight = selected ? FontWeight.SemiBold : FontWeight.Normal;
            }
        }

        // Section 0: Overview (Live 5-Modality Connection Dashboard)
        var cardStatuses = new Dictionary<string, (Ellipse Dot, Border Pill, TextBlock Badge, TextBlock Detail)>();
        Border MakeOverviewCard(string key, MaterialIconKind icon, string title, string subtitle, int targetSection)
        {
            var dot = new Ellipse { Width = 8, Height = 8, Fill = MutedBrush, VerticalAlignment = VerticalAlignment.Center };
            var badge = new TextBlock { Text = "Checking…", FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = MutedBrush, VerticalAlignment = VerticalAlignment.Center };
            var statusPill = new Border
            {
                Background = PanelBrush,
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(9, 4),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { dot, badge } }
            };
            var detail = new TextBlock { Text = subtitle, FontSize = 11, Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap };
            cardStatuses[key] = (dot, statusPill, badge, detail);

            var cfgBtn = new Button
            {
                Content = "Configure",
                Background = Brush("#F8FAFC"),
                Foreground = TextBrush,
                BorderBrush = BorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(11, 5),
                MinHeight = 0,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            cfgBtn.Click += (_, _) => SelectSection(targetSection);

            var iconBox = new Border
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(10),
                Background = HoverBrush,
                Child = new MaterialIcon { Kind = icon, Width = 19, Height = 19, Foreground = AccentBrush, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 12 };
            grid.Children.Add(iconBox);

            var textCol = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            textCol.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = TextBrush });
            textCol.Children.Add(detail);
            Grid.SetColumn(textCol, 1);
            grid.Children.Add(textCol);

            Grid.SetColumn(statusPill, 2);
            grid.Children.Add(statusPill);

            Grid.SetColumn(cfgBtn, 3);
            grid.Children.Add(cfgBtn);

            return new Border
            {
                Background = Brushes.White,
                BorderBrush = BorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(14, 11),
                BoxShadow = SoftShadow,
                Child = grid
            };
        }

        var testAllBtn = new Button
        {
            Content = "Test All 5 Connections",
            Background = Brushes.White,
            Foreground = Accent2Brush,
            BorderBrush = Brushes.White,
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(14, 7),
            FontWeight = FontWeight.SemiBold,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        var overviewSummary = new TextBlock
        {
            Text = "Probing all 5 local & API model endpoints…",
            FontSize = 12,
            Foreground = Brush("#DBEAFE"),
            VerticalAlignment = VerticalAlignment.Center
        };

        async Task RefreshAllHealthAsync()
        {
            overviewSummary.Text = "Probing TTT/LLM, Parakeet STT, Kokoro TTS, Hand Control & 3D Creator…";
            overviewSummary.Foreground = Brush("#DBEAFE");
            foreach (var kv in cardStatuses.Values)
            {
                kv.Dot.Fill = MutedBrush;
                kv.Pill.Background = PanelBrush;
                kv.Badge.Text = "Checking…";
                kv.Badge.Foreground = MutedBrush;
            }
            try
            {
                using var doc = await GetJsonStaticAsync(baseUri, "api/models/health");
                var root = doc.RootElement;
                var onlineCount = 0;
                bool sttIsOk = false, ttsIsOk = false;
                foreach (var key in new[] { "ttt", "stt", "tts", "hand", "model3d" })
                {
                    if (!root.TryGetProperty(key, out var item)) continue;
                    var ok = item.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
                    if (ok) onlineCount++;
                    if (key == "stt") sttIsOk = ok;
                    if (key == "tts") ttsIsOk = ok;
                    var det = item.TryGetProperty("detail", out var detEl) ? detEl.GetString() : "";
                    var url = item.TryGetProperty("url", out var urlEl) ? urlEl.GetString() : "";
                    var (dot, pill, badge, detailBlock) = cardStatuses[key];
                    dot.Fill = ok ? OkBrush : DangerBrush;
                    pill.Background = ok ? Brush("#DCFCE7") : Brush("#FEE2E2");
                    badge.Text = ok ? "Connected" : "Offline";
                    badge.Foreground = ok ? Brush("#166534") : Brush("#991B1B");
                    detailBlock.Text = string.IsNullOrWhiteSpace(url) ? (det ?? "") : $"{url}  ·  {det}";
                    if (sidebarDots.TryGetValue(key, out var sDot))
                        sDot.Fill = ok ? OkBrush : DangerBrush;
                }
                if (sidebarDots.TryGetValue("voice", out var vDot))
                    vDot.Fill = (sttIsOk && ttsIsOk) ? OkBrush : ((sttIsOk || ttsIsOk) ? WarnBrush : DangerBrush);
                overviewCountPillText.Text = $"{onlineCount}/5";
                overviewSummary.Text = $"{onlineCount} of 5 model connections online and ready";
                overviewSummary.Foreground = onlineCount == 5 ? Brush("#BBF7D0") : (onlineCount > 0 ? Brush("#FDE68A") : Brush("#FECACA"));
            }
            catch (Exception ex)
            {
                overviewSummary.Text = "Health probe failed: " + ex.Message;
                overviewSummary.Foreground = Brush("#FECACA");
            }
        }

        testAllBtn.Click += async (_, _) => await RefreshAllHealthAsync();

        var heroGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        heroGrid.Children.Add(new StackPanel
        {
            Spacing = 3,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = "All 5 AI & ML Model Connections", FontSize = 15.5, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White },
                overviewSummary
            }
        });
        Grid.SetColumn(testAllBtn, 1);
        testAllBtn.VerticalAlignment = VerticalAlignment.Center;
        heroGrid.Children.Add(testAllBtn);

        var overviewHero = new Border
        {
            Background = AccentGradient(),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(18, 15),
            BoxShadow = SoftShadow,
            Child = heroGrid
        };

        var overviewPage = new StackPanel { Spacing = 10, Margin = new Thickness(20, 18) };
        overviewPage.Children.Add(overviewHero);
        overviewPage.Children.Add(MakeOverviewCard("ttt", MaterialIconKind.ChatProcessingOutline, "1. TTT / LLM  ·  Chat & Simulation Agent", Str(profiles[index], "baseUrl"), 1));
        overviewPage.Children.Add(MakeOverviewCard("stt", MaterialIconKind.MicrophoneOutline, "2. STT  ·  Parakeet / Whisper Speech-to-Text", sttUrlVal, 2));
        overviewPage.Children.Add(MakeOverviewCard("tts", MaterialIconKind.VolumeHigh, "3. TTS  ·  Kokoro / OpenAI Text-to-Speech", ttsUrlVal, 2));
        overviewPage.Children.Add(MakeOverviewCard("hand", MaterialIconKind.HandWaveOutline, "4. ML Hand Control  ·  MediaPipe Webcam / UDP", $"udp://{handUdpHostVal}:{handUdpPortVal}", 3));
        overviewPage.Children.Add(MakeOverviewCard("model3d", MaterialIconKind.CubeOutline, "5. 3D Model Creator  ·  CAD / Hunyuan3D / TRELLIS", model3dApiUrlVal, 4));

        // Section 1: TTT / LLM
        var llmPage = new StackPanel { Spacing = 12, Margin = new Thickness(20, 18) };
        llmPage.Children.Add(PageHeader(MaterialIconKind.ChatProcessingOutline, "TTT / LLM Provider Profiles", "Configure local (ik_llama.cpp, llama-swap, vLLM) or cloud OpenAI/Anthropic endpoints."));
        llmPage.Children.Add(ElevatedCard("Profile & Endpoint",
            Field("Active profile", profilePickerRow),
            Field("Protocol (openai / anthropic)", protocol),
            Field("Profile name", name),
            Field("Base URL", baseUrl),
            Field("Model ID", model)));
        llmPage.Children.Add(ElevatedCard("Authentication & Connection Test",
            Field("API key", apiKey),
            Field("Key environment variable", apiKeyEnv),
            Field("Max tokens", maxTokens),
            llmTestRow));

        // Section 2: Voice (STT & TTS)
        var voicePage = new StackPanel { Spacing = 12, Margin = new Thickness(20, 18) };
        voicePage.Children.Add(PageHeader(MaterialIconKind.MicrophoneOutline, "Speech-to-Text (STT) & Text-to-Speech (TTS)", "Connect local NVIDIA Parakeet TDT 0.6B v3 and Kokoro-82M or any OpenAI-compatible audio API."));
        voicePage.Children.Add(ElevatedCard("Audio API Endpoints",
            voiceEnabled,
            Field("STT endpoint URL (/v1/audio/transcriptions)", sttUrl),
            Field("TTS endpoint URL (/v1/audio/speech)", ttsUrl),
            voiceTestRow));
        voicePage.Children.Add(ElevatedCard("Voice Synthesis & Hands-Free Capture",
            Field("TTS Voice", voiceRow),
            voiceHint,
            Field("TTS Speed", ttsSpeed),
            Field("Linux microphone capture command", recordCmdBox)));
        voicePage.Children.Add(CmdHintBox("Local Parakeet STT + Kokoro TTS server command",
            "CUDA_VISIBLE_DEVICES=2 ~/voice_env/bin/python3 ~/voice_server_gpu3.py"));

        // Section 3: ML Hand Control
        var handPage = new StackPanel { Spacing = 12, Margin = new Thickness(20, 18) };
        handPage.Children.Add(PageHeader(MaterialIconKind.HandWaveOutline, "ML Hand-Gesture Control", "Control the 3D Flow Explorer hands-free via MediaPipe webcam tracking or external gesture HTTP/UDP API."));
        handPage.Children.Add(ElevatedCard("Bridge & Camera Target",
            handEnabled,
            handRow,
            handTestRow));
        handPage.Children.Add(ElevatedCard("MediaPipe Runtime & External Gesture API",
            Field("External hand HTTP API URL (optional)", handApiUrl),
            Field("Python executable (blank = auto ~/.dwsim-hand-env)", handPythonBox),
            Field("Hand script path (blank = auto hand_gesture_server.py)", handScriptBox)));
        handPage.Children.Add(CmdHintBox("Manual MediaPipe sidecar / HTTP gesture forwarder",
            "~/.dwsim-hand-env/bin/python3 tools/DWSIM.HandControl/hand_gesture_server.py --camera 0 --port 5836 --preview\n" +
            "Remote HTTP API forwarder: POST http://localhost:5834/api/hand/gesture"));

        // Section 4: 3D Model Creator
        var model3dPage = new StackPanel { Spacing = 12, Margin = new Thickness(20, 18) };
        model3dPage.Children.Add(PageHeader(MaterialIconKind.CubeOutline, "3D Equipment Model Creator (.glb)", "Generate or swap custom industrial .glb assets for the 3D Flow Explorer via local CAD or generative 3D servers."));
        model3dPage.Children.Add(ElevatedCard("3D Generator API & Credentials",
            model3dEnabled,
            Field("3D Generator API URL (POST .glb / glb_base64)", model3dApiUrl),
            Field("API key (optional bearer token)", model3dApiKey),
            Field("Key environment variable", model3dApiKeyEnv)));
        model3dPage.Children.Add(ElevatedCard("Custom Asset Storage & Health",
            Field("Custom .glb models directory", model3dDir),
            model3dTestRow));
        model3dPage.Children.Add(CmdHintBox("Local 3D Model Creator server (CAD / Hunyuan3D-2 / TRELLIS)",
            "python3 tools/DWSIM.Model3DServer/model3d_server.py --backend cad --port 8001\n" +
            "python3 tools/DWSIM.Model3DServer/model3d_server.py --backend hunyuan3d --port 8001"));

        // Section 5: Tools, MCP & Prompt
        var toolsPage = new StackPanel { Spacing = 12, Margin = new Thickness(20, 18) };
        toolsPage.Children.Add(PageHeader(MaterialIconKind.WrenchOutline, "Tools, MCP & System Prompt", "Manage flowsheet MCP tool execution, live bridge port, and the simulation engineer system prompt."));
        toolsPage.Children.Add(ElevatedCard("Tool Execution & Live Flowsheet Bridge",
            useTools,
            mcpEnabled,
            Field("MCP server dll (blank = auto-discover)", mcpDll),
            Field("Max tool rounds", maxRounds),
            Field("Live bridge URL", bridgeUrl)));
        toolsPage.Children.Add(ElevatedCard("Assistant System Prompt", systemPrompt));

        pages.Add(WrapPage(overviewPage));
        pages.Add(WrapPage(llmPage));
        pages.Add(WrapPage(voicePage));
        pages.Add(WrapPage(handPage));
        pages.Add(WrapPage(model3dPage));
        pages.Add(WrapPage(toolsPage));

        // ── Build Silky Left Navigation Sidebar ──
        var sidebarStack = new StackPanel { Spacing = 4, Margin = new Thickness(12, 16) };
        sidebarStack.Children.Add(new StackPanel
        {
            Spacing = 2,
            Margin = new Thickness(6, 0, 6, 12),
            Children =
            {
                new TextBlock { Text = "AI Models Hub", FontSize = 15, FontWeight = FontWeight.Bold, Foreground = TextBrush },
                new TextBlock { Text = "Connections & Settings", FontSize = 11, Foreground = MutedBrush }
            }
        });

        Button AddNavItem(int idx, MaterialIconKind icon, string label, string? dotKey = null, Control? trailing = null)
        {
            var ic = new MaterialIcon { Kind = icon, Width = 17, Height = 17, Foreground = MutedBrush, VerticalAlignment = VerticalAlignment.Center };
            var lbl = new TextBlock { Text = label, FontSize = 12.5, Foreground = Brush("#475569"), VerticalAlignment = VerticalAlignment.Center };
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 9 };
            g.Children.Add(ic);
            Grid.SetColumn(lbl, 1);
            g.Children.Add(lbl);
            if (dotKey != null)
            {
                var dot = new Ellipse { Width = 7, Height = 7, Fill = MutedBrush, VerticalAlignment = VerticalAlignment.Center };
                sidebarDots[dotKey] = dot;
                Grid.SetColumn(dot, 2);
                g.Children.Add(dot);
            }
            else if (trailing != null)
            {
                Grid.SetColumn(trailing, 2);
                g.Children.Add(trailing);
            }

            var btn = new Button
            {
                Content = g,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(10, 8),
                MinHeight = 0,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            btn.Click += (_, _) => SelectSection(idx);
            navButtons.Add((btn, ic, lbl));
            sidebarStack.Children.Add(btn);
            return btn;
        }

        static TextBlock SidebarGroup(string text) => new()
        {
            Text = text,
            FontSize = 10,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush("#94A3B8"),
            LetterSpacing = 0.8,
            Margin = new Thickness(10, 12, 6, 3)
        };

        var overviewCountPill = new Border
        {
            Background = HoverBrush,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(7, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = overviewCountPillText
        };
        AddNavItem(0, MaterialIconKind.ViewDashboardOutline, "Overview", trailing: overviewCountPill);
        sidebarStack.Children.Add(SidebarGroup("MODEL CONNECTIONS"));
        AddNavItem(1, MaterialIconKind.ChatProcessingOutline, "TTT / LLM", dotKey: "ttt");
        AddNavItem(2, MaterialIconKind.MicrophoneOutline, "Speech (STT & TTS)", dotKey: "voice");
        AddNavItem(3, MaterialIconKind.HandWaveOutline, "ML Hand Control", dotKey: "hand");
        AddNavItem(4, MaterialIconKind.CubeOutline, "3D Model Creator", dotKey: "model3d");
        sidebarStack.Children.Add(SidebarGroup("ASSISTANT ENGINE"));
        AddNavItem(5, MaterialIconKind.WrenchOutline, "Tools, MCP & Prompt");

        var sidebarBorder = new Border
        {
            Width = 224,
            Background = PanelBrush,
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = sidebarStack
        };

        var mainSplit = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        mainSplit.Children.Add(sidebarBorder);
        Grid.SetColumn(pageHost, 1);
        mainSplit.Children.Add(pageHost);

        SelectSection(0);

        var footerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 10 };
        var footerLeft = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var configPathBlock = new TextBlock
        {
            Text = configPathVal,
            FontSize = 10.5,
            Foreground = MutedBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        ToolTip.SetTip(configPathBlock, configPathVal);
        footerLeft.Children.Add(configPathBlock);
        footerLeft.Children.Add(error);
        footerGrid.Children.Add(footerLeft);
        Grid.SetColumn(cancelBtn, 1);
        footerGrid.Children.Add(cancelBtn);
        Grid.SetColumn(save, 2);
        footerGrid.Children.Add(save);

        var footer = new Border
        {
            Background = Brushes.White,
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(18, 12),
            Child = footerGrid
        };

        var layout = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        layout.Children.Add(mainSplit);
        Grid.SetRow(footer, 1);
        layout.Children.Add(footer);

        window.Content = layout;
        _ = LoadVoicesStaticAsync(baseUri, ttsVoice, voiceHint);
        _ = RefreshAllHealthAsync();

        var owner = FindActiveWindow() ?? fallbackOwner;
        if (owner != null) await window.ShowDialog(owner);
        else window.Show();
    }

    private static Window? FindActiveWindow()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            return desktop.Windows.FirstOrDefault(w => w.IsActive) ?? desktop.MainWindow;
        return null;
    }

    private static void StyleModeToggle(ToggleButton toggle, bool active)
    {
        toggle.Background = active ? HoverBrush : PageBrush;
        toggle.BorderBrush = active ? AccentBrush : BorderBrush;
        toggle.Foreground = active ? Accent2Brush : TextBrush;
    }

    private static readonly Regex InlineMarkdownRegex = new(
        @"`([^`\n]+)`|\*\*([^*\n]+)\*\*|(?<!\*)\*([^*\n]+)\*(?!\*)",
        RegexOptions.Compiled);

    private static void ApplyMarkdown(SelectableTextBlock block, string markdown)
    {
        block.Tag = markdown;
        var inlines = block.Inlines;
        if (inlines == null)
        {
            block.Text = markdown;
            return;
        }

        block.Text = null;
        inlines.Clear();

        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var inFence = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }

            if (i > 0 && inlines.Count > 0)
                inlines.Add(new LineBreak());

            if (inFence)
            {
                inlines.Add(new Run(line)
                {
                    FontFamily = new FontFamily("monospace"),
                    FontSize = 12,
                    Foreground = Accent2Brush
                });
                continue;
            }

            var headingLevel = 0;
            if (line.StartsWith("### ", StringComparison.Ordinal)) { headingLevel = 3; line = line[4..]; }
            else if (line.StartsWith("## ", StringComparison.Ordinal)) { headingLevel = 2; line = line[3..]; }
            else if (line.StartsWith("# ", StringComparison.Ordinal)) { headingLevel = 1; line = line[2..]; }

            if (headingLevel > 0)
            {
                inlines.Add(new Run(line)
                {
                    FontWeight = FontWeight.SemiBold,
                    FontSize = headingLevel == 1 ? 15 : headingLevel == 2 ? 14 : 13.5
                });
                continue;
            }

            var pos = 0;
            foreach (Match m in InlineMarkdownRegex.Matches(line))
            {
                if (m.Index > pos)
                    inlines.Add(new Run(line[pos..m.Index]));

                if (m.Groups[1].Success)
                {
                    inlines.Add(new Run(m.Groups[1].Value)
                    {
                        FontFamily = new FontFamily("monospace"),
                        FontSize = 12,
                        Foreground = Accent2Brush
                    });
                }
                else if (m.Groups[2].Success)
                {
                    inlines.Add(new Run(m.Groups[2].Value) { FontWeight = FontWeight.SemiBold });
                }
                else if (m.Groups[3].Success)
                {
                    inlines.Add(new Run(m.Groups[3].Value) { FontStyle = FontStyle.Italic });
                }

                pos = m.Index + m.Length;
            }

            if (pos < line.Length)
                inlines.Add(new Run(line[pos..]));
        }
    }

    private static Control Section(string text)
    {
        return new TextBlock
        {
            Text = text,
            FontWeight = FontWeight.SemiBold,
            Foreground = AccentBrush,
            FontSize = 12,
            Margin = new Thickness(0, 8, 0, 2)
        };
    }

    private static Control Field(string label, Control control)
    {
        var stack = new StackPanel { Spacing = 2 };
        stack.Children.Add(new TextBlock { Text = label, FontSize = 11, Foreground = MutedBrush });
        stack.Children.Add(control);
        return stack;
    }

    // ── helpers ───────────────────────────────────────────────────────────────────────────

    private static SolidColorBrush Brush(string hex) => new(Color.Parse(hex));

    private static Bitmap? _brandIcon;

    /// <summary>The LD mark used at the assistant header and welcome badge.</summary>
    private static Control BrandMark(double size)
    {
        try
        {
            _brandIcon ??= new Bitmap(global::Avalonia.Platform.AssetLoader.Open(
                new Uri("avares://DWSIM.UI.Desktop.Avalonia/Assets/local-dwsim.png")));
            return new Image
            {
                Source = _brandIcon,
                Width = size,
                Height = size,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        catch
        {
            return new MaterialIcon
            {
                Kind = MaterialIconKind.AutoAwesome,
                Width = size * 0.72,
                Height = size * 0.72,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
    }

    private static LinearGradientBrush AccentGradient()
    {
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new GradientStop(Color.Parse("#1E293B"), 0),
                new GradientStop(Color.Parse("#1E3A8A"), 0.55),
                new GradientStop(Color.Parse("#2563EB"), 1)
            }
        };
    }

    private static void AnimateIn(Control control)
    {
        control.Opacity = 0;
        control.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(190)
            }
        };
        Dispatcher.UIThread.Post(() => control.Opacity = 1, DispatcherPriority.Background);
    }

    private static void AddHover(Button button, IBrush normal, IBrush hover)
    {
        button.Transitions = new Transitions
        {
            new BrushTransition
            {
                Property = Button.BackgroundProperty,
                Duration = TimeSpan.FromMilliseconds(150)
            }
        };
        button.PointerEntered += (_, _) => button.Background = hover;
        button.PointerExited += (_, _) => button.Background = normal;
    }

    private static Button StyledChip(string text, MaterialIconKind kind)
    {
        var button = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new MaterialIcon
                    {
                        Kind = kind,
                        Width = 14,
                        Height = 14,
                        Foreground = AccentBrush,
                        VerticalAlignment = VerticalAlignment.Center
                    },
                    new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center }
                }
            },
            FontSize = 11,
            Padding = new Thickness(10, 5),
            Background = PageBrush,
            BorderBrush = Brush("#C7D7F5"),
            Foreground = AccentBrush,
            Margin = new Thickness(0, 0, 6, 6)
        };
        AddHover(button, PageBrush, HoverBrush);
        return button;
    }

    private static Button HeaderIconButton(MaterialIconKind kind, string tip, Action action)
    {
        var icon = new MaterialIcon
        {
            Kind = kind,
            Width = 18,
            Height = 18,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var button = new Button
        {
            Content = icon,
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderBrush = Brush("#55FFFFFF")
        };
        AddHover(button, Brush("#22FFFFFF"), Brush("#3AFFFFFF"));
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => action();
        return button;
    }

    private static string Str(JsonObject profile, string key) =>
        profile[key]?.GetValue<string>() ?? "";

    private static int Int(JsonObject profile, string key) =>
        profile[key]?.GetValue<int>() ?? 8192;

    private static bool Bool(JsonObject profile, string key) =>
        profile[key]?.GetValue<bool>() ?? false;

    private static Button SmallButton(string text, EventHandler<RoutedEventArgs> handler, bool onAccent = false)
    {
        var normal = onAccent ? Brush("#33ffffff") : PanelBrush;
        var hover = onAccent ? Brush("#4dffffff") : HoverBrush;
        var button = new Button
        {
            Content = text,
            FontSize = 11,
            Padding = new Thickness(9, 4),
            Background = normal,
            BorderBrush = onAccent ? Brush("#55ffffff") : BorderBrush,
            Foreground = onAccent ? Brushes.White : TextBrush
        };
        AddHover(button, normal, hover);
        button.Click += handler;
        return button;
    }

    private static Button IconButton(MaterialIconKind kind, string tip, Func<Task> handler)
    {
        var icon = new MaterialIcon
        {
            Kind = kind,
            Width = 20,
            Height = 20,
            Foreground = TextBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var button = new Button
        {
            Content = icon,
            Width = 44,
            Height = 44,
            Padding = new Thickness(0),
            Background = PanelBrush,
            BorderBrush = BorderBrush
        };
        AddHover(button, PanelBrush, HoverBrush);
        ToolTip.SetTip(button, tip);
        button.Click += async (_, _) => await handler();
        return button;
    }

    private static TextBlock StatusPill(string text)
    {
        return new TextBlock
        {
            Text = text,
            FontSize = 10,
            Foreground = MutedBrush,
            Margin = new Thickness(0, 0, 4, 0)
        };
    }

    private static void PaintPill(TextBlock pill, string text, IBrush brush)
    {
        pill.Text = "● " + text;
        pill.Foreground = brush;
    }

    private void ScrollToEnd()
    {
        Dispatcher.UIThread.Post(() => _scroll.ScrollToEnd(), DispatcherPriority.Background);
    }

    private static async Task LoadVoicesStaticAsync(Uri baseUri, ComboBox box, TextBlock hint)
    {
        var preferred = box.SelectedItem as string ?? box.Tag as string ?? "";
        hint.Text = "Loading the voices supported by the local TTS server…";
        try
        {
            using var document = await GetJsonStaticAsync(baseUri, "api/voice/voices");
            var root = document.RootElement;
            var live = root.TryGetProperty("live", out var liveValue) && liveValue.GetBoolean();
            var source = root.TryGetProperty("source", out var sourceValue) ? sourceValue.GetString() : null;

            var ids = new List<string>();
            if (root.TryGetProperty("voices", out var voices) && voices.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in voices.EnumerateArray())
                {
                    var id = item.ValueKind == JsonValueKind.String
                        ? item.GetString()
                        : item.TryGetProperty("id", out var idValue) ? idValue.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(id) && !ids.Contains(id)) ids.Add(id);
                }
            }

            if (!string.IsNullOrWhiteSpace(preferred) && !ids.Contains(preferred)) ids.Insert(0, preferred);

            box.ItemsSource = ids;
            box.SelectedItem = ids.Contains(preferred) ? preferred : ids.FirstOrDefault();
            hint.Text = ids.Count == 0
                ? "The TTS server returned no voices."
                : $"{ids.Count} voices · " +
                  (live ? source : "built-in Kokoro list — start the voice server, then Reload voices");
        }
        catch (Exception ex)
        {
            hint.Text = "Could not load voices: " + ex.Message;
        }
    }

    private Task<JsonDocument> GetJsonAsync(string path) => GetJsonStaticAsync(_baseUri, path);

    private Task<JsonDocument> PostJsonAsync(string path, object payload) => PostJsonStaticAsync(_baseUri, path, payload);

    private static async Task<JsonDocument> GetJsonStaticAsync(Uri baseUri, string path)
    {
        using var response = await Http.GetAsync(new Uri(baseUri, path));
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(body) ? response.ReasonPhrase : body);
        return JsonDocument.Parse(body);
    }

    private static async Task<JsonDocument> PostJsonStaticAsync(Uri baseUri, string path, object payload)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, path))
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        using var response = await Http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(body) ? response.ReasonPhrase : body);
        return JsonDocument.Parse(body);
    }

    private static string PrettyJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "{}";
        try
        {
            using var document = JsonDocument.Parse(json);
            return JsonSerializer.Serialize(document.RootElement, new JsonSerializerOptions { WriteIndented = true });
        }
        catch
        {
            return json;
        }
    }

    private sealed record ChatTurn(string Role, string Content, string ToolContext = "");
    private sealed record ToolCard(string Name, Expander Expander, TextBlock Status, SelectableTextBlock Result);
}
