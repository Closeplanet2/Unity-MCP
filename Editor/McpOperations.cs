#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Unity.MCP.Editor
{
    /// <summary>Durable job receipts. Only queued jobs can be cancelled; running synchronous Unity calls cannot.</summary>
    public sealed class McpOperations
    {
        private readonly object gate = new object();
        private readonly Dictionary<string, JObject> jobs = new Dictionary<string, JObject>();
        private readonly string directory;
        private readonly McpDiagnostics diagnostics;
        public const int MaxRecords = 512;
        public const int MaxQueued = 64;
        public const int MaxResultBytes = 1024 * 1024;
        /// <summary>Gets the current UTC time in Unix milliseconds.</summary>
        public static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        /// <summary>Loads retained receipts, expires old records and marks interrupted work after a reload.</summary>
        public McpOperations(string directory, McpDiagnostics diagnostics = null)
        {
            this.directory = directory;
            this.diagnostics = diagnostics;
            Directory.CreateDirectory(directory);
            foreach (string file in Directory.GetFiles(directory, "*.json"))
            {
                if (new FileInfo(file).Length > MaxResultBytes + 16384) continue;
                JObject job;
                try { job = JObject.Parse(File.ReadAllText(file)); }
                catch (JsonException) { continue; }
                string id = (string)job["id"];
                if (!ValidId(id) || Path.GetFileNameWithoutExtension(file) != id) continue;
                if (job["createdAt"]?.Type != JTokenType.Integer || job["deadline"]?.Type != JTokenType.Integer ||
                    job["arguments"]?.Type != JTokenType.Object || job["tool"]?.Type != JTokenType.String ||
                    job["generation"]?.Type != JTokenType.String || job["fingerprint"]?.Type != JTokenType.String ||
                    !new[] { "queued", "running", "completed", "failed", "cancelled", "unknown" }.Contains((string)job["state"])) continue;
                if ((long?)job["createdAt"] < Now - 86400000) { File.Delete(file); continue; }
                string state = (string)job["state"];
                if (state == "queued" || state == "running")
                {
                    job["state"] = state == "queued" ? "cancelled" : "unknown";
                    job["error"] = new McpFault(state == "queued" ? "EDITOR_RELOADED" : "OUTCOME_UNKNOWN",
                        "Editor reloaded or stopped before a terminal receipt was recorded.").ToJson();
                    Save(job);
                }
                if (jobs.Count < MaxRecords) jobs[id] = job;
            }
        }

        /// <summary>Checks that an operation identifier contains 32 lowercase hexadecimal characters.</summary>
        private static bool ValidId(string id) => Regex.IsMatch(id ?? "", "^[a-f0-9]{32}$");
        /// <summary>Returns the receipt file path for an operation identifier.</summary>
        private string PathFor(string id) => Path.Combine(directory, id + ".json");
        /// <summary>Writes UTF-8 content through a temporary file and atomically replaces an existing destination.</summary>
        public static void WriteAtomic(string path, string value)
        {
            string temporary = path + ".tmp";
            File.WriteAllText(temporary, value, new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        /// <summary>Persists an operation's current state to its receipt file.</summary>
        private void Save(JObject job) => WriteAtomic(PathFor((string)job["id"]), job.ToString(Formatting.None));
        /// <summary>Clones an operation while omitting its private arguments and fingerprint.</summary>
        private static JObject Receipt(JObject job)
        {
            var result = (JObject)job.DeepClone();
            result.Remove("arguments"); result.Remove("fingerprint");
            return result;
        }

        /// <summary>Persists queued work, reuses matching operation IDs and rejects conflicting IDs or exhausted capacity.</summary>
        public JObject Submit(string id, string tool, JObject arguments, string generation, long deadline, string clientId = null, string clientName = null)
        {
            if (!ValidId(id)) throw new McpFault("INVALID_ARGUMENT", "Operation ID must contain 32 lowercase hexadecimal characters.");
            if (deadline <= Now || deadline > Now + 600000) throw new McpFault("INVALID_ARGUMENT", "Deadline must be within the next ten minutes.");
            string fingerprint;
            using (var hash = SHA256.Create()) fingerprint = Convert.ToBase64String(hash.ComputeHash(
                Encoding.UTF8.GetBytes(tool + "\n" + arguments.ToString(Formatting.None))));
            lock (gate)
            {
                if (jobs.TryGetValue(id, out var previous))
                {
                    if ((string)previous["fingerprint"] != fingerprint) throw new McpFault("ID_CONFLICT", "Operation ID was used with different arguments.");
                    return Receipt(previous);
                }
                foreach (var expired in jobs.Where(pair => (long)pair.Value["createdAt"] < Now - 86400000 &&
                    (string)pair.Value["state"] != "running" && (string)pair.Value["state"] != "queued").Select(pair => pair.Key).ToArray())
                { File.Delete(PathFor(expired)); jobs.Remove(expired); }
                if (jobs.Count >= MaxRecords || jobs.Values.Count(j => (string)j["state"] == "queued") >= MaxQueued)
                    throw new McpFault("QUEUE_FULL", "Operation capacity reached; retrieve completed results and retry later.");
                var job = new JObject { ["id"] = id, ["tool"] = tool, ["arguments"] = arguments.DeepClone(),
                    ["fingerprint"] = fingerprint, ["generation"] = generation, ["createdAt"] = Now,
                    ["deadline"] = deadline, ["state"] = "queued", ["clientId"] = clientId, ["clientName"] = clientName };
                Save(job); jobs.Add(id, job);
                diagnostics?.Log("Info", "MCP", "Queued " + tool, "Operation: " + id + "\nClient: " + clientName);
                return Receipt(job);
            }
        }

        /// <summary>Returns a detached receipt for a retained operation.</summary>
        public JObject Get(string id)
        {
            lock (gate) return Receipt(Find(id));
        }
        /// <summary>Small detached summaries for the Editor window; large results are fetched only on selection.</summary>
        public JArray List()
        {
            lock (gate) return new JArray(jobs.Values.OrderByDescending(job => (long)job["createdAt"]).Select(job =>
                new JObject(job.Properties().Where(property => property.Name != "arguments" && property.Name != "fingerprint" &&
                    property.Name != "result").Select(property => new JProperty(property.Name, property.Value.DeepClone())))));
        }
        /// <summary>Finds a retained operation or reports that its outcome cannot be inferred from a missing receipt.</summary>
        private JObject Find(string id) => id != null && jobs.TryGetValue(id, out var job) ? job
            : throw new McpFault("UNKNOWN_OPERATION", "No retained receipt for this operation. Do not assume it did not execute.");
        /// <summary>Cancels queued work and returns a receipt indicating whether cancellation applied.</summary>
        public JObject Cancel(string id)
        {
            lock (gate)
            {
                var job = Find(id);
                if ((string)job["state"] == "queued") { job["state"] = "cancelled"; Save(job); diagnostics?.Log("Info", "MCP", "Cancelled queued operation", id); }
                var receipt = Receipt(job); receipt["cancellationApplied"] = (string)job["state"] == "cancelled";
                return receipt;
            }
        }
        /// <summary>Gets the number of operations currently awaiting execution.</summary>
        public int Queued { get { lock (gate) return jobs.Values.Count(j => (string)j["state"] == "queued"); } }

        /// <summary>Run at most one job per editor tick. Call only from Unity's main thread.</summary>
        public bool Tick(McpModuleRegistry registry, string generation, bool playing)
        {
            JObject job;
            lock (gate)
            {
                job = jobs.Values.Where(j => (string)j["state"] == "queued").OrderBy(j => (long)j["createdAt"]).FirstOrDefault();
                if (job == null) return false;
                if ((long)job["deadline"] <= Now || (string)job["generation"] != generation)
                {
                    job["state"] = "cancelled";
                    job["error"] = new McpFault("EXPIRED", "Deadline or editor generation changed before execution.").ToJson();
                    Save(job); return true;
                }
                job["state"] = "running"; Save(job);
                diagnostics?.Log("Info", "MCP", "Running " + (string)job["tool"], (string)job["id"]);
            }
            JToken result = null;
            JObject failure = null;
            try
            {
                var tool = registry.Get((string)job["tool"]);
                if (playing && !tool.AllowPlayMode) throw new McpFault("PLAY_MODE_UNSUPPORTED", "Stop play mode before running this tool.");
                result = tool.Execute((JObject)job["arguments"].DeepClone()) ?? JValue.CreateNull();
                if (Encoding.UTF8.GetByteCount(result.ToString(Formatting.None)) > MaxResultBytes)
                    throw new McpFault("RESULT_TOO_LARGE", "Tool ran but its result exceeds 1 MiB. Narrow the request; do not blindly repeat writes.");
            }
            catch (Exception error) { failure = error is McpFault fault ? fault.ToJson() : new McpFault("TOOL_FAILED", error.Message).ToJson(); }
            lock (gate)
            {
                job["state"] = failure == null ? "completed" : "failed";
                job["completedAt"] = Now;
                if (failure == null) job["result"] = result; else job["error"] = failure;
                Save(job);
                diagnostics?.Log(failure == null ? "Info" : "Error", "MCP", (failure == null ? "Completed " : "Failed ") + (string)job["tool"],
                    "Operation: " + (string)job["id"] + (failure == null ? "" : "\n" + failure.ToString(Formatting.None)));
            }
            return true;
        }
    }
}
#endif
