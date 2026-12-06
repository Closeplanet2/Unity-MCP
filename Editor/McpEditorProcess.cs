#if UNITY_EDITOR
using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Text;
using Newtonsoft.Json.Linq;

namespace Unity.MCP.Editor
{
    /// <summary>Nonblocking skill helper with owned process lifetime. No shell or visible console is created.</summary>
    public sealed class McpEditorProcess : IDisposable
    {
        private Process process;
        private Task<string> output, errors;
        private DateTime started;
        /// <summary>Gets whether this wrapper currently owns a process awaiting disposal or completion.</summary>
        public bool IsRunning => process != null;
        /// <summary>Runs Node itself to check its version and resolved executable without invoking a shell.</summary>
        public void CheckNode(string node, string project)
        {
            StartProcess(node, "-p " + Quote("JSON.stringify({version:process.versions.node,executable:process.execPath})"), project);
        }
        /// <summary>Quotes a process argument while preserving backslashes and embedded quotation marks.</summary>
        public static string Quote(string text)
        {
            var result = new StringBuilder("\""); int slashes = 0;
            foreach (char character in text)
            {
                if (character == '\\') { slashes++; continue; }
                result.Append('\\', character == '"' ? slashes * 2 + 1 : slashes).Append(character); slashes = 0;
            }
            return result.Append('\\', slashes * 2).Append('"').ToString();
        }

        /// <summary>Starts the Node command that inspects or installs skills for the supplied project.</summary>
        public void Start(string node, string script, string project, bool install)
        {
            StartProcess(node, Quote(script) + " " + (install ? "install-skills" : "skills") + " " + Quote(project), project);
        }

        /// <summary>Starts one owned process and asynchronously drains both output streams.</summary>
        private void StartProcess(string node, string arguments, string project)
        {
            if (process != null) throw new InvalidOperationException("A skills command is already running.");
            process = new Process { StartInfo = new ProcessStartInfo {
                FileName = node, Arguments = arguments,
                WorkingDirectory = project, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            } };
            try
            {
                process.Start(); started = DateTime.UtcNow;
                output = process.StandardOutput.ReadToEndAsync(); errors = process.StandardError.ReadToEndAsync();
            }
            catch { process.Dispose(); process = null; throw; }
        }
        /// <summary>Polls the skills command, returning its JSON result or error and enforcing the timeout.</summary>
        public bool TryComplete(out JObject result, out string error)
        {
            result = null; error = null;
            if (process == null) return false;
            if ((DateTime.UtcNow - started).TotalSeconds > 30)
            { Dispose(); error = "Node command timed out after 30 seconds. Check the executable and project access."; return true; }
            if (!process.HasExited || !output.IsCompleted || !errors.IsCompleted) return false;
            try
            {
                if (process.ExitCode != 0) error = errors.GetAwaiter().GetResult();
                else result = JObject.Parse(output.GetAwaiter().GetResult());
            }
            catch (Exception exception) { error = exception.Message; }
            finally { Dispose(); }
            return true;
        }
        /// <summary>Stops a still-running helper and releases its process handle.</summary>
        public void Dispose()
        {
            if (process == null) return;
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            finally { process.Dispose(); process = null; }
        }
    }
}
#endif
