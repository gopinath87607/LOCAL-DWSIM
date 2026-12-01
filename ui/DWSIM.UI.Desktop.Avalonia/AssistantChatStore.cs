using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace DWSIM.UI.Desktop.Avalonia;

internal sealed class AssistantChatEntry
{
    public string Role { get; set; } = "";
    public string Content { get; set; } = "";
    public string Thinking { get; set; } = "";
    /// <summary>Compact results of the tool calls made during this assistant turn. The panel
    /// shows them as cards, but the model needs them on later turns too, so they travel with
    /// the transcript without being part of the visible answer.</summary>
    public string ToolContext { get; set; } = "";
}

/// <summary>
/// The one assistant conversation shared by every chat panel in the app: the welcome screen
/// and every flowsheet. Each flowsheet had its own panel with its own empty history, so opening
/// a new flowsheet looked like the conversation had been reset. Entries are also mirrored to
/// disk so the conversation survives a restart.
/// </summary>
internal static class AssistantChatStore
{
    private const int MaxEntries = 120;
    private const int MaxThinkingChars = 20_000;
    private const int MaxToolContextChars = 12_000;
    private static readonly object Gate = new();
    private static List<AssistantChatEntry>? _entries;
    private static long _revision;

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "DWSIM",
        "assistant-chat.json");

    public static (List<AssistantChatEntry> Entries, long Revision) Snapshot()
    {
        lock (Gate)
        {
            EnsureLoaded();
            return (_entries!.Select(Clone).ToList(), _revision);
        }
    }

    public static long Add(AssistantChatEntry entry)
    {
        lock (Gate)
        {
            EnsureLoaded();
            _entries!.Add(entry);
            Trim();
            _revision++;
            Save();
            return _revision;
        }
    }

    public static long Clear()
    {
        lock (Gate)
        {
            _entries = new List<AssistantChatEntry>();
            _revision++;
            Save();
            return _revision;
        }
    }

    private static void EnsureLoaded()
    {
        if (_entries != null) return;

        try
        {
            if (File.Exists(FilePath))
            {
                var loaded = JsonSerializer.Deserialize<List<AssistantChatEntry>>(File.ReadAllText(FilePath));
                if (loaded != null)
                {
                    _entries = loaded
                        .Where(e => !string.IsNullOrWhiteSpace(e.Role) &&
                                    !string.IsNullOrWhiteSpace(e.Content))
                        .ToList();
                    Trim();
                    return;
                }
            }
        }
        catch
        {
            // A corrupt transcript must not stop the panel from opening.
        }

        _entries = new List<AssistantChatEntry>();
    }

    private static void Trim()
    {
        while (_entries!.Count > MaxEntries) _entries.RemoveAt(0);

        // The Anthropic API expects the conversation to begin with a user turn. When the
        // oldest entries are dropped, drop any leading assistant reply with them.
        while (_entries.Count > 0 &&
               !string.Equals(_entries[0].Role, "user", StringComparison.OrdinalIgnoreCase))
            _entries.RemoveAt(0);

        foreach (var entry in _entries)
        {
            entry.Thinking ??= "";
            entry.ToolContext ??= "";
            if (entry.Thinking.Length > MaxThinkingChars)
                entry.Thinking = "…" + entry.Thinking[^MaxThinkingChars..];
            if (entry.ToolContext.Length > MaxToolContextChars)
                entry.ToolContext = "…" + entry.ToolContext[^MaxToolContextChars..];
        }
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath,
                JsonSerializer.Serialize(_entries, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // The chat continues even when the transcript cannot be written.
        }
    }

    private static AssistantChatEntry Clone(AssistantChatEntry entry) => new()
    {
        Role = entry.Role,
        Content = entry.Content,
        Thinking = entry.Thinking,
        ToolContext = entry.ToolContext
    };
}
