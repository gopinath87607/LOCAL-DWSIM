using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DWSIM.Assistant;

/// <summary>A model endpoint the chat can talk to. Protocol is "openai" or "anthropic".</summary>
public sealed class ProviderProfile
{
    public string Name { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string OriginalName { get; set; }
    public string Protocol { get; set; } = "openai";
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string ApiKeyEnv { get; set; } = "";
    public int MaxTokens { get; set; } = 8192;
    public bool IsLocal { get; set; }
}

public sealed class VoiceSettings
{
    public bool Enabled { get; set; } = true;
    public string SttUrl { get; set; } = "http://127.0.0.1:8000/v1/audio/transcriptions";
    public string TtsUrl { get; set; } = "http://127.0.0.1:8000/v1/audio/speech";
    public string TtsVoice { get; set; } = "af_sarah";
    public double TtsSpeed { get; set; } = 1.0;
    /// <summary>Hands-free wake phrase. The assistant listens continuously and only acts after this.</summary>
    public string WakeWord { get; set; } = "hey dwsim";
    /// <summary>Command used for push-to-talk capture on Linux.</summary>
    public string RecordCommand { get; set; } = "arecord";
}

public sealed class McpSettings
{
    public bool Enabled { get; set; } = true;
    /// <summary>Host executable; empty means the dotnet used by this process.</summary>
    public string Command { get; set; } = "";
    /// <summary>The DWSIM.MCPServer dll; empty means discover it in the repository.</summary>
    public string ServerDll { get; set; } = "";
    public string WorkingDirectory { get; set; } = "";
}

public sealed class BridgeSettings
{
    public bool Enabled { get; set; } = true;
    public string Url { get; set; } = "http://127.0.0.1:5002";
}

public sealed class HandControlSettings
{
    public bool Enabled { get; set; } = true;
    public string UdpHost { get; set; } = "127.0.0.1";
    public int UdpPort { get; set; } = 5836;
    /// <summary>Optional HTTP API URL for external/remote hand-tracking servers.</summary>
    public string ApiUrl { get; set; } = "http://127.0.0.1:5837";
    public int CameraIndex { get; set; } = 0;
    public string ScriptPath { get; set; } = "";
    public string PythonPath { get; set; } = "";
}

public sealed class Model3DSettings
{
    public bool Enabled { get; set; } = true;
    /// <summary>Local or cloud 3D generator endpoint (Hunyuan3D-2, TRELLIS, Tripo/Meshy proxy, or CAD server).</summary>
    public string ApiUrl { get; set; } = "http://127.0.0.1:8001/v1/3d/generate";
    public string ApiKey { get; set; } = "";
    public string ApiKeyEnv { get; set; } = "";
    /// <summary>Directory for generated/custom .glb overrides (blank = ~/.config/DWSIM/models3d).</summary>
    public string ModelsDirectory { get; set; } = "";
}

public sealed class AssistantConfig
{
    public const string LegacyDefaultSystemPrompt =
        "You are the DWSIM Assistant, embedded in the DWSIM process simulator. " +
        "The user's open flowsheet is reachable through the live_* tools: inspect it, add compounds, " +
        "set the property package, add and connect units, set feed conditions, solve, and read results. " +
        "The dwsim_* tools operate on separate headless flowsheets and are the right choice when the user " +
        "asks for a new simulation from scratch. Prefer live_* tools when the user says 'this flowsheet', " +
        "'the open simulation', or refers to what is on screen. Before a destructive change, say what you " +
        "are about to do. After a solve, report whether it converged and the key results. Be concise and " +
        "use the same units the flowsheet uses.";

