#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace Unity.MCP.Editor
{
    /// <summary>Local control and inspection of the same bridge used by MCP clients.</summary>
    public sealed class UnityMcpWindow : EditorWindow
    {
        private static readonly string[] Tabs = { "Overview", "Connections", "Libraries", "Skills", "Operations", "Console" };
        [SerializeField] private string selectedTab = "Overview", search = "", nodeExecutable = "", selectedKey = "";
        [SerializeField] private bool showInfo = true, showWarnings = true, showErrors = true, includeUnity = true;
        private Label statusLabel, helperLabel;
        private VisualElement body, detail, list;
        private ScrollView rows;
        private ToolbarSearchField searchField;
        private readonly Dictionary<string, ToolbarToggle> tabs = new Dictionary<string, ToolbarToggle>();
        private JObject snapshot = new JObject(), skills = new JObject { ["skills"] = new JArray() };
        private McpEditorProcess helper;
        private string helperError, lastSignature;
        private double nextRefresh;
        private bool disposed;
        private McpEditorProcess nodeCheck;
        private bool nodeReady, nodeAttempted;
        private string nodeError, nodeVersion;

        /// <summary>Opens the Unity MCP Hub window.</summary>
        [MenuItem("Unity MCP/MCP Hub")]
        public static void Open() => GetWindow<UnityMcpWindow>("Unity MCP");

        /// <summary>Restores the Node executable preference and registers window updates.</summary>
        private void OnEnable()
        {
            disposed = false;
            if (string.IsNullOrEmpty(nodeExecutable)) nodeExecutable = EditorPrefs.GetString("UnityMCP.Node", DefaultNode());
            helper = new McpEditorProcess();
            EditorApplication.update += Tick;
        }
        /// <summary>Unregisters window updates and disposes active helper processes.</summary>
        private void OnDisable()
        {
            disposed = true; EditorApplication.update -= Tick;
            helper?.Dispose(); helper = null;
            nodeCheck?.Dispose(); nodeCheck = null;
        }
        /// <summary>Returns the conventional Windows Node executable when present, otherwise the command name.</summary>
        private static string DefaultNode()
        {
            string windows = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
            return File.Exists(windows) ? windows : "node";
        }
        /// <summary>Gets the absolute path of the currently open Unity project.</summary>
        private static string Project => Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        /// <summary>Builds the setup view or MCP tabs according to Node readiness.</summary>
        public void CreateGUI()
        {
            minSize = new Vector2(720, 420);
            rootVisualElement.Clear(); tabs.Clear();
            if (!nodeReady)
            {
                DrawSetup();
                if (!nodeAttempted) ValidateNode(nodeExecutable);
                return;
            }
            var heading = new Label("Unity MCP") { name = "mcp-title" };
            heading.style.fontSize = 20; heading.style.unityFontStyleAndWeight = FontStyle.Bold;
            heading.style.marginLeft = 10; heading.style.marginTop = 8;
            rootVisualElement.Add(heading);
            heading.style.color = EditorGUIUtility.isProSkin ? new Color(.45f, .78f, 1f) : new Color(.10f, .33f, .60f);
            statusLabel = new Label { name = "mcp-status" }; statusLabel.style.marginLeft = 10; statusLabel.style.marginBottom = 8;
            rootVisualElement.Add(statusLabel);
            var toolbar = new Toolbar { name = "mcp-tabs" };
            toolbar.style.height = 34; toolbar.style.minHeight = 34; toolbar.style.flexShrink = 0;
            foreach (string name in Tabs)
            {
                var toggle = new ToolbarToggle { text = name, name = "tab-" + name };
                toggle.style.height = 30; toggle.style.paddingLeft = 10; toggle.style.paddingRight = 10;
                toggle.RegisterValueChangedCallback(evt => { if (evt.newValue) SelectTab(name); else if (selectedTab == name) toggle.SetValueWithoutNotify(true); });
                toolbar.Add(toggle); tabs[name] = toggle;
            }
            rootVisualElement.Add(toolbar);
            var actions = new Toolbar();
            actions.style.height = 26; actions.style.minHeight = 26; actions.style.flexShrink = 0;
            searchField = new ToolbarSearchField { name = "mcp-search", value = search };
            searchField.style.flexGrow = 1; searchField.style.minWidth = 80;
            searchField.RegisterValueChangedCallback(evt => SetSearch(evt.newValue));
            actions.Add(searchField);
            var refresh = new ToolbarButton(() => { RefreshSnapshot(); if (selectedTab == "Skills") RefreshSkills(false); Render(); }) { text = "Refresh" };
            refresh.style.minWidth = 72; refresh.style.flexShrink = 0; actions.Add(refresh);
            rootVisualElement.Add(actions);
            helperLabel = new Label { name = "mcp-helper-status" }; helperLabel.style.whiteSpace = WhiteSpace.Normal;
            helperLabel.style.marginLeft = 8; rootVisualElement.Add(helperLabel);
            body = new VisualElement { name = "mcp-content" }; body.style.flexGrow = 1; body.style.minHeight = 0;
            body.style.paddingLeft = 6; body.style.paddingRight = 6; rootVisualElement.Add(body);
            RefreshSnapshot(); SelectTab(Tabs.Contains(selectedTab) ? selectedTab : "Overview");
        }

        /// <summary>Requires a runnable Node 22+ before exposing any hub tabs. Rechecks whenever its path changes.</summary>
        public void ValidateNode(string executable)
        {
            nodeCheck?.Dispose(); helper?.Dispose();
            nodeReady = false; nodeAttempted = true; nodeError = null;
            nodeExecutable = executable ?? "";
            nodeCheck = new McpEditorProcess();
            try { nodeCheck.CheckNode(nodeExecutable, Project); }
            catch (Exception error) { nodeError = "Could not run Node: " + error.Message; }
            CreateGUI();
        }

        /// <summary>Consumes the nonblocking prerequisite check; successful validation reveals the hub.</summary>
        public void PollNodeValidation()
        {
            if (nodeCheck == null || !nodeCheck.TryComplete(out var result, out var error)) return;
            string version = (string)result?["version"];
            nodeReady = error == null && SupportsNodeVersion(version);
            nodeError = nodeReady ? null : error ?? "Node 22 or newer is required. Detected: " + (version ?? "no valid version");
            if (nodeReady)
            {
                nodeVersion = version; nodeExecutable = (string)result["executable"];
                EditorPrefs.SetString("UnityMCP.Node", nodeExecutable);
            }
            CreateGUI();
        }

        /// <summary>Accepts stable Node releases at or above the server's minimum major version.</summary>
        public static bool SupportsNodeVersion(string version) => Version.TryParse(version, out var parsed) && parsed.Major >= 22;

        /// <summary>Shows only prerequisite setup until the selected executable passes validation.</summary>
        private void DrawSetup()
        {
            body = null;
            var scroll = new ScrollView { name = "node-setup" };
            scroll.style.flexGrow = 1; scroll.style.paddingLeft = 28; scroll.style.paddingRight = 28;
            scroll.style.paddingTop = 24; rootVisualElement.Add(scroll);
            Title(scroll, "Welcome to Unity MCP");
            Paragraph(scroll, "Connect your AI tools to this Unity project.");
            var card = Card(scroll, "First, set up Node.js");
            Paragraph(card, "Node runs the MCP server and library skill tools. A working Node 22 or newer is required before you can open the hub.");
            card.Add(new Button(() => Application.OpenURL("https://nodejs.org/en/download")) { text = "1. Download Node.js LTS", name = "download-node" });
            Paragraph(card, "Install Node, then choose its executable below. If already installed, use Check and continue.");
            var field = new TextField("Node executable") { value = nodeExecutable, name = "node-executable" };
            field.RegisterValueChangedCallback(evt => nodeExecutable = evt.newValue); card.Add(field);
            card.Add(new Button(() => {
                string path = EditorUtility.OpenFilePanel("Choose Node executable", "", "");
                if (!string.IsNullOrEmpty(path)) ValidateNode(path);
            }) { text = "2. Choose installed Node" });
            var check = new Button(() => ValidateNode(field.value)) { text = "Check and continue", name = "check-node" };
            check.SetEnabled(nodeCheck?.IsRunning != true); card.Add(check);
            card.Add(new HelpBox(nodeCheck?.IsRunning == true ? "Checking Node…" : nodeError ?? "Choose Node to continue.",
                nodeError == null ? HelpBoxMessageType.Info : HelpBoxMessageType.Error));
        }

        /// <summary>Creates a padded section using the current Editor theme.</summary>
        private static VisualElement Card(VisualElement parent, string title)
        {
            var card = new VisualElement();
            card.style.backgroundColor = EditorGUIUtility.isProSkin ? new Color(.20f, .22f, .25f) : new Color(.88f, .90f, .93f);
            card.style.paddingLeft = 16; card.style.paddingRight = 16; card.style.paddingTop = 8; card.style.paddingBottom = 14;
            card.style.marginTop = 12; card.style.marginBottom = 12;
            card.style.borderTopLeftRadius = 8; card.style.borderTopRightRadius = 8;
            card.style.borderBottomLeftRadius = 8; card.style.borderBottomRightRadius = 8;
            parent.Add(card); Title(card, title); return card;
        }

        /// <summary>Updates the search text and redraws the filtered view.</summary>
        public void SetSearch(string value)
        {
            search = value ?? "";
            searchField?.SetValueWithoutNotify(search);
            Render();
        }

        /// <summary>Selects a known tab, clears obsolete selection and loads skills when needed.</summary>
        public void SelectTab(string name)
        {
            if (!nodeReady) return;
            if (!Tabs.Contains(name)) throw new ArgumentException("Unknown MCP tab.");
            bool changed = selectedTab != name;
            selectedTab = name; if (changed) selectedKey = "";
            foreach (var tab in tabs) tab.Value.SetValueWithoutNotify(tab.Key == name);
            if (searchField != null) searchField.SetEnabled(name != "Overview");
            Render();
            if (name == "Skills" && skills["destination"] == null && helper?.IsRunning != true) RefreshSkills(false);
        }

        /// <summary>Polls helper processes and refreshes the window's diagnostics snapshot.</summary>
        private void Tick()
        {
            PollNodeValidation();
            if (disposed || body == null) return;
            if (helper != null && helper.TryComplete(out var result, out var error))
            {
                helperError = error;
                if (result != null) skills = result;
                Render();
            }
            if (EditorApplication.timeSinceStartup < nextRefresh) return;
            nextRefresh = EditorApplication.timeSinceStartup + 0.5;
            RefreshSnapshot();
            var status = snapshot["status"];
            statusLabel.text = "Editor bridge: " + ((string)status?["state"] ?? "starting") + "   •   " +
                ((JArray)snapshot["connections"]).Count + " client records   •   " + ((JArray)snapshot["operations"]).Count + " operations";
            statusLabel.style.color = (string)status?["state"] == "ready" ?
                (EditorGUIUtility.isProSkin ? new Color(.5f, .85f, .65f) : new Color(.1f, .4f, .2f)) : StyleKeyword.Null;
            helperLabel.text = helper?.IsRunning == true ? "Reading library skills…" : helperError ?? "";
            var logs = selectedTab == "Console" ? UnityMcpBridge.Diagnostics.ConsoleEntries() : null;
            string signature = selectedTab == "Connections" ? snapshot["connections"].ToString(Formatting.None) :
                selectedTab == "Operations" ? snapshot["operations"].ToString(Formatting.None) :
                selectedTab == "Console" ? logs.Count + ":" + logs.FirstOrDefault()?["id"] :
                selectedTab == "Overview" ? ((string)status?["state"] ?? "") + ":" + status?["generation"] + ":" + status?["queued"] : "";
            if (signature != lastSignature) { lastSignature = signature; Render(); }
        }

        /// <summary>Reads the bridge's current state, providers, operations and diagnostics for display.</summary>
        private void RefreshSnapshot() => snapshot = UnityMcpBridge.Inspect();
        /// <summary>Rebuilds the selected tab from the current snapshot and filters.</summary>
        private void Render()
        {
            if (body == null) return;
            Vector2 oldScroll = rows?.scrollOffset ?? Vector2.zero;
            Vector2 detailScroll = body.Q<ScrollView>("mcp-detail")?.scrollOffset ?? Vector2.zero;
            body.Clear();
            helperLabel.text = helper?.IsRunning == true ? "Reading library skills…" : helperError ?? "";
            if (selectedTab == "Overview") { DrawOverview(); return; }
            if (selectedTab == "Console") DrawConsoleToolbar();
            if (selectedTab == "Skills")
            {
                Paragraph(body, "Library skills are instructions for your AI. Preview them here; install/update adds the supplied skills to this project.");
                var install = new Button(() => RefreshSkills(true)) { text = "Install / update library-owned skills", name = "install-skills" };
                install.style.minHeight = 28; install.style.flexShrink = 0;
                install.SetEnabled(helper?.IsRunning != true && ((JArray)skills["skills"]).Count > 0);
                body.Add(install);
                var explore = new Button(() => Application.OpenURL("https://github.com/Unity-Technologies/skills")) {
                    text = "Explore Unity-maintained skills", tooltip = "Opens Unity's official collection. These may require Unity CLI, Pipeline and supporting references; they are not installed by this button." };
                explore.style.minHeight = 28; explore.style.flexShrink = 0; explore.style.marginBottom = 6;
                body.Add(explore);
            }
            var split = new TwoPaneSplitView(0, 285, TwoPaneSplitViewOrientation.Horizontal); split.style.flexGrow = 1; split.style.minHeight = 0;
            rows = new ScrollView { name = "mcp-list" }; list = rows.contentContainer;
            var right = new ScrollView { name = "mcp-detail" }; detail = right.contentContainer;
            detail.style.paddingLeft = 10; detail.style.paddingRight = 10;
            split.Add(rows); split.Add(right); body.Add(split);
            var entries = Entries().Where(Matches).ToArray();
            if (!entries.Any(entry => Key(entry) == selectedKey)) selectedKey = entries.FirstOrDefault() is JObject first ? Key(first) : "";
            foreach (var entry in entries)
            {
                string key = Key(entry);
                var button = new Button(() => { selectedKey = key; Render(); }) { text = Caption(entry), tooltip = Caption(entry) };
                button.style.whiteSpace = WhiteSpace.Normal; button.style.unityTextAlign = TextAnchor.MiddleLeft;
                button.style.minHeight = 44; button.style.marginBottom = 3;
                if (key == selectedKey) {
                    button.style.unityFontStyleAndWeight = FontStyle.Bold;
                    button.style.borderLeftWidth = 3; button.style.borderLeftColor = new Color(.25f, .65f, .95f);
                }
                list.Add(button);
            }
            if (entries.Length == 0) list.Add(new HelpBox(EmptyMessage(), HelpBoxMessageType.Info));
            var selected = entries.FirstOrDefault(entry => Key(entry) == selectedKey) ?? entries.FirstOrDefault();
            if (selected != null) { selectedKey = Key(selected); DrawDetail(selected); }
            else detail.Add(new Label("Select an entry to inspect its details."));
            rows.scrollOffset = oldScroll;
            right.scrollOffset = detailScroll;
        }

        /// <summary>Returns the entries displayed by the selected tab.</summary>
        private IEnumerable<JObject> Entries()
        {
            switch (selectedTab)
            {
                case "Connections": return ((JArray)snapshot["connections"]).OfType<JObject>();
                case "Libraries": return ((JArray)snapshot["catalog"]["modules"]).OfType<JObject>();
                case "Skills": return ((JArray)skills["skills"]).OfType<JObject>();
                case "Operations": return ((JArray)snapshot["operations"]).OfType<JObject>();
                case "Console": return UnityMcpBridge.Diagnostics.ConsoleEntries().OfType<JObject>().Where(entry =>
                    (includeUnity || (string)entry["source"] != "Unity") && ((string)entry["level"] == "Info" ? showInfo :
                        (string)entry["level"] == "Warning" ? showWarnings : showErrors));
                default: return Array.Empty<JObject>();
            }
        }
        /// <summary>Checks whether an entry matches the current search and tab filters.</summary>
        private bool Matches(JObject entry) => string.IsNullOrWhiteSpace(search) || entry.ToString(Formatting.None).IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0;
        /// <summary>Returns the selection key for a displayed entry.</summary>
        private string Key(JObject entry) => (string)(entry["id"] ?? entry["name"]) ?? "";
        /// <summary>Builds the list caption for an entry in the selected tab.</summary>
        private string Caption(JObject entry)
        {
            switch (selectedTab)
            {
                case "Connections": return entry["name"] + "\n" + entry["state"] + " • " + entry["runningJobs"] + " running, " + entry["queuedJobs"] + " queued";
                case "Libraries": return entry["id"] + "  " + entry["version"] + "\n" + ((JArray)entry["tools"]).Count + " tools";
                case "Skills": return entry["name"] + "\n" + entry["installedState"];
                case "Operations": return entry["tool"] + "\n" + entry["state"] + " • " + ((string)entry["clientName"] ?? "Unidentified client");
                default: return LocalTime(entry["time"]) + "  " + entry["level"] + " / " + entry["source"] + "\n" + Clip((string)entry["message"], 140);
            }
        }
        /// <summary>Returns the explanatory message for an empty tab.</summary>
        private string EmptyMessage() => !string.IsNullOrWhiteSpace(search) ? "No entries match this search." : selectedTab == "Connections" ?
            "No authenticated clients have contacted this editor since the last script reload." : selectedTab == "Skills" ?
            "No declared library skills found. Use Refresh; check the Node path in Overview if discovery fails." :
            selectedTab == "Console" ? "No captured messages match these filters. Messages are recorded from this script reload onward." : "No entries yet.";

        /// <summary>Draws the selected entry's details and available actions.</summary>
        private void DrawDetail(JObject entry)
        {
            detail.Clear();
            if (selectedTab == "Skills")
            {
                Title(detail, (string)entry["name"]);
                Paragraph(detail, entry["package"] + "  " + entry["version"] + "\n" + entry["installedState"]);
                Paragraph(detail, "Source: " + entry["file"]);
                var openSource = new Button(() => EditorUtility.OpenWithDefaultApp((string)entry["file"])) { text = "Open source SKILL.md" };
                openSource.style.minHeight = 28; openSource.style.marginBottom = 6; detail.Add(openSource);
                ReadOnlyText(detail, "Skill instructions", (string)entry["text"]);
                Paragraph(detail, "Skills describe workflows. Reading an MCP resource does not install a skill into the agent.");
            }
            else if (selectedTab == "Libraries")
            {
                Title(detail, entry["id"] + "  " + entry["version"]);
                foreach (var tool in (JArray)entry["tools"])
                {
                    var foldout = new Foldout { text = (string)tool["name"], value = true };
                    Paragraph(foldout, (string)tool["description"]);
                    Paragraph(foldout, ((bool?)tool["annotations"]?["readOnlyHint"] == true ? "Read-only" : "May change project state") +
                        ((bool?)tool["allowPlayMode"] == true ? " • Play mode supported" : " • Edit mode only"));
                    ReadOnlyText(foldout, "Input schema", tool["inputSchema"].ToString()); detail.Add(foldout);
                }
            }
            else if (selectedTab == "Connections")
            {
                Title(detail, (string)entry["name"]);
                Paragraph(detail, entry["state"] + "\nClient process: " + entry["processId"] + "\nLast seen: " + LocalTime(entry["lastSeen"]) +
                    "\nRequests: " + entry["requestCount"] + "\nLatest request: " + entry["lastRequest"] + "\nLatest tool: " + (entry["lastTool"] ?? "None"));
                Paragraph(detail, "Connections are short-lived. Idle means recently seen; it does not prove the external client is still running. Client names and process IDs are reported by the client.");
                ReadOnlyText(detail, "Active requests", entry["activeRequests"].ToString());
                var jobs = new JArray(((JArray)snapshot["operations"]).Where(job => (string)job["clientId"] == (string)entry["id"]));
                ReadOnlyText(detail, "Client operations", jobs.ToString());
            }
            else if (selectedTab == "Operations")
            {
                Title(detail, (string)entry["tool"]);
                var cancel = new Button(() => RunAction(() => { UnityMcpBridge.CancelOperation((string)entry["id"]); RefreshSnapshot(); Render(); }))
                    { text = "Cancel queued operation", name = "cancel-operation" };
                cancel.SetEnabled((string)entry["state"] == "queued"); detail.Add(cancel);
                Paragraph(detail, "Running synchronous Unity work cannot be interrupted. Unknown outcomes require inspection before repeating a write.");
                try { ReadOnlyText(detail, "Receipt / result", UnityMcpBridge.InspectOperation((string)entry["id"]).ToString()); }
                catch (Exception error) { Paragraph(detail, error.Message); }
            }
            else
            {
                Title(detail, entry["level"] + " / " + entry["source"] + "  " + LocalTime(entry["time"]));
                ReadOnlyText(detail, "Message", (string)entry["message"]);
                ReadOnlyText(detail, "Details / stack trace", (string)entry["details"]);
            }
        }

        /// <summary>Draws connection status, setup information and bridge controls.</summary>
        private void DrawOverview()
        {
            var scroll = new ScrollView(); scroll.style.flexGrow = 1; body.Add(scroll); var content = scroll.contentContainer;
            content.style.paddingLeft = 10; content.style.paddingRight = 10;
            var connection = Card(content, "Your project connection");
            Paragraph(connection, Path.GetFileName(Project));
            string state = (string)snapshot["status"]?["state"] ?? "starting";
            Paragraph(connection, state == "ready" ? "Ready for requests from your AI client." :
                state == "stopped" ? "The bridge is stopped. Start it below to accept requests." :
                "Unity is " + state + ". Requests resume when the editor is ready.");
            Paragraph(connection, "Your AI client starts the MCP server. This bridge links that server to this Unity project.");
            var row = new VisualElement(); row.style.flexDirection = FlexDirection.Row;
            row.Add(new Button(() => RunAction(() => { UnityMcpBridge.StartFromWindow(); RefreshSnapshot(); Render(); })) { text = "Start bridge", name = "start-bridge" });
            row.Add(new Button(() => RunAction(() => { UnityMcpBridge.StopFromWindow(); RefreshSnapshot(); Render(); })) { text = "Stop bridge", name = "stop-bridge" });
            connection.Add(row);
            var technical = new Foldout { text = "Connection details", value = false };
            Paragraph(technical, Project + "\nEndpoint: 127.0.0.1:" + snapshot["status"]?["port"] +
                "\nEditor process: " + snapshot["status"]?["processId"] + "\nGeneration: " + snapshot["status"]?["generation"]);
            connection.Add(technical);
            var activity = Card(content, "Explore your workspace");
            Paragraph(activity, ((JArray)snapshot["connections"]).Count + " observed clients  •  " +
                ((JArray)snapshot["catalog"]["modules"]).Count + " tool libraries  •  " + ((JArray)snapshot["operations"]).Count + " saved operations");
            var shortcuts = new VisualElement(); shortcuts.style.flexDirection = FlexDirection.Row; shortcuts.style.flexWrap = Wrap.Wrap;
            foreach (var name in new[] { "Connections", "Libraries", "Skills", "Console" })
                shortcuts.Add(new Button(() => SelectTab(name)) { text = "View " + name.ToLowerInvariant() });
            activity.Add(shortcuts);
            foreach (var error in (JArray)snapshot["catalog"]["errors"]) content.Add(new HelpBox((string)error, HelpBoxMessageType.Error));
            var setup = Card(content, "Setup complete");
            Paragraph(setup, "Node " + nodeVersion + " is ready.");
            var runtime = new Foldout { text = "Node installation", value = false };
            Paragraph(runtime, nodeExecutable);
            runtime.Add(new Button(() => { nodeReady = false; nodeAttempted = true; nodeError = null; CreateGUI(); }) { text = "Change Node installation" });
            setup.Add(runtime);
            Paragraph(setup, "Library skills teach your AI the project's workflows. Browse them first, then install the ones supplied by your libraries.");
            if (skills["stale"] is JArray stale && stale.Count > 0) content.Add(new HelpBox("Previously installed skills no longer supplied: " + string.Join(", ", stale), HelpBoxMessageType.Warning));
        }

        /// <summary>Adds the console filters and clear action.</summary>
        private void DrawConsoleToolbar()
        {
            var toolbar = new Toolbar();
            AddFilter(toolbar, "Info", showInfo, value => showInfo = value); AddFilter(toolbar, "Warnings", showWarnings, value => showWarnings = value);
            AddFilter(toolbar, "Errors", showErrors, value => showErrors = value); AddFilter(toolbar, "Unity logs", includeUnity, value => includeUnity = value);
            toolbar.Add(new ToolbarButton(() => { UnityMcpBridge.Diagnostics.ClearConsole(); Render(); }) { text = "Clear captured output" }); body.Add(toolbar);
        }
        /// <summary>Adds a dropdown whose selection updates the filter and redraws the view.</summary>
        private void AddFilter(VisualElement parent, string name, bool value, Action<bool> assign)
        {
            var toggle = new ToolbarToggle { text = name, value = value }; toggle.RegisterValueChangedCallback(evt => { assign(evt.newValue); Render(); }); parent.Add(toggle);
        }
        /// <summary>Starts the Node helper to inspect or install the project's declared agent skills.</summary>
        private void RefreshSkills(bool install)
        {
            if (helper?.IsRunning == true) return;
            RunAction(() => {
                string script = FindHelper();
                helper ??= new McpEditorProcess();
                helper.Start(nodeExecutable, script, Project, install); helperError = null;
                helperLabel.text = install ? "Installing project skills…" : "Reading library skills…";
            });
            Render();
        }
        /// <summary>Locates the installed MCP Editor command script, failing when it cannot be found.</summary>
        private static string FindHelper()
        {
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(UnityMcpWindow).Assembly);
            string root = package?.resolvedPath;
            if (root == null)
            {
                string file = AssetDatabase.FindAssets("UnityMcpWindow t:MonoScript").Select(AssetDatabase.GUIDToAssetPath)
                    .FirstOrDefault(path => Path.GetFileName(path) == "UnityMcpWindow.cs");
                if (file == null) throw new FileNotFoundException("Cannot locate UnityMCP's skill helper.");
                root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file), ".."));
            }
            string script = Path.Combine(root, "Server~", "src", "editor-command.js");
            if (!File.Exists(script)) throw new FileNotFoundException("Missing skill helper: " + script);
            return script;
        }
        /// <summary>Runs a window action and presents any exception in the MCP console and status label.</summary>
        private void RunAction(Action action)
        {
            try { action(); helperError = null; }
            catch (Exception error) { helperError = error.Message; UnityMcpBridge.Diagnostics.Log("Error", "MCP", "Editor window action failed", error.Message); }
            if (helperLabel != null) helperLabel.text = helperError ?? "";
        }
        /// <summary>Formats a Unix-millisecond timestamp as local time, or returns a placeholder.</summary>
        private static string LocalTime(JToken value) => value?.Type == JTokenType.Integer ? DateTimeOffset.FromUnixTimeMilliseconds((long)value).ToLocalTime().ToString("HH:mm:ss") : "—";
        /// <summary>Truncates display text to the requested length with an ellipsis.</summary>
        private static string Clip(string value, int length) => (value ?? "").Length <= length ? value ?? "" : value.Substring(0, length) + "…";
        /// <summary>Adds a styled section heading to the supplied visual container.</summary>
        private static void Title(VisualElement parent, string text)
        {
            var label = new Label(text); label.style.fontSize = 15; label.style.unityFontStyleAndWeight = FontStyle.Bold;
            label.style.marginTop = 10; label.style.marginBottom = 6; label.style.whiteSpace = WhiteSpace.Normal; parent.Add(label);
        }
        /// <summary>Adds wrapping body text to the supplied visual container.</summary>
        private static void Paragraph(VisualElement parent, string text)
        { var label = new Label(text); label.style.whiteSpace = WhiteSpace.Normal; label.style.marginBottom = 8; parent.Add(label); }
        /// <summary>Adds a read-only text field and a button that copies its content.</summary>
        private static void ReadOnlyText(VisualElement parent, string title, string text)
        {
            Paragraph(parent, title);
            var preview = new ScrollView(); preview.style.maxHeight = 360; preview.style.flexShrink = 0;
            var field = new TextField { value = text ?? "", multiline = true, isReadOnly = true };
            field.style.whiteSpace = WhiteSpace.Normal; field.style.flexShrink = 0; field.style.marginBottom = 8;
            preview.Add(field); parent.Add(preview);
            var copy = new Button(() => EditorGUIUtility.systemCopyBuffer = text ?? "") { text = "Copy " + title.ToLowerInvariant() };
            copy.style.minHeight = 28; copy.style.marginTop = 4; copy.style.marginBottom = 6; parent.Add(copy);
        }
    }
}
#endif
