using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Material.Icons;
using Material.Icons.Avalonia;

namespace DWSIM.UI.Desktop.Avalonia;

/// <summary>
/// Centralised icon helpers for menus, context menus, and window title bars.
/// Emoji map to Material Design icons; anything unmapped falls back to its glyph so the
/// migration can proceed window by window without losing an icon.
/// </summary>
internal static class IconHelper
{
    // Cached WindowIcon instance (loaded once, shared by all windows)
    private static WindowIcon? _windowIcon;

    /// <summary>Get the shared LOCAL-DWSIM window icon.</summary>
    public static WindowIcon? GetWindowIcon()
    {
        if (_windowIcon != null) return _windowIcon;
        try
        {
            // Try loading from embedded Avalonia resource
            var assets = global::Avalonia.Platform.AssetLoader.Open(
                new Uri("avares://DWSIM.UI.Desktop.Avalonia/Assets/local-dwsim.ico"));
            _windowIcon = new WindowIcon(assets);
        }
        catch
        {
            try
            {
                // Fallback: load from file next to the exe
                var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? ".";
                var path = Path.Combine(dir, "Assets", "local-dwsim.ico");
                if (File.Exists(path))
                    _windowIcon = new WindowIcon(path);
            }
            catch { /* no icon */ }
        }
        return _windowIcon;
    }

    /// <summary>Apply the LOCAL-DWSIM icon to a window (safe if asset missing).</summary>
    public static void ApplyWindowIcon(Window window)
    {
        var icon = GetWindowIcon();
        if (icon != null) window.Icon = icon;
    }

    /// <summary>Icon size in pixels, multiplied by the UI scaling factor at startup
    /// (see App.ApplyUIScaling). Base value matches the font resources in App.axaml.</summary>
    public static double IconFontSize = 14.0;

    private static readonly Dictionary<string, MaterialIconKind> MaterialIcons = new()
    {
        ["\U0001F4DD"] = MaterialIconKind.Pencil,
        ["\U0001F4CB"] = MaterialIconKind.ClipboardTextOutline,
        ["\U0001F41B"] = MaterialIconKind.BugOutline,
        ["\U0001F4D0"] = MaterialIconKind.Ruler,
        ["✖"] = MaterialIconKind.Close,
        ["\U0001F4C8"] = MaterialIconKind.ChartLine,
        ["\U0001F3A8"] = MaterialIconKind.Palette,
        ["▶"] = MaterialIconKind.Play,
        ["❐"] = MaterialIconKind.ContentCopy,
        ["⛓"] = MaterialIconKind.LinkVariant,
        ["\U0001F5D1"] = MaterialIconKind.Delete,
        ["➕"] = MaterialIconKind.Plus,
        ["\U0001F4CC"] = MaterialIconKind.Pin,
        ["⬜"] = MaterialIconKind.CheckboxBlankOutline,
        ["1⃣"] = MaterialIconKind.Numeric1Box,
        ["↩"] = MaterialIconKind.Undo,
        ["\U0001F50C"] = MaterialIconKind.PowerPlug,
        ["\U0001F4C4"] = MaterialIconKind.FileDocument,
        ["\U0001F4C2"] = MaterialIconKind.Folder,
        ["\U0001F4BE"] = MaterialIconKind.ContentSave,
        ["⚙"] = MaterialIconKind.Cog,
        ["\U0001F527"] = MaterialIconKind.Wrench,
        ["\U0001F4CA"] = MaterialIconKind.ChartBar,
        ["\U0001F50D"] = MaterialIconKind.Magnify,
        ["\U0001F4D6"] = MaterialIconKind.BookOpen,
        ["❤"] = MaterialIconKind.Heart,
        ["\U0001F310"] = MaterialIconKind.Web,
        ["ℹ"] = MaterialIconKind.Information,
        ["⬇"] = MaterialIconKind.Download,
        ["⬆"] = MaterialIconKind.Upload,
        ["⏻"] = MaterialIconKind.Power,
        ["\U0001F3F7"] = MaterialIconKind.Label,
        ["\U0001F4AC"] = MaterialIconKind.MessageText,
        ["💡"] = MaterialIconKind.Lightbulb,
        ["✏"] = MaterialIconKind.Pencil,
        ["🎨"] = MaterialIconKind.Palette,
        ["⏩"] = MaterialIconKind.FastForward,
        ["⏹"] = MaterialIconKind.Stop,
        ["↪"] = MaterialIconKind.Redo,
        ["✂"] = MaterialIconKind.ContentCut,
        ["☐"] = MaterialIconKind.CheckboxBlankOutline,
        ["↔"] = MaterialIconKind.ArrowLeftRight,
        ["☒"] = MaterialIconKind.CheckboxMarked,
        ["⚡"] = MaterialIconKind.Flash,
        ["\U0001F9ED"] = MaterialIconKind.Compass,
        ["⏱"] = MaterialIconKind.TimerOutline,
        ["\U0001F39B"] = MaterialIconKind.Tune,
        ["📉"] = MaterialIconKind.ChartLineVariant,
        ["🗼"] = MaterialIconKind.OfficeBuilding,
        ["\U0001F4C3"] = MaterialIconKind.FileDocumentOutline,
        ["\U0001F3AF"] = MaterialIconKind.Target,
        ["⚖"] = MaterialIconKind.ScaleBalance,
        ["✅"] = MaterialIconKind.Check,
        ["\U0001F50E"] = MaterialIconKind.Magnify,
        ["\U0001F9EA"] = MaterialIconKind.Flask,
        ["\U0001F9EC"] = MaterialIconKind.Dna,
        ["\U0001F4DC"] = MaterialIconKind.ScriptText,
        ["⚗"] = MaterialIconKind.FlaskOutline,
        ["\U0001FA9B"] = MaterialIconKind.Screwdriver
    };

    /// <summary>Create a small icon suitable for MenuItem.Icon, using a Material icon when known.</summary>
    public static Control MIcon(string emoji)
    {
        if (!string.IsNullOrEmpty(emoji) && MaterialIcons.TryGetValue(emoji, out var kind))
        {
            return new MaterialIcon
            {
                Kind = kind,
                Width = IconFontSize + 2,
                Height = IconFontSize + 2,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        return new TextBlock
        {
            Text = emoji,
            FontSize = IconFontSize,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
    }

    /// <summary>Menu icon from the bytes of a PNG, or the mapped icon when the bytes are missing or unreadable.</summary>
    public static Control MIcon(byte[]? png, string fallbackEmoji)
    {
        if (png != null && png.Length > 0)
        {
            try
            {
                using var ms = new MemoryStream(png);
                var bitmap = new global::Avalonia.Media.Imaging.Bitmap(ms);
                double size = IconFontSize * 16.0 / 14.0;
                return new Image
                {
                    Source = bitmap,
                    Width = size,
                    Height = size,
                    Stretch = global::Avalonia.Media.Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
            }
            catch
            {
                // an image the extension supplied in another format: the mapped icon stands in
            }
        }
        return MIcon(fallbackEmoji);
    }

    /// <summary>Set the Icon of a MenuItem from a glyph.</summary>
    public static void Set(MenuItem item, string emoji)
    {
        item.Icon = MIcon(emoji);
    }
}
