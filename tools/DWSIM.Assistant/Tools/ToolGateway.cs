using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DWSIM.Assistant.Tools;

/// <summary>
/// The model's tool surface. MCP contributes the full DWSIM.MCPServer tool set (headless
/// flowsheets); the live bridge contributes the open document in the DWSIM window. Extra
/// tools can be added with <see cref="AddLocalTool"/>.
/// </summary>
public sealed class ToolGateway : IAsyncDisposable
{
    private readonly AssistantConfig _config;
    private readonly LiveBridgeClient _bridge;
    private readonly LiveBridgeClient _shell = new();
    private McpClient _mcp = new();
    private readonly SemaphoreSlim _mcpLock = new(1, 1);
    private readonly object _defsLock = new();
    private readonly List<ToolDef> _defs = new();
    private readonly Dictionary<string, LiveTool> _live = new(StringComparer.OrdinalIgnoreCase);
    private bool _mcpTried;
    private volatile string _mcpStatus = "not started";
    private string _mcpCommand = "";
    private string _mcpServerDll = "";
    private string _mcpWorkingDirectory = "";

    public ToolGateway(AssistantConfig config, LiveBridgeClient bridge)
    {
        _config = config;
        _bridge = bridge;
        _bridge.Configure(config.Bridge.Url);
        BuildLiveTools();
        BuildStartTools();
        AddConversionTool();
    }

    public LiveBridgeClient Shell => _shell;

    /// <summary>The start page panel gives the assistant its own bridge, separate from the flowsheet bridge.</summary>
    public void SetShellSession(string url, string token)
    {
        _shell.Configure(string.IsNullOrWhiteSpace(url) ? "http://127.0.0.1:5003" : url);
        _shell.SetToken(token);
    }

    public LiveBridgeClient Bridge => _bridge;
    public string McpStatus => _mcpStatus;
    public string LiveStatus => _bridge.HasToken ? "ready" : "waiting for the flowsheet token";
    public bool McpReady => _mcp.IsRunning;

    /// <summary>Starts the MCP server once, in the background, so the first tool call is warm.</summary>
    public void StartMcpInBackground()
    {
        _ = Task.Run(async () =>
        {
            try { await EnsureMcpAsync(CancellationToken.None); }
            catch { }
        });
    }

    public void ApplyConfigChanges()
    {
        _bridge.Configure(_config.Bridge.Url);

        var cmd = _config.Mcp.Command ?? "";
        var dll = _config.Mcp.ServerDll ?? "";
        var wd = _config.Mcp.WorkingDirectory ?? "";

        if (!_config.Mcp.Enabled)
        {
            _mcpStatus = "disabled in settings";
            _mcpTried = false;
            lock (_defsLock)
                _defs.RemoveAll(d => string.Equals(d.Source, "mcp", StringComparison.OrdinalIgnoreCase));
            var old = _mcp;
            _mcp = new McpClient();
            _ = old.DisposeAsync().AsTask();
            return;
        }

        var settingsChanged = !string.Equals(cmd, _mcpCommand, StringComparison.Ordinal) ||
                              !string.Equals(dll, _mcpServerDll, StringComparison.Ordinal) ||
                              !string.Equals(wd, _mcpWorkingDirectory, StringComparison.Ordinal);

        if (settingsChanged || !_mcp.IsRunning)
        {
            if (settingsChanged)
            {
                var old = _mcp;
                _mcp = new McpClient();
                _ = old.DisposeAsync().AsTask();
                lock (_defsLock)
                    _defs.RemoveAll(d => string.Equals(d.Source, "mcp", StringComparison.OrdinalIgnoreCase));
            }
            _mcpTried = false;
            _mcpStatus = "starting";
            StartMcpInBackground();
        }
    }