    public const string DefaultSystemPrompt =
        "You are the LOCAL-DWSIM Assistant, a process simulation engineer embedded in LOCAL-DWSIM " +
        "(a local build of the open-source DWSIM simulator). " +
        "Two tool families are available. The live_* tools operate on the flowsheet open in the LOCAL-DWSIM window: " +
        "inspect objects and streams, add compounds, set the property package, add and connect units, set feed " +
        "conditions, solve, and read results. The dwsim_* tools operate on separate headless flowsheets through " +
        "the DWSIM MCP server and are the right choice when the user asks for a new simulation from scratch. " +
        "Use live_* whenever the user says 'this flowsheet', 'the open simulation', or refers to what is on screen.\n\n" +
        "Rules:\n" +
        "- Before a destructive change, state in one sentence what you are about to do.\n" +
        "- Prefer calling a tool over guessing. Never invent stream results, compositions, or convergence data.\n" +
        "- For a new flowsheet, add compounds and set a property package before adding streams, and check the " +
        "degrees of freedom before solving.\n" +
        "- When you build a flowsheet with the headless dwsim_* tools, save it to a .dwxmz file before " +
        "reporting results and give the user the path. An unsaved headless flowsheet is lost when the tool " +
        "session ends, and its handles cannot be read afterwards.\n" +
        "- After a solve, report whether it converged and the key results: temperature, pressure, flow, and the " +
        "main compositions, in the flowsheet's own units.\n" +
        "- If a tool returns an error, explain it and propose the next step instead of retrying blindly.\n" +
        "- Be concise, technical, and structured; use short bullets for results and list the tools you called.\n" +
        "- Do not fabricate data. If something is not known, say so and use a tool to find it.\n\n" +
        "On the LOCAL-DWSIM start page, before a simulation is open, use start_list_simulations to read the recent " +
        "files, samples, case library and FOSSEE entries. Recommend one specific item, then use " +
        "start_open_simulation to open it, or start_new_simulation to create a new blank simulation. Never " +
        "claim a file exists unless it appears in that list.";

    public string ActiveProfile { get; set; } = "Maya (OpenAI)";
    public List<ProviderProfile> Profiles { get; set; } = new();
    public VoiceSettings Voice { get; set; } = new();
    public McpSettings Mcp { get; set; } = new();
    public BridgeSettings Bridge { get; set; } = new();
    public HandControlSettings HandControl { get; set; } = new();
    public Model3DSettings Model3D { get; set; } = new();
    public string SystemPrompt { get; set; } = DefaultSystemPrompt;
    public bool UseTools { get; set; } = true;
    public int MaxToolRounds { get; set; } = 24;

    public static string ConfigDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DWSIM");

    public static string ConfigPath
    {
        get
        {
            var custom = Environment.GetEnvironmentVariable("DWSIM_ASSISTANT_CONFIG");
            return string.IsNullOrWhiteSpace(custom)
                ? Path.Combine(ConfigDirectory, "assistant.json")
                : Path.GetFullPath(custom);
        }
    }

    public static AssistantConfig LoadOrCreate()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var loaded = JsonSerializer.Deserialize<AssistantConfig>(
                    File.ReadAllText(ConfigPath),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (loaded != null)
                {
                    loaded.Normalize();
                    return loaded;
                }
            }
        }
        catch
        {
            // A corrupt settings file should not stop the assistant from starting.
        }

