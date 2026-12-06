#if UNITY_EDITOR
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

namespace Unity.MCP.Editor
{
    /// <summary>One bounded newline-delimited JSON exchange per authenticated loopback TCP connection.
    /// This private bridge is not an MCP transport; the external process owns MCP and survives domain reloads.</summary>
    [InitializeOnLoad]
    public static class UnityMcpBridge
    {
        private static TcpListener listener;
        private static readonly ConcurrentDictionary<TcpClient, byte> clients = new ConcurrentDictionary<TcpClient, byte>();
        private static readonly SemaphoreSlim slots = new SemaphoreSlim(16);
        private static McpOperations operations;
        private static McpModuleRegistry registry;
        private static string project, generation, token, descriptorPath;
        private static string statusJson = "{}", catalogJson = "{\"modules\":[],\"errors\":[]}";
        private static readonly object lifecycleGate = new object();
        private static double nextPublish, nextStart;
        private static long nextStorageWarning;
        private static int port, processId;
        private static volatile bool stopping;
        private static string acceptFailure;
        /// <summary>Gets the shared connection and console observations for this Editor session.</summary>
        public static McpDiagnostics Diagnostics { get; } = new McpDiagnostics();

        /// <summary>Registers Editor lifecycle callbacks and schedules bridge startup.</summary>
        static UnityMcpBridge()
        {
            EditorApplication.update += Tick;
            AssemblyReloadEvents.beforeAssemblyReload += Stop;
            EditorApplication.quitting += Stop;
            CompilationPipeline.compilationStarted += _ => PublishIfRunning("compiling");
            CompilationPipeline.compilationFinished += _ => PublishIfRunning("reloading");
            EditorApplication.delayCall += TryStart;
            Application.logMessageReceivedThreaded += CaptureLog;
        }

        /// <summary>Copies Unity log messages into the bounded MCP console with their severity and source.</summary>
        private static void CaptureLog(string message, string stack, LogType type) => Diagnostics.Log(
            type == LogType.Warning ? "Warning" : type == LogType.Log ? "Info" : "Error",
            message.StartsWith("[UnityMCP]", StringComparison.Ordinal) ? "MCP" : "Unity", message, stack);

        /// <summary>Local Editor diagnostics; credentials are never included.</summary>
        public static JObject Inspect()
        {
            var receipts = operations?.List() ?? new JArray();
            var status = JObject.Parse(Volatile.Read(ref statusJson));
            if (listener == null) status["state"] = stopping ? "stopped" : "starting";
            return new JObject { ["status"] = status, ["catalog"] = JObject.Parse(catalogJson), ["operations"] = receipts,
                ["connections"] = Diagnostics.Connections(McpOperations.Now, receipts) };
        }
        /// <summary>Returns a retained operation receipt, or reports that the bridge is offline.</summary>
        public static JObject InspectOperation(string id) => operations?.Get(id) ?? throw new McpFault("EDITOR_OFFLINE", "Bridge is not running.");
        /// <summary>Requests cancellation through the running bridge's operation store.</summary>
        public static JObject CancelOperation(string id) => operations?.Cancel(id) ?? throw new McpFault("EDITOR_OFFLINE", "Bridge is not running.");
        /// <summary>Clears the stop flag and attempts to start the Editor bridge immediately.</summary>
        public static void StartFromWindow() { stopping = false; nextStart = 0; TryStart(); }
        /// <summary>Stops the bridge only when no operations are queued or running.</summary>
        public static void StopFromWindow()
        {
            lock (lifecycleGate)
            {
                if (operations != null && operations.List().Any(job => (string)job["state"] == "queued" || (string)job["state"] == "running"))
                    throw new McpFault("JOBS_PENDING", "Wait for running jobs and cancel queued jobs before stopping the bridge.");
                Stop();
            }
        }

        /// <summary>Discovers providers and starts a local listener when the Editor is ready, scheduling retries on failure.</summary>
        private static void TryStart()
        {
            if (listener != null || stopping || (Application.isBatchMode &&
                !Environment.GetCommandLineArgs().Contains("-unityMcpEnableBatch")) || EditorApplication.isCompiling || EditorApplication.isUpdating) return;
            try
            {
                project = Path.GetFullPath(Path.Combine(Application.dataPath, "..")).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string directory = Path.Combine(project, "Library", "UnityMCP");
                Directory.CreateDirectory(directory);
                descriptorPath = Path.Combine(directory, "editor.json");
                generation = Guid.NewGuid().ToString("N");
                using (var random = RandomNumberGenerator.Create())
                {
                    var bytes = new byte[32]; random.GetBytes(bytes);
                    token = BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
                }
                processId = System.Diagnostics.Process.GetCurrentProcess().Id;
                registry = new McpModuleRegistry();
                foreach (var type in TypeCache.GetTypesDerivedFrom<IUnityMcpModule>().Where(t =>
                    !t.IsAbstract && !t.IsInterface && !t.ContainsGenericParameters && t.GetConstructor(Type.EmptyTypes) != null).OrderBy(t => t.FullName, StringComparer.Ordinal))
                    registry.Register(() => (IUnityMcpModule)Activator.CreateInstance(type));
                catalogJson = registry.Catalog.ToString(Formatting.None);
                operations = new McpOperations(Path.Combine(directory, "operations"), Diagnostics);
                var started = new TcpListener(IPAddress.Loopback, 0);
                started.Start(16);
                listener = started;
                port = ((IPEndPoint)started.LocalEndpoint).Port;
                Publish("ready");
                Task.Run(() => Accept(started));
                Diagnostics.Log("Info", "MCP", "Editor bridge started", "Project: " + project + "\nPort: " + port);
            }
            catch (Exception error)
            {
                listener?.Stop(); listener = null;
                nextStart = EditorApplication.timeSinceStartup + 5;
                Debug.LogWarning("[UnityMCP] Startup failed; retrying in five seconds: " + error.Message);
            }
        }

