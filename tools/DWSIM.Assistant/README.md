# DWSIM Assistant (open)

The open, cross-platform replacement for the proprietary assistant server the AI Assistant
extension normally launches. It keeps the same local contract — a web page on port 5834 behind
the per-launch `DWSIM_ASSISTANT_TOKEN` — and adds:

- **Two wire protocols.** Anthropic Messages (the official C# SDK) and OpenAI Chat Completions
  (plain HTTP). Any server that speaks either protocol works: the Claude API, OpenAI, Maya,
  llama.cpp / llama-server, llama-swap, Ollama, vLLM, LM Studio, OpenRouter, and local
  Anthropic-compatible proxies.
- **Every tool.** The 58 tools of `DWSIM.MCPServer` (spawned over stdio) plus 24 tools for the
  **live flowsheet** through the extension's bridge on port 5002, plus local tools such as
  `convert_units`.
- **Voice.** Push-to-talk recording with `arecord`, transcription and Kokoro speech through any
  OpenAI-compatible audio endpoint (the default is `voice_server_gpu3.py` on port 8000).

## Run it

```bash
dotnet run --project tools/DWSIM.Assistant -c Release
```

Then open the DWSIM **Tools → DWSIM Assistant** menu entry. The extension finds this server in a
development checkout, starts it if it is not already listening, and opens the page in the
right-hand WebView dock with the flowsheet bridge token.

The server listens on `http://localhost:5834` (`DWSIM_ASSISTANT_URL` overrides it). Settings are
stored in `~/.config/DWSIM/assistant.json`; `DWSIM_ASSISTANT_CONFIG` points at another file, which
is useful for tests.

## Profiles and keys

Settings → Model profile selects the endpoint. Profiles are just protocol + base URL + model:

| Server | Protocol | Base URL | Notes |
|---|---|---|---|
| Claude API | anthropic | `https://api.anthropic.com` | key from `ANTHROPIC_API_KEY` or the profile |
| Maya / Strata | openai | `http://127.0.0.1:8080/v1` | model `deepseek-v4.1-flash`; also speaks `/v1/messages` |
| OpenAI | openai | `https://api.openai.com/v1` | key from `OPENAI_API_KEY` |
| llama.cpp / llama-swap | openai | e.g. `http://127.0.0.1:8081/v1` | server must run with `--jinja` for tool calls |
| Ollama | openai | `http://127.0.0.1:11434/v1` | model name as Ollama reports it |
| Anthropic-compatible proxy | anthropic | its origin (no `/v1`) | |

Keys stay in the settings file (mode 600 where the OS allows) or in the named environment
variable; they are never sent anywhere except the configured endpoint.

## Voice

The defaults point at `voice_server_gpu3.py`:

```bash
cd ~ && source voice_env/bin/activate && CUDA_VISIBLE_DEVICES=2 python3 voice_server_gpu3.py
```

- `POST /v1/audio/transcriptions` (multipart `file`) returns `{"text": ...}`.
- `POST /v1/audio/speech` (JSON `text`, `voice`, `speed`) returns a WAV.
- The mic button records through `arecord` and posts the WAV to the assistant, so it works in
  WebKitGTK without a media-permission dialog.

Any Whisper/TTS server with the same OpenAI-compatible shape can replace it in Settings.

## Layout

| Path | What it is |
|---|---|
| `Program.cs` | HTTP endpoints, SSE chat stream, voice proxying, static page |
| `AssistantRuntime.cs` | config ownership, provider selection, the chat loop |
| `Providers/OpenAIProvider.cs` | Chat Completions streaming and tool calls |
| `Providers/AnthropicProvider.cs` | Messages streaming, thinking blocks, tool_use |
| `Tools/McpClient.cs` | line-delimited JSON-RPC to `dwsim-mcp --stdio` |
| `Tools/LiveBridgeClient.cs` | the port-5002 flowsheet bridge with `X-DWSIM-Token` |
| `Tools/ToolGateway.cs` | merges MCP, live and local tools; executes calls |
| `wwwroot/` | the chat page shown in the dock |

## Safety

The model can call tools that modify the open flowsheet. The tool cards show every call and its
result; **Stop** cancels the turn. Editing tools are marked in `/api/tools`. A future revision
adds per-call approval; the server currently leaves confirmation to the prompt and the Stop
button.