    public async Task EnsureMcpAsync(CancellationToken ct)
    {
        if (!_config.Mcp.Enabled)
        {
            _mcpStatus = "disabled in settings";
            return;
        }
        if (_mcpTried && (_mcp.IsRunning || _mcpStatus.StartsWith("failed"))) return;

        await _mcpLock.WaitAsync(ct);
        try
        {
            if (!_config.Mcp.Enabled)
            {
                _mcpStatus = "disabled in settings";
                return;
            }
            if (_mcpTried && (_mcp.IsRunning || _mcpStatus.StartsWith("failed"))) return;
            _mcpTried = true;

            _mcpCommand = _config.Mcp.Command ?? "";
            _mcpServerDll = _config.Mcp.ServerDll ?? "";
            _mcpWorkingDirectory = _config.Mcp.WorkingDirectory ?? "";

            var found = FindMcpServer();
            if (found == null)
            {
                _mcpStatus = "failed: DWSIM.MCPServer.dll not found (build tools/DWSIM.MCPServer)";
                return;
            }

            var (command, arguments, workingDirectory) = found.Value;
            _mcpStatus = "starting";
            if (_mcp.IsRunning)
            {
                await _mcp.DisposeAsync();
                _mcp = new McpClient();
            }
            await _mcp.StartAsync(command, arguments, workingDirectory, TimeSpan.FromMinutes(3), ct);
            var tools = await _mcp.ListToolsAsync(TimeSpan.FromMinutes(1), ct);

            lock (_defsLock)
            {
                _defs.RemoveAll(d => string.Equals(d.Source, "mcp", StringComparison.OrdinalIgnoreCase));
                foreach (var tool in tools)
                {
                    if (_defs.Any(d => string.Equals(d.Name, tool.Name, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    _defs.Add(tool);
                }
            }

            _mcpStatus = $"ready ({tools.Count} tools)";
        }
        catch (Exception ex)
        {
            _mcpStatus = "failed: " + ex.Message;
            try { await _mcp.DisposeAsync(); } catch { }
            _mcp = new McpClient();
        }
        finally
        {
            _mcpLock.Release();
        }
    }

    public Task<IReadOnlyList<ToolDef>> GetToolDefsAsync(CancellationToken ct) =>
        GetToolDefsAsync(includeMcp: true, ct);

    public async Task<IReadOnlyList<ToolDef>> GetToolDefsAsync(bool includeMcp, CancellationToken ct)
    {
        if (includeMcp && _config.Mcp.Enabled && !_mcp.IsRunning &&
            !_mcpStatus.StartsWith("failed", StringComparison.Ordinal))
        {
            try
            {
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                waitCts.CancelAfter(TimeSpan.FromSeconds(20));
                await EnsureMcpAsync(waitCts.Token);
            }
            catch
            {
                // Fall back to whatever tools are already registered if MCP startup is slow or failed.
            }
        }

        lock (_defsLock)
            return FilterEnabledDefs().ToList();
    }

    private IEnumerable<ToolDef> FilterEnabledDefs()
    {
        foreach (var d in _defs)
        {
            if (d.Source == "mcp" && !_config.Mcp.Enabled) continue;
            if (d.Source == "live" && d.Name.StartsWith("live_", StringComparison.OrdinalIgnoreCase) && !_config.Bridge.Enabled) continue;
            yield return d;
        }
    }

    public async Task<ToolResult> ExecuteAsync(ToolCall call, CancellationToken ct)
    {
        ToolDef definition;
        lock (_defsLock)
        {
            definition = FilterEnabledDefs().FirstOrDefault(d =>
                string.Equals(d.Name, call.Name, StringComparison.OrdinalIgnoreCase));
        }

        if (definition == null)
        {
            return new ToolResult(call.Id, call.Name, false,
                JsonSerializer.Serialize(new { error = "unknown or disabled tool: " + call.Name }));
        }

        try
        {
            bool ok;
            string body;

            if (definition.Source == "mcp")
            {
                if (!_mcp.IsRunning)
                {
                    _mcpTried = false;
                    await EnsureMcpAsync(ct);
                }
                (ok, body) = await _mcp.CallToolAsync(call.Name, call.ArgumentsJson, TimeSpan.FromMinutes(10), ct);
            }
            else if (_live.TryGetValue(call.Name, out var live))
            {
                using var document = JsonDocument.Parse(
                    string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
                (ok, body) = await live.Run(document.RootElement, ct);
            }
            else
            {
                (ok, body) = (false, JsonSerializer.Serialize(new { error = "tool has no executor: " + call.Name }));
            }

            return new ToolResult(call.Id, call.Name, ok, ToolSupport.Truncate(body, 14000));
        }
        catch (Exception ex)
        {
            return new ToolResult(call.Id, call.Name, false,
                JsonSerializer.Serialize(new { error = ex.Message, type = ex.GetType().Name }));
        }
    }

    public JsonArray DescribeTools()
    {
        var array = new JsonArray();
        lock (_defsLock)
        {
            foreach (var definition in FilterEnabledDefs())
            {
                array.Add(new JsonObject
                {
                    ["name"] = definition.Name,
                    ["description"] = definition.Description,
                    ["source"] = definition.Source,
                    ["write"] = definition.IsWrite
                });
            }
        }
        return array;
    }

    private (string command, string arguments, string workingDirectory)? FindMcpServer()
    {
        var dll = _config.Mcp.ServerDll;
        if (string.IsNullOrWhiteSpace(dll))
            dll = Environment.GetEnvironmentVariable("DWSIM_MCP_DLL");
        if (string.IsNullOrWhiteSpace(dll) || !File.Exists(dll))
        {
            foreach (var fileName in new[] { "dwsim-mcp.dll", "DWSIM.MCPServer.dll" })
            {
                var adjacent = Path.Combine(AppContext.BaseDirectory, fileName);
                if (File.Exists(adjacent)) { dll = adjacent; break; }
            }
        }
        if (string.IsNullOrWhiteSpace(dll) || !File.Exists(dll))
        {
            var root = FindRepositoryRoot();
            if (root != null)
            {
                foreach (var configuration in new[] { "Release", "Debug" })
                {
                    foreach (var framework in new[] { "net11.0", "net10.0" })
                    {
                        foreach (var fileName in new[] { "dwsim-mcp.dll", "DWSIM.MCPServer.dll" })
                        {
                            var candidate = Path.Combine(
                                root, "tools", "DWSIM.MCPServer", "bin", configuration, framework,
                                fileName);
                            if (File.Exists(candidate)) { dll = candidate; break; }
                        }
                        if (!string.IsNullOrWhiteSpace(dll) && File.Exists(dll)) break;
                    }
                    if (!string.IsNullOrWhiteSpace(dll) && File.Exists(dll)) break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(dll) || !File.Exists(dll)) return null;

        var host = _config.Mcp.Command;
        if (string.IsNullOrWhiteSpace(host))
            host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (string.IsNullOrWhiteSpace(host)) host = "dotnet";

        var workingDirectory = _config.Mcp.WorkingDirectory;
        if (string.IsNullOrWhiteSpace(workingDirectory))
            workingDirectory = FindRepositoryRoot() ?? Path.GetDirectoryName(dll) ?? Environment.CurrentDirectory;

        return (host, $"\"{dll}\" --stdio", workingDirectory);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "DWSIM.slnx")))
                return directory.FullName;
            directory = directory.Parent;
        }
        return null;
    }

    // ── Live flowsheet tools ────────────────────────────────────────────────────────────────

    private sealed record LiveTool(
        ToolDef Definition,
        Func<JsonElement, CancellationToken, Task<(bool ok, string body)>> Run);

    private void AddLive(
        string name,
        string description,
        JsonElement schema,
        bool isWrite,
        Func<JsonElement, CancellationToken, Task<(bool ok, string body)>> run)
    {
        var definition = new ToolDef(name, description, schema, "live", isWrite);
        _live[name] = new LiveTool(definition, run);
        lock (_defsLock) _defs.Add(definition);
    }

    private static Dictionary<string, object> Prop(string type, string description, object items = null)
    {
        var property = new Dictionary<string, object>
        {
            ["type"] = type,
            ["description"] = description
        };
        if (items != null) property["items"] = items;
        return property;
    }

    private static JsonElement Schema(Dictionary<string, object> properties, params string[] required)
    {
        var schema = new Dictionary<string, object>
        {
            ["type"] = "object",
            ["properties"] = properties
        };
        if (required.Length > 0) schema["required"] = required;
        return JsonSerializer.SerializeToElement(schema);
    }

    private static string Str(JsonElement args, string name)
    {
        return args.ValueKind == JsonValueKind.Object &&
               args.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static double? Num(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
                out number)) return number;
        return null;
    }

    private void BuildLiveTools()
    {
        if (!_config.Bridge.Enabled) return;

        AddLive("live_flowsheet_summary",
            "Summarize the flowsheet open in LOCAL-DWSIM: compounds, property package, object counts and status.",
            Schema(new()), false,
            (_, ct) => _bridge.GetAsync("/api/summary", ct));

        AddLive("live_list_objects",
            "List every simulation object in the open flowsheet with its type and key properties.",
            Schema(new()), false,
            (_, ct) => _bridge.GetAsync("/api/all-objects", ct));

        AddLive("live_list_streams",
            "List the material and energy streams of the open flowsheet with their calculated results.",
            Schema(new()), false,
            (_, ct) => _bridge.GetAsync("/api/streams", ct));

        AddLive("live_diagnostics",
            "Diagnose the last calculation of the open flowsheet: errors, warnings and suggested fixes.",
            Schema(new()), false,
            (_, ct) => _bridge.GetAsync("/api/diagnostics", ct));

        AddLive("live_check_flowsheet",
            "Check the open flowsheet for specification problems before solving.",
            Schema(new()), false,
            (_, ct) => _bridge.GetAsync("/api/flowsheet/check", ct));

        AddLive("live_degrees_of_freedom",
            "Report the degrees-of-freedom analysis of the open flowsheet.",
            Schema(new()), false,
            (_, ct) => _bridge.GetAsync("/api/flowsheet/dof", ct));

        AddLive("live_list_property_packages",
            "List the thermodynamic property packages available in this LOCAL-DWSIM installation.",
            Schema(new()), false,
            (_, ct) => _bridge.GetAsync("/api/property-packages", ct));

        AddLive("live_list_sections",
            "List the sections (groups of units) already created in the open flowsheet, with their ports. " +
            "For the section types you can create, call live_list_section_types.",
            Schema(new()), false,
            (_, ct) => _bridge.GetAsync("/api/list-sections", ct));

        AddLive("live_list_section_types",
            "List the section types that live_add_section can create on the open flowsheet " +
            "(legacy sections and FluentAPI units, including component_separator and chromatography_column).",
            Schema(new()), false,
            (_, ct) => _bridge.GetAsync("/api/section-types", ct));

        AddLive("live_get_object_property",
            "Read one property of one object in the open flowsheet, e.g. PROP_MS_0 on a stream.",
            Schema(new()
            {
                ["object_name"] = Prop("string", "The tag of the stream or unit operation."),
                ["property"] = Prop("string", "The property id or visible name to read.")
            }, "object_name", "property"),
            false,
            (args, ct) =>
            {
                var name = Str(args, "object_name");
                var property = Str(args, "property");
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(property))
                    return Task.FromResult((false, JsonSerializer.Serialize(new { error = "object_name and property are required" })));
                return _bridge.GetAsync(
                    $"/api/object/{Uri.EscapeDataString(name)}/property/{Uri.EscapeDataString(property)}", ct);
            });

        AddLive("live_get_ui_context",
            "What the user is looking at in LOCAL-DWSIM: the selected objects, the open editor and recent errors.",
            Schema(new()), false,
            (_, ct) => _bridge.GetAsync("/api/ui-context", ct));

        AddLive("live_solve",
            "Solve the open flowsheet and wait for the result. Returns convergence status and diagnostics.",
            Schema(new()), true,
            (_, ct) => _bridge.PostAsync("/api/solve", "{}", ct));

        AddLive("live_add_compounds",
            "Add compounds to the open flowsheet by name, e.g. Water, Methane, Ethanol.",
            Schema(new()
            {
                ["compounds"] = Prop("array", "Compound names to add.", new Dictionary<string, object> { ["type"] = "string" })
            }, "compounds"),
            true,
            (args, ct) =>
            {
                var body = new JsonObject();
                if (args.TryGetProperty("compounds", out var compounds)) body["compounds"] = JsonNode.Parse(compounds.GetRawText());
                return _bridge.PostAsync("/api/add-compounds", body.ToJsonString(), ct);
            });

        AddLive("live_set_property_package",
            "Set the thermodynamic property package of the open flowsheet, e.g. Peng-Robinson, SRK, NRTL.",
            Schema(new()
            {
                ["property_package"] = Prop("string", "The property package name.")
            }, "property_package"),
            true,
            (args, ct) =>
            {
                var body = new JsonObject { ["property_package"] = Str(args, "property_package") };
                return _bridge.PostAsync("/api/set-property-package", body.ToJsonString(), ct);
            });

        AddLive("live_add_section",
            "Add a section (a single unit plus its standard feed/product streams) to the open flowsheet. " +
            "section_type names the section and section_id is the tag you will use to connect and remove it. " +
            "Call live_list_section_types first; common types include component_separator, " +
            "chromatography_column, heater, cooler, pump, compressor, expander, valve, mixer, splitter, " +
            "separation_flash, distillation, heat_exchanger and reaction_cstr.",
            Schema(new()
            {
                ["section_type"] = Prop("string", "The section type, from live_list_section_types."),
                ["section_id"] = Prop("string", "A unique id for this section."),
                ["params"] = Prop("object", "Optional section parameters.")
            }, "section_type", "section_id"),
            true,
            (args, ct) =>
            {
                var body = new JsonObject
                {
                    ["section_type"] = Str(args, "section_type"),
                    ["section_id"] = Str(args, "section_id")
                };
                body["params"] = args.TryGetProperty("params", out var parameters)
                    ? JsonNode.Parse(parameters.GetRawText())
                    : new JsonObject();
                return _bridge.PostAsync("/api/add-section", body.ToJsonString(), ct);
            });

        AddLive("live_connect_sections",
            "Connect the output of one section to the input of another in the open flowsheet.",
            Schema(new()
            {
                ["from_section"] = Prop("string", "Source section id."),
                ["from_port"] = Prop("string", "Source port name."),
                ["to_section"] = Prop("string", "Destination section id."),
                ["to_port"] = Prop("string", "Destination port name.")
            }, "from_section", "from_port", "to_section", "to_port"),
            true,
            (args, ct) =>
            {
                var body = new JsonObject
                {
                    ["from_section"] = Str(args, "from_section"),
                    ["from_port"] = Str(args, "from_port"),
                    ["to_section"] = Str(args, "to_section"),
                    ["to_port"] = Str(args, "to_port")
                };
                return _bridge.PostAsync("/api/connect-sections", body.ToJsonString(), ct);
            });

        AddLive("live_set_feed_conditions",
            "Set temperature, pressure, flow and molar composition on a feed stream of the open flowsheet.",
            Schema(new()
            {
                ["stream_name"] = Prop("string", "The stream tag, when known."),
                ["section_id"] = Prop("string", "Alternatively, a section id whose input port is the feed."),
                ["port"] = Prop("string", "The section port, used with section_id."),
                ["temperature_C"] = Prop("number", "Temperature in degrees Celsius."),
                ["pressure_kPa"] = Prop("number", "Pressure in kPa."),
                ["total_flow_kgph"] = Prop("number", "Total mass flow in kg/h."),
                ["composition_molar"] = Prop("object", "Mole fractions keyed by compound name, e.g. {\"Water\": 1.0}.")
            }),
            true,
            (args, ct) =>
            {
                var body = new JsonObject();
                var stream = Str(args, "stream_name");
                var section = Str(args, "section_id");
                var port = Str(args, "port");
                if (!string.IsNullOrWhiteSpace(stream)) body["stream_name"] = stream;
                if (!string.IsNullOrWhiteSpace(section)) body["section_id"] = section;
                if (!string.IsNullOrWhiteSpace(port)) body["port"] = port;

                var conditions = new JsonObject();
                foreach (var name in new[] { "temperature_C", "pressure_kPa", "total_flow_kgph" })
                {
                    var value = Num(args, name);
                    if (value.HasValue) conditions[name] = value.Value;
                }
                if (args.TryGetProperty("composition_molar", out var composition))
                    conditions["composition_molar"] = JsonNode.Parse(composition.GetRawText());
                body["conditions"] = conditions;

                return _bridge.PostAsync("/api/set-feed-conditions", body.ToJsonString(), ct);
            });

        AddLive("live_modify_unit",
            "Set properties on a unit operation or stream in the open flowsheet, by object tag and property name.",
            Schema(new()
            {
                ["object_name"] = Prop("string", "The tag of the unit operation or stream."),
                ["properties"] = Prop("object", "Property names mapped to their new values.")
            }, "object_name", "properties"),
            true,
            (args, ct) =>
            {
                var body = new JsonObject { ["object_name"] = Str(args, "object_name") };
                body["properties"] = args.TryGetProperty("properties", out var properties)
                    ? JsonNode.Parse(properties.GetRawText())
                    : new JsonObject();
                return _bridge.PostAsync("/api/modify-unit", body.ToJsonString(), ct);
            });

        AddLive("live_remove_section",
            "Remove a section, and every object it created, from the open flowsheet.",
            Schema(new()
            {
                ["section_id"] = Prop("string", "The section id to remove.")
            }, "section_id"),
            true,
            (args, ct) => _bridge.PostAsync("/api/remove-section",
                new JsonObject { ["section_id"] = Str(args, "section_id") }.ToJsonString(), ct));

        AddLive("live_clear_flowsheet",
            "Clear the open flowsheet. Every object is removed; compound and property-package selection is reset.",
            Schema(new()), true,
            (_, ct) => _bridge.PostAsync("/api/clear-flowsheet", "{}", ct));

        AddLive("live_auto_layout",
            "Re-arrange the open flowsheet on the canvas.",
            Schema(new()), true,
            (_, ct) => _bridge.PostAsync("/api/auto-layout", "{}", ct));

        AddLive("live_fluent_catalog",
            "Read the Fluent design catalog: the roles, unit-operation variants and property packages a fluent build can use.",
            Schema(new()), false,
            (_, ct) => _bridge.GetAsync("/api/fluent/catalog", ct));

        AddLive("live_fluent_build",
            "Build one flowsheet directly on the open canvas from a Fluent design intent. " +
            "Call live_fluent_catalog first to learn the roles and variants.",
            Schema(new()
            {
                ["intent"] = Prop("object", "The Fluent design intent (same shape as the sweep endpoint).")
            }, "intent"),
            true,
            (args, ct) =>
            {
                if (!args.TryGetProperty("intent", out var intent))
                    return Task.FromResult((false, JsonSerializer.Serialize(new { error = "intent is required" })));
                return _bridge.PostAsync("/api/fluent/build", intent.GetRawText(), ct);
            });

        AddLive("live_fluent_sweep",
            "Generate and rank candidate flowsheets from a Fluent design intent without touching the open flowsheet. " +
            "Use live_fluent_materialise to commit a candidate.",
            Schema(new()
            {
                ["intent"] = Prop("object", "The Fluent design intent (same shape as the sweep endpoint).")
            }, "intent"),
            true,
            (args, ct) =>
            {
                if (!args.TryGetProperty("intent", out var intent))
                    return Task.FromResult((false, JsonSerializer.Serialize(new { error = "intent is required" })));
                return _bridge.PostAsync("/api/fluent/sweep", intent.GetRawText(), ct);
            });

        AddLive("live_fluent_materialise",
            "Replace the open flowsheet with a candidate produced by live_fluent_sweep.",
            Schema(new()
            {
                ["sweep_id"] = Prop("string", "The sweep id returned by live_fluent_sweep."),
                ["candidate_id"] = Prop("string", "The candidate id to materialise.")
            }, "sweep_id", "candidate_id"),
            true,
            (args, ct) =>
            {
                var body = new JsonObject
                {
                    ["sweep_id"] = Str(args, "sweep_id"),
                    ["candidate_id"] = Str(args, "candidate_id")
                };
                return _bridge.PostAsync("/api/fluent/materialise", body.ToJsonString(), ct);
            });
    }