        /// <summary>Accepts clients for the current listener while enforcing the concurrent connection limit.</summary>
        private static void Accept(TcpListener owner)
        {
            while (!stopping && ReferenceEquals(listener, owner))
            {
                TcpClient client;
                try { client = owner.AcceptTcpClient(); }
                catch (SocketException error) {
                    if (!stopping && ReferenceEquals(listener, owner)) Interlocked.Exchange(ref acceptFailure, error.SocketErrorCode.ToString());
                    break;
                }
                catch (ObjectDisposedException) {
                    if (!stopping && ReferenceEquals(listener, owner)) Interlocked.Exchange(ref acceptFailure, "Listener disposed unexpectedly");
                    break;
                }
                if (!slots.Wait(0)) { client.Close(); continue; }
                clients.TryAdd(client, 0);
                Task.Run(() => Serve(client));
            }
        }

        /// <summary>Reads one bounded request, writes its response and releases the connection even after failure.</summary>
        private static void Serve(TcpClient client)
        {
            string activity = null, faultCode = null;
            try
            {
                client.ReceiveTimeout = 5000; client.SendTimeout = 5000;
                using (client)
                using (var stream = client.GetStream())
                {
                    JObject response;
                    try
                    {
                        var bytes = new MemoryStream();
                        var buffer = new byte[4096];
                        bool complete = false;
                        long deadline = McpOperations.Now + 5000;
                        while (!complete)
                        {
                            if (McpOperations.Now > deadline) throw new McpFault("TIMEOUT", "Request read deadline exceeded.");
                            int count = stream.Read(buffer, 0, buffer.Length);
                            if (count == 0) return;
                            int end = Array.IndexOf(buffer, (byte)'\n', 0, count);
                            int length = end < 0 ? count : end;
                            if (bytes.Length + length > 65536) throw new McpFault("PAYLOAD_TOO_LARGE", "Requests are limited to 64 KiB.");
                            bytes.Write(buffer, 0, length); complete = end >= 0;
                        }
                        using (var reader = new JsonTextReader(new StringReader(Encoding.UTF8.GetString(bytes.ToArray()))) { MaxDepth = 32 })
                            response = new JObject { ["ok"] = true, ["value"] = Dispatch(JObject.Load(reader), out activity) };
                    }
                    catch (Exception error)
                    {
                        var fault = error as McpFault ?? new McpFault("BRIDGE_ERROR", error.Message);
                        faultCode = fault.Code;
                        Diagnostics.Log("Warning", "MCP", "Request failed: " + fault.Code);
                        response = new JObject { ["ok"] = false, ["error"] = fault.ToJson() };
                    }
                    byte[] output = Encoding.UTF8.GetBytes(response.ToString(Formatting.None) + "\n");
                    stream.Write(output, 0, output.Length);
                }
            }
            catch (IOException) { /* The caller may leave after acceptance; durable receipts retain the outcome. */ }
            catch (ObjectDisposedException) { }
            finally { Diagnostics.End(activity, McpOperations.Now, faultCode); clients.TryRemove(client, out _); client.Close(); slots.Release(); }
        }

