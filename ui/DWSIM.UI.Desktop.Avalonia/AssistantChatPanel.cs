using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace DWSIM.UI.Desktop.Avalonia;

/// <summary>
/// Native side panel for the DWSIM Assistant. It talks to the local open assistant server
/// (tools/DWSIM.Assistant) over the same HTTP/SSE API the browser page used, so no WebView or
/// WebKitGTK is involved.
/// </summary>
public sealed class AssistantChatPanel : UserControl
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly SolidColorBrush PageBrush = Brush("#f7f9fd");
    private static readonly SolidColorBrush PanelBrush = Brush("#eef2f8");
    private static readonly SolidColorBrush BorderBrush = Brush("#e2e8f0");
    private static readonly SolidColorBrush TextBrush = Brush("#1e293b");
    private static readonly SolidColorBrush MutedBrush = Brush("#64748b");
    private static readonly SolidColorBrush UserBrush = Brush("#e3edff");
    private static readonly SolidColorBrush AssistantBrush = Brush("#ffffff");
    private static readonly SolidColorBrush AccentBrush = Brush("#3b6fe0");
    private static readonly SolidColorBrush Accent2Brush = Brush("#7a5cf0");
    private static readonly SolidColorBrush HoverBrush = Brush("#e6edf9");
    private static readonly SolidColorBrush OkBrush = Brush("#1f9d6b");
    private static readonly SolidColorBrush WarnBrush = Brush("#b7791f");
    private static readonly SolidColorBrush DangerBrush = Brush("#d9534f");
    private static readonly SolidColorBrush ToolBrush = Brush("#fffbeb");
    private static readonly SolidColorBrush OnAccentBrush = Brush("#e8eeff");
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

    private CancellationTokenSource _turnCancellation;
    private SelectableTextBlock _currentAssistantBlock;
    private string _assistantText = "";
    private bool _streaming;
    private string _recordingId;
    private string _lastAssistantText = "";
    private int _profileIndex;
    private Border _thinkingBubble;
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

        Background = PageBrush;
        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto,Auto")
        };

        // ── header ─────────────────────────────────────────────────────────────────────────
        var logo = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(17),
            Background = Brush("#33ffffff"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = "✦",
                FontSize = 18,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        var headerText = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        headerText.Children.Add(new TextBlock
        {
            Text = "DWSIM Assistant",
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White
        });
        _subtitle = new TextBlock
        {
            Text = "connecting…",
            FontSize = 10.5,
            Foreground = OnAccentBrush
        };
        headerText.Children.Add(_subtitle);
        var headerLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        headerLeft.Children.Add(logo);
        headerLeft.Children.Add(headerText);

        var headerButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        var newChatButton = SmallButton("+", (_, _) => NewChat(), true);
        ToolTip.SetTip(newChatButton, "New chat");
        headerButtons.Children.Add(newChatButton);
        var copyButton = SmallButton("Copy", (_, _) => CopyAllAsync(), true);
        ToolTip.SetTip(copyButton, "Copy the whole conversation");
        headerButtons.Children.Add(copyButton);
        var settingsButton = SmallButton("⚙", (_, _) => OpenSettingsAsync(), true);
        ToolTip.SetTip(settingsButton, "Settings");
        headerButtons.Children.Add(settingsButton);

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(headerLeft);
        Grid.SetColumn(headerButtons, 1);
        header.Children.Add(headerButtons);
        var headerBorder = new Border
        {
            Background = AccentGradient(),
            Padding = new Thickness(14, 12),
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
        profileRow.Children.Add(profileStack);
        var statusRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        _mcpStatus = StatusPill("MCP: …");
        _liveStatus = StatusPill("Flowsheet: …");
        _voiceStatus = StatusPill("Voice: …");
        statusRow.Children.Add(_mcpStatus);
        statusRow.Children.Add(_liveStatus);
        statusRow.Children.Add(_voiceStatus);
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
        AddWelcome();
        Grid.SetRow(_scroll, 3);
        root.Children.Add(_scroll);

        // ── composer ──────────────────────────────────────────────────────────────────────
        _micButton = IconButton("\U0001F3A4", "Push to talk", ToggleMicAsync);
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
        _input.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                e.Handled = true;
                await SendAsync();
            }
        };
        _stopButton = SmallButton("Stop", (_, _) => StopStreaming());
        _stopButton.IsVisible = false;
        _sendButton = new Button
        {
            Content = "Send",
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

        AttachedToVisualTree += (_, _) => _ = InitializeAsync();
        DetachedFromVisualTree += (_, _) =>
        {
            _turnCancellation?.Cancel();
            _statusTimer.Stop();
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

    // ── chat ──────────────────────────────────────────────────────────────────────────────

    private async Task SendAsync()
    {
        if (_streaming) return;
        var text = (_input.Text ?? "").Trim();
        if (text.Length == 0) return;

        _input.Text = "";
        AddUserMessage(text);
        _history.Add(new ChatTurn("user", text));

        _streaming = true;
        _assistantText = "";
        _currentAssistantBlock = null;
        _toolCards.Clear();
        _sendButton.IsVisible = false;
        _stopButton.IsVisible = true;
        _turnCancellation = new CancellationTokenSource();
        _progress.IsVisible = true;
        ShowThinking();

        try
        {
            var body = new Dictionary<string, object>
            {
                ["messages"] = _history.Select(h => new { role = h.Role, content = h.Content }).ToArray(),
                ["profile"] = _profileBox.SelectedItem as string,
                ["useTools"] = true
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
            while (!reader.EndOfStream)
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
        }
        catch (Exception ex)
        {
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
            RemoveThinking();
            _currentAssistantBlock = null;
            if (_assistantText.Trim().Length > 0)
                _history.Add(new ChatTurn("assistant", _assistantText.Trim()));
            _lastAssistantText = _assistantText.Trim();
        }
    }

    private void HandleEvent(JsonElement evt)
    {
        var type = evt.TryGetProperty("type", out var typeValue) ? typeValue.GetString() : null;
        switch (type)
        {
            case "text":
            {
                RemoveThinking();
                var piece = evt.GetProperty("text").GetString() ?? "";
                if (_currentAssistantBlock == null)
                    _currentAssistantBlock = AddAssistantMessage("");
                _currentAssistantBlock.Text += piece;
                _assistantText += piece;
                ScrollToEnd();
                break;
            }
            case "thinking":
                // Reasoning stays out of the conversation; the final answer is what matters.
                break;
            case "tool_start":
            {
                RemoveThinking();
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
            case "error":
            {
                RemoveThinking();
                var message = evt.TryGetProperty("message", out var messageValue) ? messageValue.GetString() : "The assistant failed.";
                AddErrorMessage(message ?? "The assistant failed.");
                break;
            }
        }
    }

    private void StopStreaming()
    {
        _turnCancellation?.Cancel();
    }

    private void NewChat()
    {
        _turnCancellation?.Cancel();
        _history.Clear();
        _messageStack.Children.Clear();
        _toolCards.Clear();
        _assistantText = "";
        _lastAssistantText = "";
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

    private void AddWelcome()
    {
        var stack = new StackPanel { Spacing = 10, Margin = new Thickness(4, 18, 4, 6) };
        var badge = new Border
        {
            Width = 52,
            Height = 52,
            CornerRadius = new CornerRadius(26),
            Background = AccentGradient(),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = new TextBlock
            {
                Text = "✦",
                FontSize = 24,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        stack.Children.Add(badge);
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
        foreach (var prompt in _startPage
                     ? new[] { "What should I open?", "Open my most recent simulation", "Create a new simulation" }
                     : new[] { "Summarize this flowsheet", "Check and solve it", "List compounds and property packages" })
        {
            var chip = StyledChip(prompt);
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
        RemoveThinking();
        _thinkingBubble = new Border
        {
            Background = AssistantBrush,
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 8),
            HorizontalAlignment = HorizontalAlignment.Left,
            BoxShadow = SoftShadow,
            Child = new TextBlock
            {
                Text = "Assistant is thinking…",
                FontSize = 11,
                Foreground = MutedBrush
            }
        };
        AnimateIn(_thinkingBubble);
        _messageStack.Children.Add(_thinkingBubble);
        ScrollToEnd();
    }

    private void RemoveThinking()
    {
        if (_thinkingBubble == null) return;
        _messageStack.Children.Remove(_thinkingBubble);
        _thinkingBubble = null;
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
            IsExpanded = false,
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
        _toolCards[id] = new ToolCard(expander, status, result);
        ScrollToEnd();
    }

    private void FinishToolCard(string id, bool ok, string content)
    {
        if (!_toolCards.TryGetValue(id, out var card)) return;
        card.Status.Text = ok ? "ok" : "error";
        card.Status.Foreground = ok ? OkBrush : DangerBrush;
        card.Result.Text = content;
        card.Result.IsVisible = true;
        card.Expander.IsExpanded = !ok;
        ScrollToEnd();
    }

    private Button SpeakButton(string text)
    {
        var button = new Button
        {
            Content = "Speak",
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
        if (string.IsNullOrWhiteSpace(text)) return;
        button.IsEnabled = false;
        button.Content = "…";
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
            var path = Path.Combine(Path.GetTempPath(), "dwsim-assistant-" + Guid.NewGuid().ToString("N") + ".wav");
            await File.WriteAllBytesAsync(path, audio);
            PlayAudio(path);
        }
        catch (Exception ex)
        {
            AddErrorMessage("Speech playback failed: " + ex.Message);
        }
        finally
        {
            button.IsEnabled = true;
            button.Content = "Speak";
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

    // ── microphone ────────────────────────────────────────────────────────────────────────

    private async Task ToggleMicAsync()
    {
        if (!string.IsNullOrEmpty(_recordingId))
        {
            var id = _recordingId;
            _recordingId = null;
            _micButton.Content = "…";
            _micButton.IsEnabled = false;
            try
            {
                using var result = await PostJsonAsync("api/voice/record/stop", new { id });
                var text = result.RootElement.TryGetProperty("text", out var value) ? value.GetString() : null;
                if (!string.IsNullOrWhiteSpace(text))
                    _input.Text = (_input.Text ?? "") + (string.IsNullOrEmpty(_input.Text) ? "" : " ") + text;
            }
            catch (Exception ex)
            {
                AddErrorMessage("Transcription failed: " + ex.Message);
            }
            finally
            {
                _micButton.IsEnabled = true;
                _micButton.Content = "\U0001F3A4";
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
            _micButton.Content = "⏹";
            _micButton.Background = Brush("#fdecec");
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
        var ttsVoice = new TextBox { Text = voice.TryGetProperty("ttsVoice", out var tv) ? tv.GetString() : "af_sarah" };
        var ttsSpeed = new TextBox { Text = voice.TryGetProperty("ttsSpeed", out var ts) ? ts.GetDouble().ToString("0.##") : "1" };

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
            Title = "DWSIM Assistant Settings",
            Width = 600,
            Height = 720,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = PageBrush
        };

        save.Click += async (_, _) =>
        {
            try
            {
                SaveCurrentProfile();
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
                        ttsVoice = ttsVoice.Text,
                        ttsSpeed = double.TryParse(ttsSpeed.Text, out var speed) ? speed : 1.0,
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
        body.Children.Add(Field("Voice", ttsVoice));
        body.Children.Add(Field("Speed", ttsSpeed));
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

    private static LinearGradientBrush AccentGradient()
    {
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new GradientStop(Color.Parse("#3b6fe0"), 0),
                new GradientStop(Color.Parse("#7a5cf0"), 1)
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

    private static Button StyledChip(string text)
    {
        var button = new Button
        {
            Content = text,
            FontSize = 11,
            Padding = new Thickness(10, 5),
            Background = PageBrush,
            BorderBrush = Brush("#cddbf5"),
            Foreground = AccentBrush,
            Margin = new Thickness(0, 0, 6, 6)
        };
        AddHover(button, PageBrush, HoverBrush);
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

    private static Button IconButton(string glyph, string tip, Func<Task> handler)
    {
        var button = new Button
        {
            Content = glyph,
            FontSize = 18,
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

    private sealed record ChatTurn(string Role, string Content);
    private sealed record ToolCard(Expander Expander, TextBlock Status, SelectableTextBlock Result);
}
