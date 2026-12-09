using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using AgentDeck.Core;
using AgentDeck.Deck;
using AgentDeck.Dictation;
using AgentDeck.Native;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace AgentDeck;

/// <summary>
/// The app shell: a native window hosting the web UI (sidebar, tabs, xterm.js panes), the bridge between
/// that UI and the terminals, plus the Stream Deck, dictation, global shortcut and tray icon.
/// Closing the window hides it to the tray; everything keeps running until Quit.
/// </summary>
sealed class MainWindow : Window, IDeckActions, IControlActions
{
    const int ChromeRgb = 0x161616;
    static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    readonly WebView2 _web = new() { DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 12, 12, 12) };
    readonly ProjectStore _projects = new();
    readonly TranscriptStore _transcripts = new();
    readonly WorkflowStore _workflows = new();
    readonly DictionaryStore _dictionary = new();
    readonly AgentSettings _agentSettings = new();
    readonly OpenAiClient _openai = new(Env.Get("OPENAI_API_KEY"));
    readonly ClaudeClient _claude = new(Env.Get("ANTHROPIC_API_KEY"));
    readonly SessionManager _sessions;
    readonly SessionAnalyzer _analyzer;
    readonly DictationService _dictation;
    readonly DeckController _deck;
    readonly RevenueFeed _revenue = new();
    readonly TrayIcon _tray;
    readonly ModifierHotkey _hotkey;
    readonly ControlServer _control;
    readonly ConcurrentDictionary<string, int> _activeSession = new();
    readonly Dictionary<int, StringBuilder> _pendingOutput = [];
    readonly List<string> _outbox = [];
    readonly DispatcherTimer _flushTimer;
    readonly DispatcherTimer _branchTimer;
    Dictionary<string, string?> _branches = [];
    bool _webReady, _stateQueued, _quitting, _hideWhenReady;
    IntPtr _hwnd;

    public MainWindow(bool startHidden)
    {
        Title = "AgentDeck";
        Width = 1400;
        Height = 860;
        MinWidth = 640;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x16, 0x16, 0x16));
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        if (File.Exists(iconPath)) Icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri(iconPath));
        Content = _web;

        _sessions = new SessionManager(_openai);
        _analyzer = new SessionAnalyzer(_sessions, _openai, new TypeSafeClient(Env.Get("TYPESAFE_AI_API_KEY")));
        _sessions.Output += OnSessionOutput;
        _sessions.Exited += s => Dispatcher.BeginInvoke(() => Post(new { t = "exited", id = s.Id }));
        _sessions.Changed += QueueState;
        _sessions.Finished += s => Dispatcher.BeginInvoke(() => OnSessionFinished(s));
        _sessions.WorkingChanged += ids => Dispatcher.BeginInvoke(() => Post(new { t = "working", ids }));
        Activated += (_, _) =>
        {
            // Coming back to the window counts as seeing the terminal on screen.
            if (_projects.SelectedId is { } pid && ActiveSessionId(pid) is { } sid) _sessions.MarkSeen(sid);
        };

        _transcripts.Changed += () => Dispatcher.BeginInvoke(PushTranscripts);
        _dictionary.Changed += () => Dispatcher.BeginInvoke(PushDictionary);
        _dictation = new DictationService(Env.Get("SONIOX_API_KEY"), _claude, _openai, _transcripts, _dictionary,
                                          CaptureDictationTarget, DeliverDictationAsync);
        _workflows.Changed += () => Dispatcher.BeginInvoke(PushWorkflows);
        _agentSettings.Changed += () => Dispatcher.BeginInvoke(PushAgents);
        AgentCatalog.Changed += () => Dispatcher.BeginInvoke(PushAgentOptions);
        AgentCatalog.Refresh();
        _deck = new DeckController(_projects, _sessions, _dictation, _transcripts, _workflows, _revenue, _agentSettings, this);
        _hotkey = new ModifierHotkey(() => Dispatcher.BeginInvoke(_dictation.Toggle));
        _tray = new TrayIcon(ShowFromTray, Quit);

        FirstRunSetup();
        PastedImages.DeleteAll(); // left over if the last run was killed rather than quit

        _flushTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(8), DispatcherPriority.Normal, (_, _) => FlushOutput(), Dispatcher);
        // Poll each project's git branch so a checkout in any terminal shows up within a couple of seconds.
        _branches = ReadBranches();
        _branchTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, async (_, _) => await RefreshBranchesAsync(), Dispatcher);
        _branchTimer.Start();
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Input.UseDarkTitleBar(_hwnd, ChromeRgb);
        };
        Loaded += async (_, _) => await InitWebAsync();

        // WebView2 only initialises inside a shown window, so a background start shows it minimised and
        // off the taskbar, then hides it once the UI has loaded.
        if (startHidden)
        {
            _hideWhenReady = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            WindowState = WindowState.Minimized;
        }
        Show();

        _control = new ControlServer(Dispatcher, this, new AgentTranscripts(_sessions, id => _projects.Get(id)?.Path));
        _control.Start();
    }

    static void FirstRunSetup()
    {
        var marker = Path.Combine(Log.Dir, "first-run.done");
        if (File.Exists(marker)) return;
        TrayIcon.SetStartWithWindows(true);
        File.WriteAllText(marker, DateTime.Now.ToString("O"));
    }

    // --- window lifecycle -------------------------------------------------------

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_quitting)
        {
            e.Cancel = true; // close = back to the tray; terminals keep running
            Hide();
        }
        base.OnClosing(e);
    }

    public void ShowFromTray()
    {
        ShowInTaskbar = true;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Input.BringToFront(new WindowInteropHelper(this).Handle);
        Activate();
        _web.Focus();
    }

    void Quit()
    {
        int open = _sessions.Snapshot().Length;
        if (open > 0)
        {
            ShowFromTray();
            var answer = MessageBox.Show(this, $"Quit AgentDeck and close {open} running terminal{(open == 1 ? "" : "s")}?",
                                         "AgentDeck", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (answer != MessageBoxResult.OK) return;
        }
        _quitting = true;
        Log.Info("Quitting");
        _flushTimer.Stop();
        _control.Dispose();
        _hotkey.Dispose();
        _deck.Dispose();
        _revenue.Dispose();
        _sessions.CloseAll();
        PastedImages.DeleteAll();
        _tray.Dispose();
        Close();
        Application.Current.Shutdown();
    }

    // --- web UI -----------------------------------------------------------------

    async Task InitWebAsync()
    {
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(Log.Dir, "WebView2"));
            await _web.EnsureCoreWebView2Async(env);
            var core = _web.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false; // no F5 reload / Ctrl+F find inside the terminal
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDevToolsEnabled = Debugger.IsAttached;
            core.SetVirtualHostNameToFolderMapping("agentdeck.example", Path.Combine(AppContext.BaseDirectory, "wwwroot"),
                                                   CoreWebView2HostResourceAccessKind.Allow);
            // Links never open inside AgentDeck: popups and navigations away from the app go to the default browser.
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                OpenInBrowser(e.Uri);
            };
            core.NavigationStarting += (_, e) =>
            {
                if (e.Uri.StartsWith("https://agentdeck.example/", StringComparison.OrdinalIgnoreCase)) return;
                e.Cancel = true;
                OpenInBrowser(e.Uri);
            };
            core.PermissionRequested += (_, e) =>
            {
                if (e.PermissionKind == CoreWebView2PermissionKind.ClipboardRead) e.State = CoreWebView2PermissionState.Allow;
            };
            core.WebMessageReceived += (_, e) =>
            {
                // Files dropped on a terminal arrive as additional objects, which carry their real paths.
                if (e.AdditionalObjects is { Count: > 0 } objects)
                    OnFilesDropped(e.WebMessageAsJson, objects.OfType<CoreWebView2File>().Select(f => f.Path).ToArray());
                else
                    OnWebMessage(e.WebMessageAsJson);
            };
            core.Navigate("https://agentdeck.example/index.html");
        }
        catch (Exception ex)
        {
            Log.Error("WebView2 init", ex);
            MessageBox.Show($"Could not start the terminal view:\n{ex.Message}", "AgentDeck");
        }
    }

    void Post(object message)
    {
        var json = JsonSerializer.Serialize(message, JsonOpts);
        if (!_webReady) { _outbox.Add(json); return; }
        _web.CoreWebView2.PostWebMessageAsJson(json);
    }

    void QueueState()
    {
        if (_stateQueued) return;
        _stateQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _stateQueued = false;
            PushState();
        });
    }

    void PushState()
    {
        var sessions = _sessions.Snapshot().OrderBy(s => s.Id)
            .Select(s => new { s.Id, s.ProjectId, Agent = s.Agent.ToString().ToLowerInvariant(), s.Label, s.Done });
        Post(new
        {
            t = "state",
            projects = _projects.Snapshot(),
            selected = _projects.SelectedId,
            sessions,
            branches = _branches,
            palette = ProjectStore.Palette,
        });
    }

    Dictionary<string, string?> ReadBranches() => _projects.Snapshot().ToDictionary(p => p.Id, p => GitBranch.Of(p.Path));

    async Task RefreshBranchesAsync()
    {
        var branches = await Task.Run(ReadBranches);
        if (branches.Count == _branches.Count && branches.All(b => _branches.TryGetValue(b.Key, out var old) && old == b.Value)) return;
        _branches = branches;
        QueueState();
    }

    /// <summary>An agent (or command) finished: chime, and star it unless it's the terminal on screen right now.</summary>
    void OnSessionFinished(Session session)
    {
        if (_sessions.Get(session.Id) == null) return; // closed meanwhile
        Chime.Play();
        bool onScreen = IsActive && session.ProjectId == _projects.SelectedId && ActiveSessionId(session.ProjectId) == session.Id;
        Log.Info($"Session {session.Id} finished ({session.Label}){(onScreen ? " on screen" : "")}");
        if (onScreen) return;
        session.Done = true;
        QueueState();
    }

    void PushWorkflows() =>
        Post(new
        {
            t = "workflows",
            items = _workflows.Snapshot().Select(w => new
            {
                w.Id, w.ProjectId, w.Name, Agent = w.Agent.ToString().ToLowerInvariant(), w.Instructions, w.Color, w.Icon, w.Model, w.Effort,
            }),
        });

    void PushDictionary() => Post(new { t = "dictionary", terms = _dictionary.Snapshot() });

    void PushAgents() => Post(new { t = "agents", order = _agentSettings.Order(), disabled = _agentSettings.Disabled() });

    void PushAgentOptions() => Post(new { t = "agentOptions", agents = AgentCatalog.Current });

    void PushTranscripts() =>
        Post(new { t = "transcripts", items = _transcripts.Snapshot().Select(x => new { at = x.At.ToString("O"), x.Text }) });

    void OnSessionOutput(Session session, string data)
    {
        lock (_pendingOutput)
        {
            if (!_pendingOutput.TryGetValue(session.Id, out var sb)) _pendingOutput[session.Id] = sb = new StringBuilder();
            sb.Append(data);
        }
    }

    /// <summary>Batch terminal output into one message per session every few ms (much faster than per chunk).</summary>
    void FlushOutput()
    {
        if (!_webReady) return;
        List<(int id, string data)> batch;
        lock (_pendingOutput)
        {
            if (_pendingOutput.Count == 0) return;
            batch = _pendingOutput.Select(kv => (kv.Key, kv.Value.ToString())).ToList();
            _pendingOutput.Clear();
        }
        foreach (var (id, data) in batch) Post(new { t = "output", id, data });
    }

    /// <summary>Paste dropped files' paths into the terminal they were dropped on, like Windows Terminal does.</summary>
    void OnFilesDropped(string json, string[] paths)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.GetProperty("t").GetString() != "dropFiles" || paths.Length == 0) return;
            PastePaths(doc.RootElement.GetProperty("id").GetInt32(), paths);
        }
        catch (Exception ex) { Log.Error("drop files", ex); }
    }

    /// <summary>Ctrl+V of an image (or files copied in Explorer) in a terminal: paste the file path(s) instead.</summary>
    void PasteClipboardFiles(int id)
    {
        try { PastePaths(id, PastedImages.FromClipboard()); }
        catch (Exception ex) { Log.Error("paste image", ex); }
    }

    void PastePaths(int id, string[] paths)
    {
        if (paths.Length == 0 || _sessions.Get(id) == null) return;
        // Quote anything a shell would split or interpret; separate several paths with spaces.
        static string Quote(string p) => p.Any(c => char.IsWhiteSpace(c) || "&()[]{}^=;!'+,`~$@#%".Contains(c)) ? $"\"{p}\"" : p;
        Post(new { t = "pasteInto", id, text = string.Join(' ', paths.Select(Quote)), submit = false });
    }

    void OnWebMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var m = doc.RootElement;
            string Str(string name) => m.GetProperty(name).GetString() ?? "";
            int Int(string name) => m.GetProperty(name).GetInt32();
            string? Opt(string name) =>
                m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } x ? x : null;

            switch (Str("t"))
            {
                case "ready":
                    _webReady = true;
                    foreach (var queued in _outbox) _web.CoreWebView2.PostWebMessageAsJson(queued);
                    _outbox.Clear();
                    PushAgents();
                    PushState();
                    PushTranscripts();
                    PushWorkflows();
                    PushAgentOptions();
                    PushDictionary();
                    if (_hideWhenReady)
                    {
                        _hideWhenReady = false;
                        Hide();
                        WindowState = WindowState.Normal;
                        ShowActivated = true;
                    }
                    break;
                case "input": _sessions.Write(Int("id"), Str("data")); break;
                case "pasteImage": PasteClipboardFiles(Int("id")); break;
                case "resize": _sessions.Resize(Int("id"), Int("cols"), Int("rows")); break;
                case "title": _sessions.SetTitle(Int("id"), Str("title")); break;
                case "screen": _analyzer.OnScreen(Int("id"), Str("text")); break;
                case "close": _sessions.Close(Int("id")); break;
                case "focus":
                    var focused = _sessions.Get(Int("id"));
                    if (focused != null)
                    {
                        _activeSession[focused.ProjectId] = focused.Id;
                        _sessions.MarkSeen(focused.Id);
                    }
                    break;
                case "newSession":
                    var agent = Enum.Parse<AgentKind>(Str("agent"), ignoreCase: true);
                    var projectId = m.TryGetProperty("projectId", out var pid) ? pid.GetString() : null;
                    int? relativeTo = m.TryGetProperty("relativeTo", out var rel) && rel.ValueKind == JsonValueKind.Number ? rel.GetInt32() : null;
                    StartSession(projectId, agent, m.TryGetProperty("placement", out var pl) ? pl.GetString() ?? "tab" : "tab", relativeTo);
                    break;
                case "selectProject":
                    if (_projects.Select(Str("id"))) PushState();
                    break;
                case "addProject": AddProject(); break;
                case "saveProject":
                    var id = m.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                    var icon = IconLibrary.Exists(Opt("icon")) ? Opt("icon")! : _projects.NextIcon();
                    if (id == null) _projects.Add(Str("name"), Str("path"), Str("color"), icon);
                    else _projects.Update(id, Str("name"), Str("color"), icon);
                    PushState();
                    break;
                case "removeProject":
                    _sessions.CloseProject(Str("id"));
                    _workflows.RemoveProject(Str("id"));
                    _projects.Remove(Str("id"));
                    PushState();
                    break;
                case "saveWorkflow":
                    var wfId = m.TryGetProperty("id", out var wfIdEl) ? wfIdEl.GetString() : null;
                    var wfProject = Opt("projectId") ?? _projects.SelectedId;
                    if (wfId == null && _projects.Get(wfProject ?? "") == null) break; // new workflows need a project
                    _workflows.Save(wfId, wfProject!, Str("name"), Enum.Parse<AgentKind>(Str("agent"), ignoreCase: true), Str("instructions"),
                                    Str("color"), Opt("icon") ?? "", Opt("model"), Opt("effort"));
                    break;
                case "refreshAgentOptions": AgentCatalog.Refresh(); break;
                case "tabOrder":
                    _sessions.SetOrder(m.GetProperty("ids").EnumerateArray().Select(e => e.GetInt32()).ToArray());
                    break;
                case "saveDictionary":
                    _dictionary.Save(m.GetProperty("terms").EnumerateArray().Select(t => t.GetString() ?? ""));
                    break;
                case "saveAgents":
                    var disabled = m.TryGetProperty("disabled", out var d) ? d.EnumerateArray().Select(a => a.GetString() ?? "") : [];
                    var order = m.TryGetProperty("order", out var o) ? o.EnumerateArray().Select(a => a.GetString() ?? "") : null;
                    _agentSettings.Save(disabled, order);
                    break;
                case "deleteWorkflow": _workflows.Remove(Str("id")); break;
                case "moveWorkflow": _workflows.Move(Str("id"), Int("index")); break;
                case "runWorkflow": RunWorkflowNow(Str("id")); break;
                case "openFolder":
                    var project = _projects.Get(Str("id"));
                    if (project != null && Directory.Exists(project.Path)) Process.Start("explorer.exe", project.Path);
                    break;
                case "openUrl": OpenInBrowser(Str("uri")); break;
            }
        }
        catch (Exception ex)
        {
            Log.Error($"web message {json[..Math.Min(json.Length, 200)]}", ex);
        }
    }

    void IDeckActions.OpenUrl(string url) => OpenInBrowser(url);

    /// <summary>Open a web link in the user's default browser (http/https only: never files or other schemes).</summary>
    static void OpenInBrowser(string? uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https")) return;
        try { Process.Start(new ProcessStartInfo(parsed.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("open link", ex); }
    }

    /// <summary>Open the workflow's agent in its own project with its instructions already submitted.</summary>
    void RunWorkflowNow(string workflowId)
    {
        var workflow = _workflows.Get(workflowId);
        if (workflow == null || _projects.Get(workflow.ProjectId) is not { } project) return;
        _dictation.CancelAutoStarted(); // a workflow brings its own prompt: don't leave a launcher's mic listening
        if (_projects.Select(project.Id)) PushState();
        Log.Info($"Running workflow {workflow.Name} in {project.Name} ({workflow.Agent}, model {workflow.Model ?? "default"}, effort {workflow.Effort ?? "default"})");
        if (StartSession(project.Id, workflow.Agent, "tab", null, workflow.Name, workflow.Instructions, workflow.Model, workflow.Effort) is { } session)
        {
            Post(new { t = "activate", id = session.Id });
            ShowFromTray();
        }
    }

    Session? StartSession(string? projectId, AgentKind agent, string placement, int? relativeTo,
                          string? name = null, string? prompt = null, string? model = null, string? effort = null)
    {
        var project = projectId != null ? _projects.Get(projectId) : _projects.Selected;
        if (project == null) return null;
        try
        {
            var session = _sessions.Create(project, agent, name, prompt, model, effort);
            _activeSession[project.Id] = session.Id;
            Post(new { t = "created", id = session.Id, projectId = project.Id, agent = agent.ToString().ToLowerInvariant(), placement, relativeTo });
            PushState();
            return session;
        }
        catch (Exception ex)
        {
            Log.Error($"start {agent}", ex);
            MessageBox.Show(this, $"Couldn't start {agent}:\n{ex.Message}", "AgentDeck");
            return null;
        }
    }

    void AddProject()
    {
        ShowFromTray();
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose a project folder" };
        if (dialog.ShowDialog(this) != true) return;
        var path = dialog.FolderName;
        Post(new { t = "projectDialog", mode = "add", path, name = Path.GetFileName(path.TrimEnd('\\')), color = _projects.NextColor(), icon = _projects.NextIcon() });
    }

    /// <summary>The terminal on screen when dictation starts, if AgentDeck is the app in front (any thread).</summary>
    int? CaptureDictationTarget()
    {
        if (!Input.IsForeground(_hwnd) || _projects.SelectedId is not { } pid) return null;
        var target = ActiveSessionId(pid);
        if (target != null) Log.Info($"Dictation target: session {target}");
        return target;
    }

    /// <summary>
    /// Dictation dictated from an AgentDeck terminal goes straight back into that terminal (no clipboard,
    /// wherever focus is now), and is submitted with Enter if the user has moved away from it. Otherwise
    /// it's pasted into whatever app has focus.
    /// </summary>
    async Task DeliverDictationAsync(int? target, string text, bool submitRequested)
    {
        if (target is int id && _sessions.Get(id) is { } session)
        {
            await WaitUntilReadyAsync(session);
            if (_sessions.Get(id) == null) { await PasteAsync(text); return; } // closed while waiting
            bool onScreen = Input.IsForeground(_hwnd) && _projects.SelectedId == session.ProjectId &&
                            ActiveSessionId(session.ProjectId) == id;
            bool submit = submitRequested || !onScreen;
            Log.Info($"Dictation delivered to session {id}{(submit ? " + Enter" : "")}");
            await Dispatcher.InvokeAsync(() => Post(new { t = "pasteInto", id, text, submit }));
            return;
        }
        await PasteAsync(text);
        if (submitRequested)
        {
            await Task.Delay(200); // gap so the app sees the paste and the Enter separately
            Input.Tap(Input.VK_RETURN);
        }
    }

    /// <summary>
    /// A just-launched agent needs a few seconds to start; text sent earlier would land in the PowerShell
    /// underneath. Wait until it has drawn something and settled (0.8 s quiet), for at most 15 s.
    /// </summary>
    static async Task WaitUntilReadyAsync(Session session)
    {
        long now = Environment.TickCount64;
        if (now - session.CreatedTicks > 30_000) return; // long-running sessions are already up
        long deadline = now + 15_000;
        while ((now = Environment.TickCount64) < deadline)
        {
            long lastOutput = Interlocked.Read(ref session.LastOutputTicks);
            bool drewSomething = lastOutput > session.CreatedTicks;
            if (drewSomething && now - session.CreatedTicks > 1500 && now - lastOutput > 800) return;
            await Task.Delay(100);
        }
    }

    async Task PasteAsync(string text)
    {
        await Dispatcher.InvokeAsync(() =>
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try { Clipboard.SetText(text); return; }
                catch (System.Runtime.InteropServices.COMException) { Thread.Sleep(30); } // clipboard briefly locked by another app
            }
        });
        await Task.Run(() => Input.WaitForModifiersReleased()); // Ctrl+Shift+Win still held would make Ctrl+V into Win+V
        await Task.Delay(50);
        Input.Tap(Input.VK_V, Input.VK_CONTROL);
    }

    // --- IDeckActions (called from the deck thread) -----------------------------

    public void SelectProject(string projectId) => Dispatcher.BeginInvoke(() =>
    {
        if (_projects.Select(projectId)) PushState();
        ShowFromTray(); // also reopens the window if it's hidden in the tray
    });

    public void ActivateSession(int sessionId) => Dispatcher.BeginInvoke(() =>
    {
        var session = _sessions.Get(sessionId);
        if (session == null) return;
        _projects.Select(session.ProjectId);
        _activeSession[session.ProjectId] = session.Id;
        _sessions.MarkSeen(session.Id);
        PushState();
        Post(new { t = "activate", id = session.Id });
        ShowFromTray();
    });

    public void RunWorkflow(string workflowId) => Dispatcher.BeginInvoke(() => RunWorkflowNow(workflowId));

    public void NewWorkflow() => Dispatcher.BeginInvoke(() =>
    {
        ShowFromTray();
        Post(new { t = "workflowEditor" });
    });

    public void PasteLastTranscript()
    {
        if (_transcripts.Latest is { } last) _ = PasteAsync(last.Text);
    }

    public void CloseSession(int sessionId) => Dispatcher.BeginInvoke(() => _sessions.Close(sessionId));

    /// <summary>Deck launcher: open the agent in a new tab and start dictating into it straight away.</summary>
    public void Launch(AgentKind agent) => Dispatcher.BeginInvoke(() =>
    {
        if (StartSession(null, agent, "tab", null) is { } session)
        {
            Post(new { t = "activate", id = session.Id });
            ShowFromTray();
            _dictation.StartFor(session.Id);
        }
    });

    void IDeckActions.AddProject() => Dispatcher.BeginInvoke(AddProject);
    /// <summary>Deck Enter: mid-dictation it stops and submits after the paste; otherwise a plain Enter.</summary>
    public void PressEnter()
    {
        if (!_dictation.StopAndSubmit()) Input.Tap(Input.VK_RETURN);
    }
    public void ToggleDictation() => _dictation.Toggle();
    public int? ActiveSessionId(string projectId) => _activeSession.TryGetValue(projectId, out var id) ? id : null;

    // --- IControlActions (HTTP control API; already on the UI thread) ------------

    object IControlActions.GetState()
    {
        var sessions = _sessions.Snapshot().OrderBy(s => s.Id).Select(s => new
        {
            s.Id,
            s.ProjectId,
            agent = s.Agent.ToString().ToLowerInvariant(),
            s.Label,
            s.Done,
            s.Working,
            s.Busy,
            active = ActiveSessionId(s.ProjectId) == s.Id,
        });
        return new
        {
            projects = _projects.Snapshot().Select(p => new
            {
                p.Id, p.Name, p.Path, p.Color, p.Icon,
                branch = _branches.TryGetValue(p.Id, out var b) ? b : null,
            }),
            selected = _projects.SelectedId,
            sessions,
            branches = _branches,
        };
    }

    object[] IControlActions.GetWorkflows() =>
        _workflows.Snapshot().Select(w => (object)new
        {
            w.Id, w.ProjectId, w.Name, agent = w.Agent.ToString().ToLowerInvariant(),
            w.Instructions, w.Color, w.Icon, w.Model, w.Effort,
        }).ToArray();

    bool IControlActions.SelectProject(string id)
    {
        if (!_projects.Select(id)) return false;
        PushState();
        return true;
    }

    Session? IControlActions.NewSession(string? projectId, AgentKind agent, string? prompt, string? model, string? effort, string? name)
    {
        var session = StartSession(projectId, agent, "tab", null, name, prompt, model, effort);
        if (session != null)
        {
            Post(new { t = "activate", id = session.Id });
            ShowFromTray();
        }
        return session;
    }

    bool IControlActions.ActivateSession(int id)
    {
        var session = _sessions.Get(id);
        if (session == null) return false;
        _projects.Select(session.ProjectId);
        _activeSession[session.ProjectId] = session.Id;
        _sessions.MarkSeen(session.Id);
        PushState();
        Post(new { t = "activate", id = session.Id });
        ShowFromTray();
        return true;
    }

    bool IControlActions.CloseSession(int id)
    {
        if (_sessions.Get(id) == null) return false;
        _sessions.Close(id);
        return true;
    }

    bool IControlActions.WriteInput(int id, string data)
    {
        if (_sessions.Get(id) == null) return false;
        _sessions.Write(id, data);
        return true;
    }

    bool IControlActions.Paste(int id, string text, bool submit)
    {
        if (_sessions.Get(id) == null) return false;
        // Same path as dictation: xterm bracketed paste, optional Enter.
        Post(new { t = "pasteInto", id, text, submit });
        return true;
    }

    bool IControlActions.RunWorkflow(string id)
    {
        if (_workflows.Get(id) == null) return false;
        RunWorkflowNow(id);
        return true;
    }

    Session? IControlActions.Launch(AgentKind agent)
    {
        var session = StartSession(null, agent, "tab", null);
        if (session == null) return null;
        Post(new { t = "activate", id = session.Id });
        ShowFromTray();
        _dictation.StartFor(session.Id);
        return session;
    }

    void IControlActions.ToggleDictation() => _dictation.Toggle();
    void IControlActions.ShowWindow() => ShowFromTray();

}
