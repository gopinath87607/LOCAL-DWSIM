(() => {
  const $ = (id) => document.getElementById(id);

  const messagesEl = $('messages');
  const welcomeEl = $('welcome');
  const inputEl = $('input');
  const sendBtn = $('sendBtn');
  const stopBtn = $('stopBtn');
  const micBtn = $('micBtn');
  const profileSelect = $('profileSelect');
  const settingsBtn = $('settingsBtn');
  const settingsModal = $('settingsModal');
  const mcpStatusEl = $('mcpStatus');
  const liveStatusEl = $('liveStatus');
  const voiceStatusEl = $('voiceStatus');

  const state = {
    status: null,
    config: null,
    profiles: [],
    editing: 0,
    history: [],
    streaming: false,
    controller: null,
    currentTextEl: null,
    assistantText: '',
    recordingId: null,
    toolCards: new Map(),
    renderScheduled: false
  };

  // ── helpers ──────────────────────────────────────────────────────────────────────────────

  function escapeHtml(text) {
    return String(text).replace(/[&<>"']/g, (c) => ({
      '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;'
    }[c]));
  }

  function renderText(text) {
    let h = escapeHtml(text);
    h = h.replace(/`([^`\n]+)`/g, '<code>$1</code>');
    h = h.replace(/\*\*([^*]+)\*\*/g, '<strong>$1</strong>');
    h = h.replace(/(^|\s)\*([^*\n]+)\*/g, '$1<em>$2</em>');
    h = h.replace(/^### (.*)$/gm, '<h3>$1</h3>');
    h = h.replace(/^## (.*)$/gm, '<h2>$1</h2>');
    h = h.replace(/^# (.*)$/gm, '<h1>$1</h1>');
    h = h.replace(/^[-*] (.*)$/gm, '<li>$1</li>');
    h = h.replace(/(<li>[\s\S]*?<\/li>)/g, '<ul>$1</ul>');
    h = h.replace(/\n/g, '<br>');
    return h;
  }

  function renderMarkdown(markdown) {
    if (!markdown) return '';
    const parts = [];
    const fence = /```(\w*)\n([\s\S]*?)```/g;
    let last = 0;
    let match;
    while ((match = fence.exec(markdown)) !== null) {
      parts.push(renderText(markdown.slice(last, match.index)));
      parts.push('<pre><code>' + escapeHtml(match[2]) + '</code></pre>');
      last = match.index + match[0].length;
    }
    parts.push(renderText(markdown.slice(last)));
    return parts.join('');
  }

  function scheduleRender(element) {
    if (state.renderScheduled) return;
    state.renderScheduled = true;
    requestAnimationFrame(() => {
      state.renderScheduled = false;
      element.innerHTML = renderMarkdown(element.dataset.raw || '');
      scrollToBottom();
    });
  }

  function scrollToBottom() {
    messagesEl.scrollTop = messagesEl.scrollHeight;
  }

  async function api(path, options = {}) {
    const response = await fetch(path, options);
    const type = response.headers.get('content-type') || '';
    const body = type.includes('application/json') ? await response.json() : await response.text();
    if (!response.ok) {
      const message = (body && (body.error || body.message)) || response.statusText || ('HTTP ' + response.status);
      throw new Error(message);
    }
    return body;
  }

  function postJson(path, payload) {
    return api(path, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload)
    });
  }

  function hideWelcome() {
    if (welcomeEl) welcomeEl.classList.add('hidden');
  }

  function addUserMessage(text) {
    hideWelcome();
    const wrap = document.createElement('div');
    wrap.className = 'message user';
    const bubble = document.createElement('div');
    bubble.className = 'bubble';
    bubble.textContent = text;
    wrap.appendChild(bubble);
    messagesEl.appendChild(wrap);
    scrollToBottom();
  }

  function createAssistantContent() {
    const wrap = document.createElement('div');
    wrap.className = 'message assistant';
    const bubble = document.createElement('div');
    bubble.className = 'bubble';
    const content = document.createElement('div');
    bubble.appendChild(content);
    const actions = document.createElement('div');
    actions.className = 'assistant-actions';
    const speak = document.createElement('button');
    speak.type = 'button';
    speak.textContent = 'Speak';
    speak.addEventListener('click', () => speakText(content.textContent || '', speak));
    actions.appendChild(speak);
    bubble.appendChild(actions);
    wrap.appendChild(bubble);
    messagesEl.appendChild(wrap);
    return content;
  }

  function addError(message) {
    const wrap = document.createElement('div');
    wrap.className = 'message assistant';
    const bubble = document.createElement('div');
    bubble.className = 'bubble error-bubble';
    bubble.textContent = message;
    wrap.appendChild(bubble);
    messagesEl.appendChild(wrap);
    scrollToBottom();
  }

  function addThinking(text) {
    let details = document.querySelector('.thinking.current');
    if (!details) {
      details = document.createElement('details');
      details.className = 'thinking current';
      const summary = document.createElement('summary');
      summary.textContent = 'Reasoning';
      const pre = document.createElement('pre');
      details.appendChild(summary);
      details.appendChild(pre);
      messagesEl.appendChild(details);
    }
    const pre = details.querySelector('pre');
    pre.textContent += text;
    scrollToBottom();
  }

  // ── tool cards ──────────────────────────────────────────────────────────────────────────

  function prettyJson(text) {
    try { return JSON.stringify(JSON.parse(text), null, 2); }
    catch { return text; }
  }

  function addToolCard(event) {
    const card = document.createElement('div');
    card.className = 'tool-card';
    card.dataset.toolId = event.id;

    const head = document.createElement('div');
    head.className = 'tool-head';
    const name = document.createElement('span');
    name.className = 'tool-name';
    name.textContent = event.name;
    const stateEl = document.createElement('span');
    stateEl.className = 'tool-state';
    stateEl.textContent = 'running…';
    head.appendChild(name);
    head.appendChild(stateEl);
    head.addEventListener('click', () => card.classList.toggle('open'));

    const body = document.createElement('div');
    body.className = 'tool-body';
    const argsLabel = document.createElement('label');
    argsLabel.textContent = 'Arguments';
    const args = document.createElement('pre');
    args.textContent = prettyJson(event.arguments || '{}');
    body.appendChild(argsLabel);
    body.appendChild(args);

    card.appendChild(head);
    card.appendChild(body);
    messagesEl.appendChild(card);
    state.toolCards.set(event.id, card);
    scrollToBottom();
  }

  function finishToolCard(event) {
    const card = state.toolCards.get(event.id) ||
      Array.from(messagesEl.querySelectorAll('.tool-card')).find((c) => c.dataset.toolId === event.id);
    if (!card) return;
    card.classList.toggle('ok', !!event.ok);
    card.classList.toggle('error', !event.ok);
    const stateEl = card.querySelector('.tool-state');
    if (stateEl) stateEl.textContent = event.ok ? 'ok' : 'error';

    const body = card.querySelector('.tool-body');
    const label = document.createElement('label');
    label.textContent = 'Result';
    const pre = document.createElement('pre');
    pre.textContent = event.content || '';
    body.appendChild(label);
    body.appendChild(pre);
    scrollToBottom();
  }

  // ── chat streaming ──────────────────────────────────────────────────────────────────────

  function handleSseChunk(chunk) {
    for (const line of chunk.split('\n')) {
      if (!line.startsWith('data:')) continue;
      const data = line.slice(5).trim();
      if (!data) continue;
      let event;
      try { event = JSON.parse(data); }
      catch { continue; }

      switch (event.type) {
        case 'text': {
          state.assistantText += event.text;
          if (!state.currentTextEl) state.currentTextEl = createAssistantContent();
          state.currentTextEl.dataset.raw = (state.currentTextEl.dataset.raw || '') + event.text;
          scheduleRender(state.currentTextEl);
          break;
        }
        case 'thinking':
          addThinking(event.text);
          break;
        case 'tool_start':
          state.currentTextEl = null;
          addToolCard(event);
          break;
        case 'tool_end':
          finishToolCard(event);
          break;
        case 'error':
          addError(event.message || 'The assistant failed.');
          break;
        case 'done':
        case 'end':
          break;
        default:
          break;
      }
    }
  }

  async function send() {
    const text = inputEl.value.trim();
    if (!text || state.streaming) return;

    inputEl.value = '';
    autoGrow();
    addUserMessage(text);
    state.history.push({ role: 'user', content: text });

    state.streaming = true;
    state.assistantText = '';
    state.currentTextEl = null;
    state.toolCards.clear();
    document.querySelectorAll('.thinking.current').forEach((el) => el.classList.remove('current'));
    sendBtn.classList.add('hidden');
    stopBtn.classList.remove('hidden');
    state.controller = new AbortController();

    try {
      const response = await fetch('/api/chat', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          messages: state.history,
          profile: profileSelect.value || undefined,
          useTools: true
        }),
        signal: state.controller.signal
      });

      if (!response.ok) {
        const detail = await response.text();
        throw new Error(detail || ('HTTP ' + response.status));
      }

      const reader = response.body.getReader();
      const decoder = new TextDecoder();
      let buffer = '';

      while (true) {
        const { done, value } = await reader.read();
        if (done) break;
        buffer += decoder.decode(value, { stream: true });
        let index;
        while ((index = buffer.indexOf('\n\n')) >= 0) {
          const chunk = buffer.slice(0, index);
          buffer = buffer.slice(index + 2);
          handleSseChunk(chunk);
        }
      }
      if (buffer.trim()) handleSseChunk(buffer);
    } catch (error) {
      if (error.name !== 'AbortError') addError(error.message || String(error));
    } finally {
      finishTurn();
    }
  }

  function finishTurn() {
    state.streaming = false;
    state.controller = null;
    sendBtn.classList.remove('hidden');
    stopBtn.classList.add('hidden');
    state.currentTextEl = null;
    if (state.assistantText.trim()) {
      state.history.push({ role: 'assistant', content: state.assistantText.trim() });
    }
    loadStatus();
  }

  function stopStreaming() {
    if (state.controller) state.controller.abort();
  }

  // ── voice ───────────────────────────────────────────────────────────────────────────────

  async function toggleMic() {
    if (state.recordingId) {
      const id = state.recordingId;
      state.recordingId = null;
      micBtn.classList.remove('recording');
      micBtn.textContent = '…';
      micBtn.disabled = true;
      try {
        const result = await postJson('/api/voice/record/stop', { id });
        if (result.text) {
          inputEl.value = (inputEl.value ? inputEl.value + ' ' : '') + result.text;
          autoGrow();
          inputEl.focus();
        }
      } catch (error) {
        addError('Transcription failed: ' + error.message);
      } finally {
        micBtn.disabled = false;
        micBtn.textContent = '\u{1F3A4}';
      }
      return;
    }

    try {
      const result = await postJson('/api/voice/record/start', {});
      if (!result.id) throw new Error(result.error || 'the recorder did not start');
      state.recordingId = result.id;
      micBtn.classList.add('recording');
      micBtn.textContent = '⏹';
    } catch (error) {
      addError('Microphone: ' + error.message);
    }
  }

  async function speakText(text, button) {
    if (!text.trim()) return;
    button.disabled = true;
    button.textContent = '…';
    try {
      const response = await fetch('/api/voice/speak', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ text })
      });
      if (!response.ok) {
        const type = response.headers.get('content-type') || '';
        const detail = type.includes('json') ? (await response.json()).error : await response.text();
        throw new Error(detail || ('HTTP ' + response.status));
      }
      const blob = await response.blob();
      const url = URL.createObjectURL(blob);
      const audio = new Audio(url);
      audio.onended = () => URL.revokeObjectURL(url);
      audio.onerror = () => URL.revokeObjectURL(url);
      await audio.play();
    } catch (error) {
      addError('Speech playback failed: ' + error.message);
    } finally {
      button.disabled = false;
      button.textContent = 'Speak';
    }
  }

  async function checkVoice() {
    if (!state.status || !state.status.voice || !state.status.voice.enabled) {
      voiceStatusEl.textContent = 'Voice: off';
      voiceStatusEl.className = 'status-pill';
      return;
    }
    try {
      const result = await api('/api/voice/health');
      voiceStatusEl.textContent = 'Voice: ' + (result.ok ? 'ready' : 'offline');
      voiceStatusEl.className = 'status-pill ' + (result.ok ? 'ok' : 'bad');
    } catch {
      voiceStatusEl.textContent = 'Voice: offline';
      voiceStatusEl.className = 'status-pill bad';
    }
  }

  // ── settings ────────────────────────────────────────────────────────────────────────────

  function fillProfileEditor() {
    const profile = state.profiles[state.editing];
    const disabled = !profile;
    ['cfgName', 'cfgProtocol', 'cfgBaseUrl', 'cfgModel', 'cfgApiKey', 'cfgApiKeyEnv', 'cfgMaxTokens']
      .forEach((id) => { $(id).disabled = disabled; });
    if (!profile) return;

    $('cfgName').value = profile.name || '';
    $('cfgProtocol').value = profile.protocol || 'openai';
    $('cfgBaseUrl').value = profile.baseUrl || '';
    $('cfgModel').value = profile.model || '';
    $('cfgApiKey').value = '';
    $('cfgApiKey').placeholder = profile.hasKey ? 'stored — leave blank to keep' : 'not set';
    $('cfgApiKeyEnv').value = profile.apiKeyEnv || '';
    $('cfgMaxTokens').value = profile.maxTokens || 8192;

    const select = $('cfgProfileSelect');
    select.innerHTML = '';
    state.profiles.forEach((p, index) => {
      const option = document.createElement('option');
      option.value = String(index);
      option.textContent = p.name + ' · ' + p.protocol;
      select.appendChild(option);
    });
    select.value = String(state.editing);
  }

  function readProfileEditor() {
    const profile = state.profiles[state.editing];
    if (!profile) return;
    profile.name = $('cfgName').value.trim();
    profile.protocol = $('cfgProtocol').value;
    profile.baseUrl = $('cfgBaseUrl').value.trim();
    profile.model = $('cfgModel').value.trim();
    const key = $('cfgApiKey').value.trim();
    if (key) profile.apiKey = key;
    profile.apiKeyEnv = $('cfgApiKeyEnv').value.trim();
    profile.maxTokens = Number($('cfgMaxTokens').value) || 8192;
  }

  async function openSettings() {
    try {
      state.config = await api('/api/config');
      state.profiles = (state.config.profiles || []).map((p) => ({ ...p, apiKey: '' }));
      state.editing = Math.max(0, state.profiles.findIndex(
        (p) => p.name === state.config.activeProfile));
      if (state.editing < 0) state.editing = 0;

      const voice = state.config.voice || {};
      $('cfgVoiceEnabled').checked = voice.enabled !== false;
      $('cfgSttUrl').value = voice.sttUrl || '';
      $('cfgTtsUrl').value = voice.ttsUrl || '';
      $('cfgTtsVoice').value = voice.ttsVoice || 'af_sarah';
      $('cfgTtsSpeed').value = voice.ttsSpeed || 1;

      const mcp = state.config.mcp || {};
      $('cfgMcpEnabled').checked = mcp.enabled !== false;
      $('cfgMcpDll').value = mcp.serverDll || '';
      $('cfgBridgeUrl').value = (state.config.bridge && state.config.bridge.url) || 'http://127.0.0.1:5002';
      $('cfgUseTools').checked = state.config.useTools !== false;
      $('cfgMaxRounds').value = state.config.maxToolRounds || 16;
      $('cfgSystemPrompt').value = state.config.systemPrompt || '';
      $('cfgConfigPath').textContent = state.config.configPath || '';
      $('voiceTestResult').textContent = '';

      fillProfileEditor();
      settingsModal.classList.remove('hidden');
    } catch (error) {
      addError('Could not load settings: ' + error.message);
    }
  }

  function closeSettings() {
    settingsModal.classList.add('hidden');
  }

  async function saveSettings() {
    readProfileEditor();
    const active = state.profiles[state.editing];
    const payload = {
      activeProfile: active ? active.name : state.config.activeProfile,
      profiles: state.profiles.map((p) => ({
        name: p.name,
        protocol: p.protocol,
        baseUrl: p.baseUrl,
        model: p.model,
        apiKey: p.apiKey || '',
        apiKeyEnv: p.apiKeyEnv || '',
        maxTokens: Number(p.maxTokens) || 8192,
        isLocal: !!p.isLocal
      })),
      voice: {
        enabled: $('cfgVoiceEnabled').checked,
        sttUrl: $('cfgSttUrl').value.trim(),
        ttsUrl: $('cfgTtsUrl').value.trim(),
        ttsVoice: $('cfgTtsVoice').value.trim(),
        ttsSpeed: Number($('cfgTtsSpeed').value) || 1,
        recordCommand: 'arecord'
      },
      mcp: {
        enabled: $('cfgMcpEnabled').checked,
        command: '',
        serverDll: $('cfgMcpDll').value.trim(),
        workingDirectory: ''
      },
      bridge: {
        enabled: true,
        url: $('cfgBridgeUrl').value.trim() || 'http://127.0.0.1:5002'
      },
      systemPrompt: $('cfgSystemPrompt').value,
      useTools: $('cfgUseTools').checked,
      maxToolRounds: Number($('cfgMaxRounds').value) || 16
    };

    try {
      await postJson('/api/config', payload);
      closeSettings();
      await loadStatus();
      await checkVoice();
    } catch (error) {
      addError('Could not save settings: ' + error.message);
    }
  }

  async function testVoice() {
    $('voiceTestResult').textContent = 'checking…';
    try {
      const result = await api('/api/voice/health');
      $('voiceTestResult').textContent = result.ok ? 'voice server reachable' : 'voice server not reachable';
    } catch (error) {
      $('voiceTestResult').textContent = error.message;
    }
  }

  // ── status / profile ────────────────────────────────────────────────────────────────────

  async function loadStatus() {
    try {
      const previous = profileSelect.value;
      const status = await api('/api/status');
      state.status = status;

      mcpStatusEl.textContent = 'MCP: ' + status.mcp;
      mcpStatusEl.className = 'status-pill ' +
        (status.mcp.startsWith('ready') ? 'ok' : status.mcp.startsWith('failed') ? 'bad' : 'warn');
      liveStatusEl.textContent = 'Flowsheet: ' + status.live;
      liveStatusEl.className = 'status-pill ' + (status.live === 'ready' ? 'ok' : 'warn');

      profileSelect.innerHTML = '';
      (status.profiles || []).forEach((profile) => {
        const option = document.createElement('option');
        option.value = profile.name;
        option.textContent = profile.name;
        profileSelect.appendChild(option);
      });
      const wanted = status.profiles.some((p) => p.name === previous)
        ? previous
        : status.activeProfile;
      if (wanted) profileSelect.value = wanted;

      await checkVoice();
    } catch (error) {
      mcpStatusEl.textContent = 'MCP: server unreachable';
      mcpStatusEl.className = 'status-pill bad';
    }
  }

  // ── input handling ──────────────────────────────────────────────────────────────────────

  function autoGrow() {
    inputEl.style.height = 'auto';
    inputEl.style.height = Math.min(inputEl.scrollHeight, 160) + 'px';
  }

  function bind() {
    sendBtn.addEventListener('click', send);
    stopBtn.addEventListener('click', stopStreaming);
    micBtn.addEventListener('click', toggleMic);
    settingsBtn.addEventListener('click', openSettings);
    $('closeSettings').addEventListener('click', closeSettings);
    $('saveSettings').addEventListener('click', saveSettings);
    $('testVoice').addEventListener('click', testVoice);
    $('cfgProfileSelect').addEventListener('change', (event) => {
      readProfileEditor();
      state.editing = Number(event.target.value) || 0;
      fillProfileEditor();
    });
    $('addProfile').addEventListener('click', () => {
      readProfileEditor();
      state.profiles.push({
        name: 'New profile', protocol: 'openai', baseUrl: 'http://127.0.0.1:8000/v1',
        model: '', apiKey: '', apiKeyEnv: '', maxTokens: 8192, isLocal: true, hasKey: false
      });
      state.editing = state.profiles.length - 1;
      fillProfileEditor();
    });
    $('deleteProfile').addEventListener('click', () => {
      if (state.profiles.length <= 1) return;
      state.profiles.splice(state.editing, 1);
      state.editing = Math.max(0, state.editing - 1);
      fillProfileEditor();
    });
    settingsModal.addEventListener('click', (event) => {
      if (event.target === settingsModal) closeSettings();
    });

    inputEl.addEventListener('input', autoGrow);
    inputEl.addEventListener('keydown', (event) => {
      if (event.key === 'Enter' && !event.shiftKey) {
        event.preventDefault();
        send();
      }
    });
    document.querySelectorAll('.chip').forEach((chip) => {
      chip.addEventListener('click', () => {
        inputEl.value = chip.dataset.prompt || chip.textContent;
        send();
      });
    });
  }

  bind();
  loadStatus();
  setInterval(loadStatus, 25000);
})();