        var config = CreateDefault();
        try { config.Save(); } catch { }
        return config;
    }

    public void Save()
    {
        var dir = Path.GetDirectoryName(ConfigPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(ConfigPath, json);
    }

    public ProviderProfile Active()
    {
        return Profiles.FirstOrDefault(p => string.Equals(p.Name, ActiveProfile, StringComparison.OrdinalIgnoreCase))
               ?? Profiles.FirstOrDefault()
               ?? throw new InvalidOperationException("No provider profiles are configured.");
    }

    public void Normalize()
    {
        if (Profiles == null || Profiles.Count == 0) Profiles = DefaultProfiles();
        Voice ??= new VoiceSettings();
        if (string.IsNullOrWhiteSpace(Voice.WakeWord)) Voice.WakeWord = "hey dwsim";
        Mcp ??= new McpSettings();
        Bridge ??= new BridgeSettings();
        HandControl ??= new HandControlSettings();
        if (string.IsNullOrWhiteSpace(HandControl.UdpHost)) HandControl.UdpHost = "127.0.0.1";
        if (HandControl.UdpPort <= 0) HandControl.UdpPort = 5836;
        Model3D ??= new Model3DSettings();
        if (string.IsNullOrWhiteSpace(Model3D.ApiUrl)) Model3D.ApiUrl = "http://127.0.0.1:8001/v1/3d/generate";

        // 16 was the old default and is too few for build-a-flowsheet runs; keep custom values.
        if (MaxToolRounds <= 0 || MaxToolRounds == 16) MaxToolRounds = 24;
        if (string.IsNullOrWhiteSpace(SystemPrompt) ||
            string.Equals(SystemPrompt, LegacyDefaultSystemPrompt, StringComparison.Ordinal) ||
            ((SystemPrompt.Contains("process simulation engineer embedded in DWSIM 10",
                 StringComparison.Ordinal) ||
              SystemPrompt.Contains("process simulation engineer embedded in LOCAL-DWSIM",
                 StringComparison.Ordinal)) &&
             !SystemPrompt.Contains("start_list_simulations", StringComparison.Ordinal)))
            SystemPrompt = DefaultSystemPrompt;

        // The save-before-reporting rule arrived after the first open-assistant prompt. Add it
        // to configurations that still carry that default instead of overwriting custom prompts.
        if (SystemPrompt.Contains("Two tool families are available", StringComparison.Ordinal) &&
            !SystemPrompt.Contains("save it to a .dwxmz file", StringComparison.Ordinal))
            SystemPrompt = SystemPrompt.TrimEnd() +
                "\n- When you build a flowsheet with the headless dwsim_* tools, save it to a .dwxmz " +
                "file before reporting results and give the user the path. An unsaved headless " +
                "flowsheet is lost when the tool session ends, and its handles cannot be read afterwards.";
        foreach (var p in Profiles)
        {
            if (string.IsNullOrWhiteSpace(p.Protocol)) p.Protocol = "openai";
            p.Protocol = p.Protocol.Trim().ToLowerInvariant();
            if (p.MaxTokens <= 0) p.MaxTokens = 8192;
        }
        if (!Profiles.Any(p => string.Equals(p.Name, ActiveProfile, StringComparison.OrdinalIgnoreCase)))
            ActiveProfile = Profiles[0].Name;
    }

    public static AssistantConfig CreateDefault()
    {
        var c = new AssistantConfig { Profiles = DefaultProfiles(), ActiveProfile = "Maya (OpenAI)" };
        c.Normalize();
        return c;
    }

    private static List<ProviderProfile> DefaultProfiles()
    {
        return new List<ProviderProfile>
        {
            new()
            {
                Name = "Maya (OpenAI)", Protocol = "openai", BaseUrl = "http://127.0.0.1:8080/v1",
                Model = "deepseek-v4.1-flash", IsLocal = true
            },
            new()
            {
                Name = "Maya (Anthropic)", Protocol = "anthropic", BaseUrl = "http://127.0.0.1:8080",
                Model = "deepseek-v4.1-flash", IsLocal = true
            },
            new()
            {
                Name = "Claude API", Protocol = "anthropic", BaseUrl = "https://api.anthropic.com",
                Model = "claude-opus-5-5", ApiKeyEnv = "ANTHROPIC_API_KEY"
            },
            new()
            {
                Name = "OpenAI", Protocol = "openai", BaseUrl = "https://api.openai.com/v1",
                Model = "", ApiKeyEnv = "OPENAI_API_KEY"
            },
            new()
            {
                Name = "llama.cpp / llama-swap", Protocol = "openai", BaseUrl = "http://127.0.0.1:8081/v1",
                Model = "", IsLocal = true
            },
            new()
            {
                Name = "Custom OpenAI-compatible", Protocol = "openai", BaseUrl = "http://127.0.0.1:8000/v1",
                Model = "", IsLocal = true
            },
            new()
            {
                Name = "Custom Anthropic-compatible", Protocol = "anthropic", BaseUrl = "http://127.0.0.1:8000",
                Model = "", IsLocal = true
            }
        };
    }
}
