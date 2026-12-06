#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace Unity.MCP.Editor
{
    /// <summary>Implemented by optional Editor assemblies; no module dependency is required by the bridge.</summary>
    public interface IUnityMcpModule
    {
        /// <summary>Gets the stable module identifier used to prefix its tool names.</summary>
        string Id { get; }
        /// <summary>Gets the module version advertised in the provider catalog.</summary>
        string Version { get; }
        /// <summary>Returns the tool descriptions and handlers registered by this module.</summary>
        IEnumerable<McpTool> GetTools();
    }

    /// <summary>Execution always occurs on Unity's main thread. Validate arguments before side effects.</summary>
    public sealed class McpTool
    {
        /// <summary>Gets the fully qualified MCP tool name.</summary>
        public string Name { get; }
        /// <summary>Gets the description advertised to MCP clients.</summary>
        public string Description { get; }
        /// <summary>Gets the JSON object schema describing accepted arguments.</summary>
        public JObject InputSchema { get; }
        /// <summary>Gets whether the tool advertises read-only execution.</summary>
        public bool ReadOnly { get; }
        /// <summary>Gets whether the tool may execute while Unity is in Play Mode.</summary>
        public bool AllowPlayMode { get; }
        /// <summary>Gets the handler invoked on Unity's main thread with validated arguments.</summary>
        public Func<JObject, JToken> Execute { get; }

        /// <summary>Stores a tool's public schema, handler and execution restrictions.</summary>
        public McpTool(string name, string description, JObject inputSchema, Func<JObject, JToken> execute,
            bool readOnly = true, bool allowPlayMode = false)
        {
            Name = name;
            Description = description;
            InputSchema = inputSchema;
            Execute = execute;
            ReadOnly = readOnly;
            AllowPlayMode = allowPlayMode;
        }
    }

    /// <summary>Carries a stable bridge error code alongside an explanatory exception message.</summary>
    public sealed class McpFault : Exception
    {
        /// <summary>Gets the machine-readable bridge error code.</summary>
        public string Code { get; }
        /// <summary>Creates a bridge fault with its code and explanatory message.</summary>
        public McpFault(string code, string message) : base(message) { Code = code; }
        /// <summary>Returns the error code and message as a JSON object.</summary>
        public JObject ToJson() => new JObject { ["code"] = Code, ["message"] = Message };
    }

    /// <summary>Registration is atomic per module. A broken provider does not disable healthy providers.</summary>
    public sealed class McpModuleRegistry
    {
        private readonly Dictionary<string, McpTool> tools = new Dictionary<string, McpTool>(StringComparer.Ordinal);
        private readonly HashSet<string> moduleIds = new HashSet<string>(StringComparer.Ordinal);
        private readonly JArray modules = new JArray();
        private readonly JArray errors = new JArray();
        /// <summary>Gets a detached snapshot of registered modules and registration errors.</summary>
        public JObject Catalog => new JObject { ["modules"] = modules.DeepClone(), ["errors"] = errors.DeepClone() };

        /// <summary>Registers a provider's complete tool set atomically, recording invalid providers as catalog errors.</summary>
        public void Register(Func<IUnityMcpModule> create)
        {
            try
            {
                var module = create() ?? throw new ArgumentException("Provider returned null.");
                if (!Regex.IsMatch(module.Id ?? "", "^[a-z][a-z0-9_]{0,39}$") || moduleIds.Contains(module.Id))
                    throw new ArgumentException("Invalid or duplicate module ID: " + module.Id);
                if (string.IsNullOrWhiteSpace(module.Version)) throw new ArgumentException("Module version is required.");
                var entries = module.GetTools().ToArray();
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var tool in entries)
                {
                    if (tool == null || !Regex.IsMatch(tool.Name ?? "", "^unity_" + module.Id + "_[a-z0-9_]+$") ||
                        tools.ContainsKey(tool.Name) || !names.Add(tool.Name)) throw new ArgumentException("Invalid or duplicate tool name.");
                    if (tool.Execute == null || string.IsNullOrWhiteSpace(tool.Description) ||
                        (string)tool.InputSchema?["type"] != "object") throw new ArgumentException("Tool requires a description, object schema and handler.");
                }
                var descriptors = new JArray(entries.Select(tool => new JObject {
                    ["name"] = tool.Name, ["description"] = tool.Description, ["inputSchema"] = tool.InputSchema.DeepClone(),
                    ["annotations"] = new JObject { ["readOnlyHint"] = tool.ReadOnly, ["destructiveHint"] = !tool.ReadOnly,
                        ["idempotentHint"] = tool.ReadOnly, ["openWorldHint"] = false }, ["allowPlayMode"] = tool.AllowPlayMode
                }));
                foreach (var tool in entries) tools.Add(tool.Name, tool);
                moduleIds.Add(module.Id);
                modules.Add(new JObject { ["id"] = module.Id, ["version"] = module.Version, ["tools"] = descriptors });
            }
            catch (Exception error) { errors.Add(error.GetBaseException().Message); }
        }

        /// <summary>Returns a registered tool or throws an unknown-tool fault.</summary>
        public McpTool Get(string name) => name != null && tools.TryGetValue(name, out var tool)
            ? tool : throw new McpFault("UNKNOWN_TOOL", "Tool is not registered: " + name);
    }
}
#endif