        /// <summary>Compares a supplied credential without returning early on differing characters of equal-length strings.</summary>
        private static bool TokenMatches(string supplied)
        {
            if (supplied == null || supplied.Length != token.Length) return false;
            int mismatch = 0;
            for (int index = 0; index < token.Length; index++) mismatch |= token[index] ^ supplied[index];
            return mismatch == 0;
        }
        /// <summary>Serializes request dispatch against bridge lifecycle changes.</summary>
        private static JToken Dispatch(JObject request, out string activity)
        {
            lock (lifecycleGate) return DispatchLocked(request, out activity);
        }
        /// <summary>Validates the credential, project and generation before dispatching a bridge request.</summary>
        private static JToken DispatchLocked(JObject request, out string activity)
        {
            activity = null;
            if (!TokenMatches((string)request["token"])) throw new McpFault("AUTH_FAILED", "Invalid bridge credential.");
            if ((int?)request["protocol"] != 1) throw new McpFault("VERSION_MISMATCH", "Bridge protocol 1 is required.");
            string target = ((string)request["project"] ?? "").Replace('\\', '/').TrimEnd('/');
            var comparison = ApplicationPlatformComparison;
            if (!string.Equals(target, project.Replace('\\', '/'), comparison)) throw new McpFault("PROJECT_MISMATCH", "The requested project does not match this editor.");
            if ((string)request["generation"] != generation || stopping) throw new McpFault("EDITOR_RELOADED", "Rediscover the editor before sending a new request.");
            activity = Diagnostics.Begin(request, McpOperations.Now);
            switch ((string)request["method"])
            {
                case "health": return JObject.Parse(Volatile.Read(ref statusJson));
                case "catalog": return JObject.Parse(catalogJson);
                case "operation": return operations.Get((string)request["operationId"]);
                case "cancel": return operations.Cancel((string)request["operationId"]);
                case "submit":
                    var status = JObject.Parse(Volatile.Read(ref statusJson));
                    if ((string)status["state"] != "ready" || McpOperations.Now - (long)status["heartbeatAt"] > 10000)
                        throw new McpFault("EDITOR_BUSY", "Editor is not ready. Inspect health before submitting work.");
                    registry.Get((string)request["tool"]);
                    return operations.Submit((string)request["operationId"], (string)request["tool"],
                        request["arguments"] as JObject ?? throw new McpFault("INVALID_ARGUMENT", "Arguments must be an object."),
                        generation, (long?)request["deadline"] ?? 0, (string)request["clientId"], (string)request["clientName"]);
                default: throw new McpFault("UNKNOWN_METHOD", "Unknown bridge operation.");
            }
        }
        // Environment is safe on background threads; Unity Application APIs are not used here.
        /// <summary>Gets the platform-appropriate comparison for project paths.</summary>
        private static StringComparison ApplicationPlatformComparison => Environment.OSVersion.Platform == PlatformID.Win32NT
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        /// <summary>Updates the in-memory heartbeat and endpoint descriptor, tolerating transient descriptor-write failures.</summary>
        private static void Publish(string state)
        {
            var status = new JObject { ["protocol"] = 1, ["version"] = "0.1.0", ["project"] = project,
                ["generation"] = generation, ["processId"] = processId, ["port"] = port,
                ["state"] = state, ["heartbeatAt"] = McpOperations.Now, ["queued"] = operations.Queued,
                ["playing"] = EditorApplication.isPlaying, ["unityVersion"] = Application.unityVersion };
            Volatile.Write(ref statusJson, status.ToString(Formatting.None));
            status["token"] = token;
            try { McpOperations.WriteAtomic(descriptorPath, status.ToString(Formatting.None)); }
            catch (IOException error)
            {
                // A Windows reader may temporarily deny rename/delete. Keep serving the in-memory
                // status and retry discovery publication next tick; never tear down a healthy listener.
                if (McpOperations.Now >= nextStorageWarning)
                {
                    nextStorageWarning = McpOperations.Now + 60000;
                    Debug.LogWarning("[UnityMCP] Discovery publication will retry: " + error.Message);
                }
            }
        }

        /// <summary>Publishes a lifecycle state only while the bridge listener is running.</summary>
        private static void PublishIfRunning(string state)
        {
            if (listener == null || stopping) return;
            try { Publish(state); }
            catch (IOException error) { Debug.LogWarning("[UnityMCP] Could not publish lifecycle state: " + error.Message); }
        }

        /// <summary>Publishes Editor readiness, processes queued work and retries bridge startup after failures.</summary>
        private static void Tick()
        {
            if (stopping) return;
            string failure = Interlocked.Exchange(ref acceptFailure, null);
            if (failure != null)
            {
                Diagnostics.Log("Error", "MCP", "Listener stopped unexpectedly; restarting the bridge", failure);
                Stop();
                stopping = false;
                nextStart = EditorApplication.timeSinceStartup + 1;
                return;
            }
            if (listener == null) { if (EditorApplication.timeSinceStartup >= nextStart) TryStart(); return; }
            try
            {
                string state = EditorApplication.isCompiling ? "compiling" : EditorApplication.isUpdating ? "importing" :
                    EditorApplication.isPlayingOrWillChangePlaymode != EditorApplication.isPlaying ? "transitioning" : "ready";
                if (EditorApplication.timeSinceStartup >= nextPublish)
                { Publish(state); nextPublish = EditorApplication.timeSinceStartup + 1; }
                if (state == "ready" && operations.Queued > 0)
                {
                    Publish("busy");
                    try { operations.Tick(registry, generation, EditorApplication.isPlaying); }
                    finally { Publish("ready"); }
                }
            }
            catch (Exception error)
            {
                Debug.LogError("[UnityMCP] " + error.Message);
                Stop();
                stopping = false;
                nextStart = EditorApplication.timeSinceStartup + 5;
            }
        }

        /// <summary>Marks the bridge offline and closes its listener and active client sockets.</summary>
        private static void Stop()
        {
            stopping = true;
            if (listener == null) return;
            try { Publish("offline"); } catch (Exception) { /* Teardown must still close sockets when storage is unavailable. */ }
            listener.Stop(); listener = null;
            foreach (var client in clients.Keys) client.Close();
            Diagnostics.Log("Info", "MCP", "Editor bridge stopped");
        }
    }
}
#endif