    // ── Start page tools ───────────────────────────────────────────────────────────────────

    private void BuildStartTools()
    {
        AddLive("start_list_simulations",
            "List what is available on the LOCAL-DWSIM start page: recent files, sample simulations, case-library " +
            "entries and FOSSEE flowsheets. Read this before recommending a simulation to open.",
            Schema(new()), false,
            (_, ct) => _shell.GetAsync("/api/shell/list", ct));

        AddLive("start_open_simulation",
            "Open a simulation from the LOCAL-DWSIM start page. kind is recent, sample, case or fossee; " +
            "pass path for recent/sample and title for case/fossee.",
            Schema(new()
            {
                ["kind"] = Prop("string", "recent, sample, case or fossee."),
                ["path"] = Prop("string", "The file path of a recent file or sample."),
                ["title"] = Prop("string", "The title of a case-library or FOSSEE entry.")
            }, "kind"),
            true,
            (args, ct) =>
            {
                var body = new JsonObject { ["kind"] = Str(args, "kind") };
                var path = Str(args, "path");
                var title = Str(args, "title");
                if (!string.IsNullOrWhiteSpace(path)) body["path"] = path;
                if (!string.IsNullOrWhiteSpace(title)) body["title"] = title;
                return _shell.PostAsync("/api/shell/open", body.ToJsonString(), ct);
            });

        AddLive("start_new_simulation",
            "Create a new blank LOCAL-DWSIM simulation from the start page.",
            Schema(new()), true,
            (_, ct) => _shell.PostAsync("/api/shell/new", "{}", ct));
    }

