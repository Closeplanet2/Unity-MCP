#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Unity.MCP.Editor
{
    /// <summary>Bounded, thread-safe observations. Never stores authentication tokens or request arguments.</summary>
    public sealed class McpDiagnostics
    {
        private readonly object gate = new object();
        private readonly Dictionary<string, JObject> clients = new Dictionary<string, JObject>();
        private readonly Dictionary<string, string> requests = new Dictionary<string, string>();
        private readonly Queue<JObject> console = new Queue<JObject>();
        private readonly int capacity;
        private long sequence;
        /// <summary>Creates a console buffer with capacity clamped to the supported range.</summary>
        public McpDiagnostics(int capacity = 500) { this.capacity = Math.Max(1, Math.Min(2000, capacity)); }
        /// <summary>Limits diagnostic text length and substitutes an empty string for null.</summary>
        private static string Bounded(string value, int length) => (value ?? "").Length <= length ? value ?? "" : value.Substring(0, length) + "…";

        /// <summary>Records client activity and returns a handle for the active request.</summary>
        public string Begin(JObject request, long now)
        {
            string id = Bounded((string)request["clientId"], 80);
            if (string.IsNullOrWhiteSpace(id)) id = "unidentified";
            string method = Bounded((string)request["method"], 80);
            string key = Guid.NewGuid().ToString("N");
            lock (gate)
            {
                if (!clients.ContainsKey(id))
                {
                    if (clients.Count >= 100)
                    {
                        var oldest = clients.Where(pair => ((JArray)pair.Value["activeRequests"]).Count == 0)
                            .OrderBy(pair => (long)pair.Value["lastSeen"]).FirstOrDefault();
                        if (oldest.Key != null) clients.Remove(oldest.Key);
                    }
                    clients[id] = new JObject { ["id"] = id, ["firstSeen"] = now, ["requestCount"] = 0, ["activeRequests"] = new JArray() };
                }
                var client = clients[id];
                client["name"] = Bounded((string)request["clientName"] ?? "Unidentified client", 120);
                client["processId"] = (int?)request["clientProcessId"] ?? 0;
                client["lastSeen"] = now; client["lastRequest"] = method;
                client["requestCount"] = (int)client["requestCount"] + 1;
                if (method == "submit") { client["lastTool"] = Bounded((string)request["tool"], 160); client["lastOperationId"] = Bounded((string)request["operationId"], 80); }
                ((JArray)client["activeRequests"]).Add(new JObject { ["id"] = key, ["method"] = method, ["startedAt"] = now });
                requests[key] = id;
            }
            return key;
        }

        /// <summary>Completes a tracked request and records its final timestamp and optional error code.</summary>
        public void End(string key, long now, string errorCode = null)
        {
            if (key == null) return;
            lock (gate)
            {
                if (!requests.TryGetValue(key, out var id)) return;
                requests.Remove(key);
                var client = clients[id];
                var active = (JArray)client["activeRequests"];
                active.FirstOrDefault(item => (string)item["id"] == key)?.Remove();
                client["lastSeen"] = now;
                if (errorCode != null) client["lastError"] = Bounded(errorCode, 160);
            }
        }

        /// <summary>Returns cloned client observations enriched with operation counts and recent-activity state.</summary>
        public JArray Connections(long now, JArray receipts)
        {
            lock (gate)
            {
                return new JArray(clients.Values.OrderByDescending(client => (long)client["lastSeen"]).Select(client => {
                    var value = (JObject)client.DeepClone();
                    var owned = receipts.Where(job => (string)job["clientId"] == (string)client["id"]).ToArray();
                    value["queuedJobs"] = owned.Count(job => (string)job["state"] == "queued");
                    value["runningJobs"] = owned.Count(job => (string)job["state"] == "running");
                    value["state"] = ((JArray)client["activeRequests"]).Count > 0 || (int)value["runningJobs"] > 0 ? "Active" :
                        now - (long)client["lastSeen"] <= 10000 ? "Idle (recently seen)" : "Not recently seen";
                    return value;
                }));
            }
        }

        /// <summary>Appends a bounded console entry and discards entries beyond the configured capacity.</summary>
        public void Log(string level, string source, string message, string details = "")
        {
            lock (gate)
            {
                console.Enqueue(new JObject { ["id"] = ++sequence, ["time"] = McpOperations.Now,
                    ["level"] = level, ["source"] = source, ["message"] = Bounded(message, 4096), ["details"] = Bounded(details, 8192) });
                while (console.Count > capacity) console.Dequeue();
            }
        }
        /// <summary>Returns cloned console entries in newest-first order.</summary>
        public JArray ConsoleEntries()
        {
            lock (gate) return new JArray(console.Reverse().Select(entry => entry.DeepClone()));
        }
        /// <summary>Clears the retained console entries under the diagnostic lock.</summary>
        public void ClearConsole() { lock (gate) console.Clear(); }
    }
}
#endif
