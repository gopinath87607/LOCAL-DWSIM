## LOCAL-DWSIM - Local Process Simulator
Copyright 2008-2026 Daniel Wagner Oliveira de Medeiros and contributors

LOCAL-DWSIM is a local build of DWSIM for modeling, simulating, and optimizing steady-state
and dynamic chemical processes, with a native AI assistant beside the flowsheet canvas.

It is based on the open-source DWSIM project created by **Daniel Wagner Oliveira de Medeiros
(DanWBR)** and developed with contributions from the DWSIM community. All credit for the
simulation engine, unit operations, thermodynamics and original user interface belongs to them.

- Original project: https://dwsim.org
- Upstream source: https://github.com/DanWBR/dwsim10

### License

LOCAL-DWSIM is distributed under the same licence as DWSIM, the GNU General Public License
(GPL) Version 3. The original copyright notices and third-party acknowledgements are retained.

See [LICENSE](LICENSE) for the full licence and [NOTICE.md](NOTICE.md) for the modification
notice and attribution. The complete corresponding source is this repository; if you
redistribute binaries, point recipients here.

LOCAL-DWSIM is not affiliated with, sponsored by, or endorsed by the DWSIM project or its
author.

### Supported Operating Systems

- Windows (x64/arm64)
- Linux (x64/arm64)
- macOS (x64/arm64)

## Building

```
git clone --recursive https://github.com/gopinath87607/LOCAL-DWSIM
```

```
dotnet build DWSIM.slnx
```

```
dotnet run --project ui/DWSIM.UI.Desktop.Avalonia
```

A flowsheet path on the command line opens as the first document.

## Layout

| Folder | What is in it |
|---|---|
| `engine/` | The simulator: interfaces, thermodynamics, unit operations, the flowsheet and its solver, the automation and fluent APIs |
| `ui/` | The desktop application, written in Avalonia |
| `external/` | Third-party source, as submodules |
| `lib/` | Managed assemblies that are not on NuGet, with a note on each |
| `tests/` | The test suites and the sample flowsheets they run |
| `packaging/` | The scripts that turn a publish into a `.deb`, an `.app` and a DMG |
| `tools/` | Programs that are not the application: the MCP server, and build-time helpers |
| `docs/` | Notes that outlive a commit message |

Sixty-three projects. Every assembly is versioned `10.2.0.0` from `Directory.Build.props`;
third-party source under `external/` keeps the version its author gave it.

## Testing

```
dotnet test DWSIM.slnx
```

Seven suites, two hundred and eleven tests: the linear programming solver, the settings file,
the analytical thermodynamic derivatives against numerical ones, the managed IPOPT solver, its
linear algebra and its façade, the fluent API, and the engine smoke tests, which load the
compound databases, register the property packages, and load and solve the fourteen sample
flowsheets under `tests/flowsheets`.

All fourteen sample flowsheets solve. The two liquid-liquid extraction samples are also
checked with perturbed initial stage temperatures, component balances, column-model energy
balances and stage equilibrium checks.

## The MCP server

`tools/DWSIM.MCPServer` exposes the flowsheet, the streams, the unit operations, the
thermodynamics and the solver as twenty-seven Model Context Protocol tools, over stdio or over
HTTP with server-sent events, so an assistant can build and solve a simulation.

```
dotnet run --project tools/DWSIM.MCPServer -- --stdio
```

`--http --port 5000` serves the same tools over SSE instead. It sits on the automation and fluent
APIs and on nothing else.