    // ── Extra tools that need neither the bridge nor MCP ───────────────────────────────────

    private void AddConversionTool()
    {
        var quantity = Prop("string", "The kind of quantity: temperature, pressure, mass_flow, molar_flow or energy.");
        quantity["enum"] = new[] { "temperature", "pressure", "mass_flow", "molar_flow", "energy" };
        var schema = Schema(new()
        {
            ["quantity"] = quantity,
            ["value"] = Prop("number", "The value to convert."),
            ["from"] = Prop("string", "The unit to convert from, e.g. C, kPa, kg/h, kmol/h, kW."),
            ["to"] = Prop("string", "The unit to convert to.")
        }, "quantity", "value", "from", "to");

        AddLocalTool("convert_units",
            "Convert a process quantity between units. Temperature: C, K, F, R. Pressure: Pa, kPa, MPa, bar, atm, psi. " +
            "Mass flow: kg/s, kg/h, g/s, lb/h, t/h. Molar flow: mol/s, kmol/s, kmol/h, lbmol/h. " +
            "Energy: W, kW, MW, kcal/h, BTU/h.",
            schema, false,
            (args, ct) =>
            {
                var kind = (Str(args, "quantity") ?? "").Trim().ToLowerInvariant();
                var from = (Str(args, "from") ?? "").Trim().ToLowerInvariant();
                var to = (Str(args, "to") ?? "").Trim().ToLowerInvariant();
                var value = Num(args, "value");
                if (!value.HasValue)
                    return Task.FromResult((false, JsonSerializer.Serialize(new { error = "value is required" })));

                try
                {
                    var result = FromBase(kind, to, ToBase(kind, from, value.Value));
                    var payload = JsonSerializer.Serialize(new
                    {
                        quantity = kind,
                        value = value.Value,
                        from,
                        to,
                        result
                    });
                    return Task.FromResult((true, payload));
                }
                catch (Exception ex)
                {
                    return Task.FromResult((false, JsonSerializer.Serialize(new { error = ex.Message })));
                }
            });
    }

