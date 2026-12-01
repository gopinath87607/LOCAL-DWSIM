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
    private static readonly SolidColorBrush PageBrush = Brush("#FAFAFC");
    private static readonly SolidColorBrush PanelBrush = Brush("#F1F3F8");
    private static readonly SolidColorBrush BorderBrush = Brush("#DADCE5");
    private static readonly SolidColorBrush TextBrush = Brush("#1F1F1F");
    private static readonly SolidColorBrush MutedBrush = Brush("#5F6368");
    private static readonly SolidColorBrush UserBrush = Brush("#D3E3FD");
    private static readonly SolidColorBrush AssistantBrush = Brush("#FFFFFF");
    private static readonly SolidColorBrush AccentBrush = Brush("#1A73E8");
    private static readonly SolidColorBrush Accent2Brush = Brush("#0B57D0");
    private static readonly SolidColorBrush HoverBrush = Brush("#E8F0FE");
    private static readonly SolidColorBrush OkBrush = Brush("#1E8E3E");
    private static readonly SolidColorBrush WarnBrush = Brush("#B06000");
    private static readonly SolidColorBrush DangerBrush = Brush("#B3261E");
    private static readonly SolidColorBrush ToolBrush = Brush("#FEF7E0");
    private static readonly SolidColorBrush OnAccentBrush = Brush("#E8F0FE");
    private static readonly BoxShadows SoftShadow = new(new BoxShadow
    {
        OffsetX = 0,
        OffsetY = 2,
        Blur = 12,
        Color = Color.Parse("#16000000")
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
    private Process? _speakProcess;
    private DateTime _awakeUntil = DateTime.MinValue;
    private DateTime _handsFreeHoldUntil = DateTime.MinValue;
    private string _wakeWord = "hey dwsim";
    private Regex _wakeRegex = BuildWakeRegex("hey dwsim");
    private static readonly Regex GreetingWake =
        new(@"^\s*(?:hey|hi|okay|ok|hello)\b[\s,.:;!\-]*", RegexOptions.IgnoreCase | RegexOptions.Compiled);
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
        headerButtons.Children.Add(HeaderIconButton(MaterialIconKind.Settings, "Settings", () => _ = OpenSettingsAsync()));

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
            _liveToggle.Checked += (_, _) => SetLiveMode(true);
            _liveToggle.Unchecked += (_, _) => SetLiveMode(false);
            modeRow.Children.Add(_liveToggle);
        }

        if (!_startPage)
        {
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
            ToolTip.SetTip(_handsFreeToggle, "Hands-free: say the wake word, speak, and the reply is spoken back");
            _handsFreeToggle.Checked += (_, _) => SetHandsFree(true);
            _handsFreeToggle.Unchecked += (_, _) => SetHandsFree(false);
            modeRow.Children.Add(_handsFreeToggle);
        }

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

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _statusTimer.Tick += async (_, _) => await RefreshStatusAsync();
        _statusTimer.Start();

        _handsFreeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _handsFreeTimer.Tick += (_, _) => UpdateHandsFreeStatus();

        AttachedToVisualTree += (_, _) =>
        {
            SyncHistoryFromStore();
            if (_handsFreeToggle?.IsChecked == true && !_handsFree) SetHandsFree(true);
            _ = LoadWakeWordAsync();
            _ = InitializeAsync();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _turnCancellation?.Cancel();
            _statusTimer.Stop();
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

            _subtitle.Text = (mcp.StartsWith("ready") ? "Online" : "Starting…") +
                             (toolCount > 0 ? " · " + toolCount + " tools" : "");
            PaintPill(_mcpStatus, "MCP: " + mcp, mcp.StartsWith("ready") ? OkBrush : mcp.StartsWith("failed") ? DangerBrush : WarnBrush);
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
            if (_handsFreeStatus != null)
                PaintPill(_handsFreeStatus, "Hands-free: thinking…", AccentBrush);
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
                ["useTools"] = true,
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
                    _voiceController.Resume();
                    _awakeUntil = DateTime.UtcNow.AddSeconds(20);
                    UpdateHandsFreeStatus();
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
            TextWrapping = TextWrapping.Wrap,
            Foreground = TextBrush,
            FontSize = 13
        };
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(block);
        if (text.Length > 0) stack.Children.Add(SpeakButton(text));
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

    private Button SpeakButton(string text)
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
        button.Click += async (_, _) => await SpeakAsync(text, button);
        return button;
    }

    private async Task SpeakAsync(string text, Button button)
    {
        await SpeakTextAsync(text, button, waitForPlayback: false);
    }

    private async Task<bool> SpeakTextAsync(string text, Button? button, bool waitForPlayback)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        if (button != null) button.IsEnabled = false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUri, "api/voice/speak"))
            {
                Content = new StringContent(JsonSerializer.Serialize(new { text }), Encoding.UTF8, "application/json")
            };
            using var response = await Http.SendAsync(request);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(await response.Content.ReadAsStringAsync());

            var audio = await response.Content.ReadAsByteArrayAsync();
            if (waitForPlayback && !_handsFree) return false;

            var path = Path.Combine(Path.GetTempPath(), "dwsim-assistant-" + Guid.NewGuid().ToString("N") + ".wav");
            await File.WriteAllBytesAsync(path, audio);

            if (waitForPlayback) await PlayAudioAndWaitAsync(path);
            else PlayAudio(path);
            return true;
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
            if (button != null) button.IsEnabled = true;
        }
    }

    private async Task PlayAudioAndWaitAsync(string path)
    {
        Process? process = null;
        try
        {
            var command = File.Exists("/usr/bin/aplay") ? "aplay" : "ffplay";
            var arguments = command == "aplay"
                ? "\"" + path + "\""
                : "-nodisp -autoexit -loglevel quiet \"" + path + "\"";
            process = Process.Start(new ProcessStartInfo(command, arguments)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (process == null) return;

            _speakProcess = process;
            await process.WaitForExitAsync();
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
            var command = File.Exists("/usr/bin/aplay") ? "aplay" : "ffplay";
            var arguments = command == "aplay"
                ? "\"" + path + "\""
                : "-nodisp -autoexit -loglevel quiet \"" + path + "\"";
            var process = Process.Start(new ProcessStartInfo(command, arguments)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (process != null)
            {
                process.EnableRaisingEvents = true;
                process.Exited += (_, _) =>
                {
                    try { File.Delete(path); } catch { }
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
            _awakeUntil = DateTime.MinValue;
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

            if (_handsFreeStatus != null) _handsFreeStatus.IsVisible = true;
            _handsFreeTimer?.Start();
            UpdateHandsFreeStatus();
            _ = LoadWakeWordAsync();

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
            if (!_keepHandsFreePreference) _handsFreePreferred = false;
            if (ReferenceEquals(_handsFreeOwner, this)) _handsFreeOwner = null;
            _awakeUntil = DateTime.MinValue;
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
        if (DateTime.UtcNow < _handsFreeHoldUntil) return;

        var awake = DateTime.UtcNow < _awakeUntil;
        PaintPill(_handsFreeStatus,
            awake ? "Hands-free: listening" : "Wake: '" + _wakeWord + "'",
            awake ? OkBrush : WarnBrush);
    }

    private void OnVoiceState(HandsFreeState state, string? message)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_handsFree || _handsFreeStatus == null) return;

            switch (state)
            {
                case HandsFreeState.Listening:
                    UpdateHandsFreeStatus();
                    break;
                case HandsFreeState.Hearing:
                    PaintPill(_handsFreeStatus, "Hands-free: hearing you", AccentBrush);
                    break;
                case HandsFreeState.Paused:
                    PaintPill(_handsFreeStatus, "Hands-free: paused", WarnBrush);
                    break;
                case HandsFreeState.Error:
                    PaintPill(_handsFreeStatus, "Hands-free: microphone error", DangerBrush);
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

            _voiceController?.Pause();
            if (_handsFreeStatus != null)
                PaintPill(_handsFreeStatus, "Hands-free: transcribing…", WarnBrush);

            var text = await TranscribeWavAsync(wav);
            if (string.IsNullOrWhiteSpace(text))
            {
                if (HandsFreeDebug) Console.WriteLine("[hands-free] empty transcript (ignored)");
                _handsFreeHoldUntil = DateTime.UtcNow.AddSeconds(3);
                if (_handsFreeStatus != null)
                    PaintPill(_handsFreeStatus, "Heard nothing — try again", WarnBrush);
                _voiceController?.Resume();
                return;
            }

            var now = DateTime.UtcNow;
            var awake = now < _awakeUntil;
            var match = _wakeRegex.Match(text);
            var woke = match.Success;
            var stripAt = woke ? match.Index + match.Length : 0;

            if (!woke)
            {
                // STT often splits "Hey DWSIM" into a bare "Hey" (or hears "Hello"), with the
                // actual request in the next utterance. Treat the greeting as the wake word.
                var greeting = GreetingWake.Match(text);
                if (greeting.Success)
                {
                    woke = true;
                    stripAt = greeting.Length;
                }
            }

            if (HandsFreeDebug)
                Console.WriteLine($"[hands-free] stt='{text}' awake={awake} wake={woke} strip={stripAt}");

            if (!awake && !woke)
            {
                var heard = text.Length > 42 ? text[..42] + "…" : text;
                _handsFreeHoldUntil = DateTime.UtcNow.AddSeconds(4);
                if (_handsFreeStatus != null)
                    PaintPill(_handsFreeStatus, "Heard \"" + heard + "\" — say 'Hey'", WarnBrush);
                _voiceController?.Resume();
                return;
            }

            // In the follow-up window, ignore one-word acknowledgements/noise so "Yeah." or
            // "Hello" does not become a request. Real short commands are still accepted.
            if (awake && !woke && !LooksLikeCommand(text))
            {
                if (HandsFreeDebug) Console.WriteLine("[hands-free] ignored short follow-up");
                _handsFreeHoldUntil = DateTime.UtcNow.AddSeconds(2);
                if (_handsFreeStatus != null)
                    PaintPill(_handsFreeStatus, "Listening…", OkBrush);
                _voiceController?.Resume();
                return;
            }

            var command = woke
                ? text[stripAt..].Trim()
                : text.Trim();
            if (command.Length == 0)
            {
                // Heard only the wake word: stay awake for the next sentence.
                _awakeUntil = now.AddSeconds(20);
                _handsFreeHoldUntil = DateTime.MinValue;
                _voiceController?.Resume();
                UpdateHandsFreeStatus();
                return;
            }

            _awakeUntil = now.AddSeconds(20);
            _handsFreeHoldUntil = DateTime.MinValue;
            if (HandsFreeSelfTestOnly)
            {
                Console.WriteLine($"[hands-free] selftest command='{command}' (not sent)");
                _voiceController?.Resume();
                UpdateHandsFreeStatus();
                return;
            }

            _input.Text = command;
            if (HandsFreeDebug) Console.WriteLine($"[hands-free] send='{command}'");
            await SendAsync();
        }
        catch (Exception ex)
        {
            AddErrorMessage("Voice input failed: " + ex.Message);
            _voiceController?.Resume();
            UpdateHandsFreeStatus();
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

    private static Regex BuildWakeRegex(string wakeWord)
    {
        var words = (wakeWord ?? "")
            .ToLowerInvariant()
            .Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) words = new[] { "dwsim" };

        var escaped = words.Select(Regex.Escape).ToArray();
        var phrase = string.Join(@"[\s,.\-]*", escaped);
        var compact = string.Concat(escaped);
        var last = escaped[^1];
        var spaced = string.Join(@"[\s,.\-]*", words[^1].Select(c => Regex.Escape(c.ToString())));

        var alternatives = new List<string> { phrase, compact, spaced, @"\b" + last };
        if (string.Equals(words[^1], "dwsim", StringComparison.OrdinalIgnoreCase))
        {
            // Parakeet reliably hears the acronym as these names; accept them as the wake word
            // instead of making the user repeat it until it happens to spell DWSIM.
            alternatives.AddRange(new[]
            {
                "davison", "davidson", "davisson", "davis", "dawson",
                @"d[\s,.\-]*w[\s,.\-]*s[\s,.\-]*i[\s,.\-]*n"
            });
        }

        return new Regex(
            @"(?i)(?:(?:hey|hi|ok|okay|hello)[\s,.\-]*)?" +
            @"(?:" + string.Join("|", alternatives) + @")\b[\s,.:;!\-]*",
            RegexOptions.Compiled);
    }

    private static bool LooksLikeCommand(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        var words = Regex.Matches(text, @"[\p{L}\p{N}]+").Count;
        if (words >= 3) return true;

        var bare = text.Trim().TrimEnd('.', '!', '?').ToLowerInvariant();
        return bare is "stop" or "pause" or "resume" or "solve" or "yes" or "no" or "cancel" or "continue";
    }

    private async Task LoadWakeWordAsync()
    {
        try
        {
            using var document = await GetJsonAsync("api/config");
            if (!document.RootElement.TryGetProperty("voice", out var voice)) return;
            if (!voice.TryGetProperty("wakeWord", out var value)) return;

            var word = value.GetString();
            if (string.IsNullOrWhiteSpace(word)) return;
            word = word.Trim();
            if (string.Equals(word, _wakeWord, StringComparison.OrdinalIgnoreCase)) return;

            _wakeWord = word;
            _wakeRegex = BuildWakeRegex(word);
            UpdateHandsFreeStatus();
        }
        catch
        {
            // The default phrase remains until the config is reachable.
        }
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

    private async Task SpeakForHandsFreeAsync(string text)
    {
        if (!_handsFree) return;
        var spoken = CleanForSpeech(text);
        if (spoken.Length == 0) return;

        _speaking = true;
        _sendButton.IsVisible = false;
        _stopButton.IsVisible = true;
        if (_handsFreeStatus != null)
            PaintPill(_handsFreeStatus, "Hands-free: speaking…", OkBrush);

        try
        {
            await SpeakTextAsync(spoken, null, waitForPlayback: true);
        }
        finally
        {
            _speaking = false;
            if (!_streaming)
            {
                _sendButton.IsVisible = true;
                _stopButton.IsVisible = false;
            }
        }
    }

    private void StopSpeaking()
    {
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

    private async Task OpenSettingsAsync()
    {
        JsonDocument config;
        try { config = await GetJsonAsync("api/config"); }
        catch (Exception ex)
        {
            AddErrorMessage("Could not load settings: " + ex.Message);
            return;
        }

        var root = config.RootElement;
        var profiles = new List<JsonObject>();
        if (root.TryGetProperty("profiles", out var profileArray))
        {
            foreach (var profile in profileArray.EnumerateArray())
            {
                profiles.Add(new JsonObject
                {
                    ["name"] = profile.GetProperty("name").GetString(),
                    ["protocol"] = profile.GetProperty("protocol").GetString(),
                    ["baseUrl"] = profile.GetProperty("baseUrl").GetString(),
                    ["model"] = profile.GetProperty("model").GetString(),
                    ["apiKey"] = "",
                    ["apiKeyEnv"] = profile.TryGetProperty("apiKeyEnv", out var env) ? env.GetString() : "",
                    ["maxTokens"] = profile.TryGetProperty("maxTokens", out var max) ? max.GetInt32() : 8192,
                    ["isLocal"] = profile.TryGetProperty("isLocal", out var local) && local.GetBoolean()
                });
            }
        }
        if (profiles.Count == 0)
        {
            AddErrorMessage("No provider profiles are configured.");
            return;
        }

        var active = root.TryGetProperty("activeProfile", out var activeValue) ? activeValue.GetString() : null;
        var index = Math.Max(0, profiles.FindIndex(p => Str(p, "name") == active));
        var indexBox = new ComboBox { ItemsSource = profiles.Select(p => Str(p, "name")).ToList(), SelectedIndex = index, MinWidth = 220 };
        var protocol = new ComboBox { ItemsSource = new[] { "openai", "anthropic" }, SelectedItem = Str(profiles[index], "protocol") };
        var name = new TextBox { Text = Str(profiles[index], "name") };
        var baseUrl = new TextBox { Text = Str(profiles[index], "baseUrl") };
        var model = new TextBox { Text = Str(profiles[index], "model") };
        var apiKey = new TextBox { PasswordChar = '●', Watermark = "leave blank to keep the stored key" };
        var apiKeyEnv = new TextBox { Text = Str(profiles[index], "apiKeyEnv") };
        var maxTokens = new TextBox { Text = Int(profiles[index], "maxTokens").ToString() };

        void SaveCurrentProfile()
        {
            if (index < 0 || index >= profiles.Count) return;
            profiles[index]["name"] = name.Text ?? "";
            profiles[index]["protocol"] = protocol.SelectedItem as string ?? "openai";
            profiles[index]["baseUrl"] = baseUrl.Text ?? "";
            profiles[index]["model"] = model.Text ?? "";
            var key = apiKey.Text ?? "";
            if (!string.IsNullOrWhiteSpace(key)) profiles[index]["apiKey"] = key;
            profiles[index]["apiKeyEnv"] = apiKeyEnv.Text ?? "";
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
            apiKeyEnv.Text = Str(profile, "apiKeyEnv");
            maxTokens.Text = Int(profile, "maxTokens").ToString();
        }

        indexBox.SelectionChanged += (_, _) =>
        {
            var next = indexBox.SelectedIndex;
            if (next == index) return;
            SaveCurrentProfile();
            LoadProfile(next);
        };

        var voice = root.GetProperty("voice");
        var voiceEnabled = new CheckBox { IsChecked = !voice.TryGetProperty("enabled", out var ve) || ve.GetBoolean() };
        var sttUrl = new TextBox { Text = voice.TryGetProperty("sttUrl", out var stt) ? stt.GetString() : "" };
        var ttsUrl = new TextBox { Text = voice.TryGetProperty("ttsUrl", out var tts) ? tts.GetString() : "" };
        var ttsVoice = new ComboBox
        {
            MinWidth = 240,
            Tag = voice.TryGetProperty("ttsVoice", out var tv) ? tv.GetString() : "af_sarah"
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
        reloadVoices.Click += async (_, _) => await LoadVoicesAsync(ttsVoice, voiceHint);
        ToolTip.SetTip(ttsVoice, "Every voice the configured TTS server supports");
        var ttsSpeed = new TextBox { Text = voice.TryGetProperty("ttsSpeed", out var ts) ? ts.GetDouble().ToString("0.##") : "1" };
        var wakeWord = new TextBox
        {
            Text = voice.TryGetProperty("wakeWord", out var ww) ? ww.GetString() : "hey dwsim",
            Watermark = "hey dwsim"
        };

        var mcp = root.GetProperty("mcp");
        var mcpEnabled = new CheckBox { IsChecked = !mcp.TryGetProperty("enabled", out var me) || me.GetBoolean() };
        var mcpDll = new TextBox { Text = mcp.TryGetProperty("serverDll", out var dll) ? dll.GetString() : "" };
        var bridge = root.GetProperty("bridge");
        var bridgeUrl = new TextBox { Text = bridge.TryGetProperty("url", out var bu) ? bu.GetString() : "http://127.0.0.1:5002" };
        var useTools = new CheckBox { IsChecked = !root.TryGetProperty("useTools", out var ut) || ut.GetBoolean() };
        var maxRounds = new TextBox { Text = root.TryGetProperty("maxToolRounds", out var mr) ? mr.GetInt32().ToString() : "16" };
        var systemPrompt = new TextBox
        {
            Text = root.TryGetProperty("systemPrompt", out var sp) ? sp.GetString() : "",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 90,
            MaxHeight = 160
        };
        var error = new TextBlock { Foreground = DangerBrush, FontSize = 11, TextWrapping = TextWrapping.Wrap };

        var save = new Button
        {
            Content = "Save settings",
            Background = AccentBrush,
            Foreground = Brushes.White,
            BorderBrush = AccentBrush,
            Padding = new Thickness(14, 8)
        };
        var window = new Window
        {
            Title = "LOCAL-DWSIM Assistant Settings",
            Width = 600,
            Height = 720,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = PageBrush,
            Icon = IconHelper.GetWindowIcon()
        };

        save.Click += async (_, _) =>
        {
            try
            {
                SaveCurrentProfile();
                var selectedVoice = (ttsVoice.SelectedItem as string) ?? (ttsVoice.Tag as string) ?? "af_sarah";
                var payload = new
                {
                    activeProfile = Str(profiles[index], "name"),
                    profiles = profiles.Select(p => new
                    {
                        name = Str(p, "name"),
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
                        wakeWord = string.IsNullOrWhiteSpace(wakeWord.Text) ? "hey dwsim" : wakeWord.Text.Trim(),
                        recordCommand = "arecord"
                    },
                    mcp = new
                    {
                        enabled = mcpEnabled.IsChecked == true,
                        command = "",
                        serverDll = mcpDll.Text,
                        workingDirectory = ""
                    },
                    bridge = new { enabled = true, url = bridgeUrl.Text },
                    systemPrompt = systemPrompt.Text,
                    useTools = useTools.IsChecked == true,
                    maxToolRounds = int.TryParse(maxRounds.Text, out var rounds) ? rounds : 16
                };

                await PostJsonAsync("api/config", payload);
                _wakeWord = string.IsNullOrWhiteSpace(wakeWord.Text) ? "hey dwsim" : wakeWord.Text.Trim();
                _wakeRegex = BuildWakeRegex(_wakeWord);
                UpdateHandsFreeStatus();
                window.Close();
                await RefreshStatusAsync();
                await RefreshVoiceAsync();
            }
            catch (Exception ex)
            {
                error.Text = ex.Message;
            }
        };

        var body = new StackPanel { Spacing = 8, Margin = new Thickness(14) };
        body.Children.Add(Section("Model profile"));
        body.Children.Add(Field("Profile", indexBox));
        body.Children.Add(Field("Protocol", protocol));
        body.Children.Add(Field("Name", name));
        body.Children.Add(Field("Base URL", baseUrl));
        body.Children.Add(Field("Model", model));
        body.Children.Add(Field("API key", apiKey));
        body.Children.Add(Field("Key environment variable", apiKeyEnv));
        body.Children.Add(Field("Max tokens", maxTokens));
        body.Children.Add(Section("Voice"));
        body.Children.Add(voiceEnabled);
        body.Children.Add(Field("Speech-to-text URL", sttUrl));
        body.Children.Add(Field("Text-to-speech URL", ttsUrl));
        body.Children.Add(Field("Voice (all supported)", voiceRow));
        body.Children.Add(voiceHint);
        body.Children.Add(Field("Speed", ttsSpeed));
        body.Children.Add(Field("Wake word (hands-free)", wakeWord));
        body.Children.Add(Section("Tools"));
        body.Children.Add(useTools);
        body.Children.Add(mcpEnabled);
        body.Children.Add(Field("MCP server dll (blank = auto)", mcpDll));
        body.Children.Add(Field("Max tool rounds", maxRounds));
        body.Children.Add(Field("Live bridge URL", bridgeUrl));
        body.Children.Add(Field("System prompt", systemPrompt));
        body.Children.Add(error);
        body.Children.Add(save);

        window.Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _ = LoadVoicesAsync(ttsVoice, voiceHint);
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner != null) await window.ShowDialog(owner);
        else window.Show();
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
                new GradientStop(Color.Parse("#1A73E8"), 0),
                new GradientStop(Color.Parse("#0B57D0"), 1)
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

    private async Task LoadVoicesAsync(ComboBox box, TextBlock hint)
    {
        var preferred = box.SelectedItem as string ?? box.Tag as string ?? "";
        hint.Text = "Loading the voices supported by the local TTS server…";
        try
        {
            using var document = await GetJsonAsync("api/voice/voices");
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

    private async Task<JsonDocument> GetJsonAsync(string path)
    {
        using var response = await Http.GetAsync(new Uri(_baseUri, path));
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(body) ? response.ReasonPhrase : body);
        return JsonDocument.Parse(body);
    }

    private async Task<JsonDocument> PostJsonAsync(string path, object payload)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUri, path))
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