    private static double ToBase(string quantity, string unit, double value)
    {
        if (quantity == "temperature")
        {
            return unit switch
            {
                "c" or "°c" or "celsius" => value + 273.15,
                "k" or "kelvin" => value,
                "f" or "°f" or "fahrenheit" => (value - 32.0) * 5.0 / 9.0 + 273.15,
                "r" or "rankine" => value * 5.0 / 9.0,
                _ => throw new ArgumentException($"unknown temperature unit '{unit}'")
            };
        }
        return value * UnitFactor(quantity, unit);
    }

    private static double FromBase(string quantity, string unit, double value)
    {
        if (quantity == "temperature")
        {
            return unit switch
            {
                "c" or "°c" or "celsius" => value - 273.15,
                "k" or "kelvin" => value,
                "f" or "°f" or "fahrenheit" => (value - 273.15) * 9.0 / 5.0 + 32.0,
                "r" or "rankine" => value * 9.0 / 5.0,
                _ => throw new ArgumentException($"unknown temperature unit '{unit}'")
            };
        }
        return value / UnitFactor(quantity, unit);
    }

    private static double UnitFactor(string quantity, string unit)
    {
        switch (quantity)
        {
            case "pressure":
                return unit switch
                {
                    "pa" => 1.0,
                    "kpa" => 1e3,
                    "mpa" => 1e6,
                    "bar" => 1e5,
                    "atm" => 101325.0,
                    "psi" => 6894.757293168,
                    _ => throw new ArgumentException($"unknown pressure unit '{unit}'")
                };
            case "mass_flow":
                return unit switch
                {
                    "kg/s" => 1.0,
                    "kg/h" => 1.0 / 3600.0,
                    "g/s" => 0.001,
                    "lb/h" => 0.45359237 / 3600.0,
                    "t/h" => 1000.0 / 3600.0,
                    _ => throw new ArgumentException($"unknown mass-flow unit '{unit}'")
                };
            case "molar_flow":
                return unit switch
                {
                    "mol/s" => 1.0,
                    "kmol/s" => 1000.0,
                    "kmol/h" => 1000.0 / 3600.0,
                    "lbmol/s" => 453.59237,
                    "lbmol/h" => 453.59237 / 3600.0,
                    _ => throw new ArgumentException($"unknown molar-flow unit '{unit}'")
                };
            case "energy":
                return unit switch
                {
                    "w" => 1.0,
                    "kw" => 1e3,
                    "mw" => 1e6,
                    "kcal/h" => 4186.8 / 3600.0,
                    "btu/h" => 1055.05585262 / 3600.0,
                    _ => throw new ArgumentException($"unknown energy unit '{unit}'")
                };
            default:
                throw new ArgumentException($"unknown quantity '{quantity}'");
        }
    }

    /// <summary>Extension point for tools that do not come from MCP or the bridge.</summary>
    public void AddLocalTool(
        string name,
        string description,
        JsonElement schema,
        bool isWrite,
        Func<JsonElement, CancellationToken, Task<(bool ok, string body)>> run)
    {
        var definition = new ToolDef(name, description, schema, "local", isWrite);
        _live[name] = new LiveTool(definition, run);
        lock (_defsLock) _defs.Add(definition);
    }

    public async ValueTask DisposeAsync()
    {
        await _mcp.DisposeAsync();
    }
}
