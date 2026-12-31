/*
    Copyright (C) 2014-2019 de4dot@gmail.com

    This file is part of dnSpy

    dnSpy is free software: you can redistribute it and/or modify
    it under the terms of the GNU General Public License as published by
    the Free Software Foundation, either version 3 of the License, or
    (at your option) any later version.

    dnSpy is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with dnSpy.  If not, see <http://www.gnu.org/licenses/>.
*/

using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using dnSpy.Contracts.Debugger;
using dnSpy.Contracts.Debugger.Breakpoints.Code;
using dnSpy.Contracts.Debugger.DotNet.Code;
using dnSpy.Debugger.DotNet.CorDebug.Impl;
using dnSpy.Debugger.DotNet.CorDebug.Impl.Evaluation;
using dnSpy.Debugger.DotNet.Metadata;
using Newtonsoft.Json.Linq;

namespace dnSpy.Debugger.DotNet.CorDebug.Ferrite.Plugins {
	/// <summary>
	/// Talks to the agent inside the debugged Ferrite server (loading it if needed) and manages breakpoints
	/// on plugin methods. Used by the Plugins window and the MCP server.
	/// </summary>
	[Export(typeof(FerriteAgentService))]
	sealed class FerriteAgentService {
		const string AgentResourceName = "dnSpy.FerriteAgent.dll";
		const string AgentEntryType = "dnSpy.FerriteAgent.AgentEntry";
		static readonly TimeSpan injectTimeout = TimeSpan.FromSeconds(20);

		readonly Lazy<DbgManager> dbgManager;
		readonly Lazy<DbgCodeBreakpointsService> breakpointsService;
		readonly Lazy<DbgDotNetCodeLocationFactory> locationFactory;
		readonly object lockObj = new object();
		FerriteAgentClient? client;
		DbgCodeBreakpoint? injectBreakpoint;
		string? injectLoaderFile;
		DateTime injectStarted;
		string? lastInjectError;
		int lastInjectFailedProcessId;

		[ImportingConstructor]
		FerriteAgentService(Lazy<DbgManager> dbgManager, Lazy<DbgCodeBreakpointsService> breakpointsService, Lazy<DbgDotNetCodeLocationFactory> locationFactory) {
			this.dbgManager = dbgManager;
			this.breakpointsService = breakpointsService;
			this.locationFactory = locationFactory;
		}

		public DbgManager DbgManager => dbgManager.Value;

		// ---- processes and modules ----

		/// <summary>
		/// The debugged Ferrite process (a CoreCLR process with Ferrite.Host loaded), preferring the current one
		/// </summary>
		public DbgProcess? FindFerriteProcess() {
			var mgr = dbgManager.Value;
			if (!mgr.IsDebugging)
				return null;
			var current = mgr.CurrentProcess.Current;
			if (current is not null && IsFerrite(current))
				return current;
			return mgr.Processes.FirstOrDefault(IsFerrite);
		}

		static bool IsFerrite(DbgProcess process) => FindModule(process, "Ferrite.Host.dll") is not null;

		static IEnumerable<DbgModule> CorDebugModules(DbgProcess process) {
			foreach (var runtime in process.Runtimes) {
				if (runtime.InternalRuntime is not DbgCorDebugInternalRuntimeImpl)
					continue;
				foreach (var module in runtime.Modules)
					yield return module;
			}
		}

		public static DbgModule? FindModule(DbgProcess process, string name) =>
			CorDebugModules(process).FirstOrDefault(a => StringComparer.OrdinalIgnoreCase.Equals(a.Name, name) || StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(a.Filename), name));

		public static DmdModule? GetReflectionModule(DbgModule module) => (module.InternalModule as DbgCorDebugInternalModuleImpl)?.ReflectionModule;

		/// <summary>
		/// Finds a module by MVID, or by the agent's module key (Harmony mods: every load of a mod has the same
		/// MVID but a new assembly name, see <see cref="ModuleKey"/>)
		/// </summary>
		public static DbgModule? FindModuleByMvid(DbgProcess process, Guid mvid) {
			var modules = CorDebugModules(process).ToArray();
			return modules.LastOrDefault(a => GetReflectionModule(a)?.ModuleVersionId == mvid)
				?? modules.LastOrDefault(a => GetReflectionModule(a) is DmdModule m && ModuleKey(m.ModuleVersionId, m.Assembly.GetName().Name) == mvid);
		}

		/// <summary>MD5 of a module's MVID and assembly name; must match the agent's Harmony.ModuleKey</summary>
		public static Guid ModuleKey(Guid mvid, string? assemblyName) {
			using var md5 = System.Security.Cryptography.MD5.Create();
			var bytes = System.Text.Encoding.UTF8.GetBytes("dnSpy.FerriteAgent|" + mvid.ToString() + "|" + assemblyName);
			return new Guid(md5.ComputeHash(bytes));
		}

		// ---- agent ----

		public string Status {
			get {
				lock (lockObj) {
					if (client?.IsConnected == true)
						return "Connected to the agent in process " + client.ProcessId.ToString();
					if (injectBreakpoint is not null || injectLoaderFile is not null)
						return "Loading the agent into the server...";
					if (lastInjectError is not null)
						return lastInjectError;
					return FindFerriteProcess() is null ? "Not debugging a Ferrite process" : "Not connected";
				}
			}
		}

		/// <summary>
		/// Returns a connection to the agent, loading the agent first if it isn't running yet. Call it from a
		/// background thread: it can wait for the server.
		/// </summary>
		public FerriteAgentClient GetClient(CancellationToken cancellationToken = default) {
			var process = FindFerriteProcess() ?? throw new FerriteAgentException("Not debugging a Ferrite server. Start one with Debug > Start Debugging > Ferrite, or attach to one with Debug > Attach to Process (Unity/Ferrite).");
			lock (lockObj) {
				if (client is not null && client.IsConnected && client.ProcessId == process.Id)
					return client;
				client?.Dispose();
				client = null;
			}

			var c = FerriteAgentClient.TryConnect(process.Id, 300);
			if (c is null) {
				if (process.State == DbgProcessState.Paused)
					throw new FerriteAgentException("The server is paused in the debugger: continue it to talk to the agent");
				lock (lockObj) {
					// Don't try again on every refresh after a failure; Reconnect resets this
					if (lastInjectFailedProcessId == process.Id && lastInjectError is not null)
						throw new FerriteAgentException(lastInjectError);
				}
				StartInjection(process);
				var sw = Stopwatch.StartNew();
				while (c is null && sw.Elapsed < injectTimeout) {
					cancellationToken.ThrowIfCancellationRequested();
					c = FerriteAgentClient.TryConnect(process.Id, 250);
					if (c is null)
						Thread.Sleep(100);
				}
				bool usedPlugin;
				lock (lockObj)
					usedPlugin = injectLoaderFile is not null;
				StopInjection();
				if (c is null) {
					lock (lockObj) {
						lastInjectFailedProcessId = process.Id;
						lastInjectError = usedPlugin ?
							"Couldn't load the agent: Oxide didn't load the loader plugin (oxide/plugins/DnSpyAgentLoader.cs). Check the server log, then press Reconnect." :
							"Couldn't load the agent into the server. Is it running frames (not paused or loading)? Is 'Enable property evaluation and other implicit function calls' on in Options > Debugger? Press Reconnect to try again.";
					}
					throw new FerriteAgentException(lastInjectError!);
				}
			}
			lock (lockObj) {
				lastInjectError = null;
				lastInjectFailedProcessId = 0;
				client = c;
			}
			return c;
		}

		/// <summary>Forgets a failed attempt to load the agent so the next request tries again</summary>
		public void ResetConnection() {
			lock (lockObj) {
				lastInjectError = null;
				lastInjectFailedProcessId = 0;
				client?.Dispose();
				client = null;
			}
		}

		public JToken? Call(string cmd, JObject? args = null, int timeoutMs = 6000, CancellationToken cancellationToken = default) {
			// All managed threads are frozen while the debugger has the process paused, the agent's too
			if (FindFerriteProcess() is DbgProcess p && p.State == DbgProcessState.Paused)
				throw new FerriteAgentException("The server is paused in the debugger: plugin values are only available while it runs (continue it first)");
			var c = GetClient(cancellationToken);
			return c.Request(cmd, args, timeoutMs);
		}

		static string ExtractAgent() {
			using var stream = typeof(FerriteAgentService).Assembly.GetManifestResourceStream(AgentResourceName) ?? throw new FerriteAgentException("The agent isn't embedded in this dnSpy build");
			var bytes = new byte[stream.Length];
			int read = 0;
			while (read < bytes.Length) {
				int n = stream.Read(bytes, read, bytes.Length - read);
				if (n <= 0)
					break;
				read += n;
			}
			string hash;
			using (var sha = SHA256.Create())
				hash = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").Substring(0, 16);
			var dir = Path.Combine(Path.GetTempPath(), "dnSpy", "FerriteAgent", hash);
			var file = Path.Combine(dir, AgentResourceName);
			if (!File.Exists(file)) {
				Directory.CreateDirectory(dir);
				var tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
				File.WriteAllBytes(tmp, bytes);
				try {
					File.Move(tmp, file);
				}
				catch (IOException) {
					File.Delete(tmp);	// Another dnSpy wrote it first
				}
			}
			return file;
		}

		// How the agent is loaded:
		//	- Oxide servers: a tiny plugin is written to oxide/plugins; Oxide compiles and loads it and its Init()
		//	  loads the agent. The file is deleted again once the agent runs. Works when attached too.
		//	- Other servers started by dnSpy: a hidden breakpoint at the start of EngineHost.RunFramePhases (run on
		//	  the main thread every frame) whose condition loads the agent and returns false, so the server never
		//	  stops. Its code isn't optimized, so the condition can be evaluated there. In optimized code (when
		//	  dnSpy attached) the breakpoint isn't at a safe point and evaluation fails, so it's not used then.
		void StartInjection(DbgProcess process) {
			lock (lockObj) {
				if ((injectBreakpoint is not null && !injectBreakpoint.IsClosed || injectLoaderFile is not null) && DateTime.UtcNow - injectStarted < injectTimeout)
					return;
			}
			var agentFile0 = ExtractAgent();
			var oxideCore = FindModule(process, "Oxide.Core.dll");
			var pluginsDir = oxideCore is null || string.IsNullOrEmpty(oxideCore.Filename) ? null : Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(oxideCore.Filename)!)!, "plugins");
			if (pluginsDir is not null && Directory.Exists(pluginsDir)) {
				var loader = Path.Combine(pluginsDir, "DnSpyAgentLoader.cs");
				File.WriteAllText(loader, GetLoaderPlugin(agentFile0));
				lock (lockObj) {
					injectLoaderFile = loader;
					injectStarted = DateTime.UtcNow;
				}
				return;
			}
			bool startedByDnSpy = process.Runtimes.Any(r => (r.InternalRuntime as DbgCorDebugInternalRuntimeImpl)?.Engine.StartKind == dnSpy.Contracts.Debugger.Engine.DbgStartKind.Start);
			if (!startedByDnSpy)
				throw new FerriteAgentException("This server has no Oxide, and dnSpy attached to it, so the agent can't be loaded (its code is optimized). Start the server from dnSpy (Debug > Start Debugging > Ferrite) instead.");
			var module = FindModule(process, "Ferrite.Host.dll") ?? throw new FerriteAgentException("Ferrite.Host.dll isn't loaded yet");
			var reflectionModule = GetReflectionModule(module) ?? throw new FerriteAgentException("No metadata for Ferrite.Host.dll");
			var method = reflectionModule.GetType("Ferrite.Host.EngineHost")?.GetMethod("RunFramePhases", DmdBindingFlags.Instance | DmdBindingFlags.Public | DmdBindingFlags.NonPublic)
				?? throw new FerriteAgentException("Ferrite.Host.EngineHost.RunFramePhases wasn't found");
			var moduleId = DbgEngineImpl.TryGetModuleId(module) ?? throw new FerriteAgentException("No module id for Ferrite.Host.dll");
			var agentFile = agentFile0;
			var condition = "System.Reflection.Assembly.LoadFrom(@\"" + agentFile.Replace("\"", "\"\"") + "\").GetType(\"" + AgentEntryType + "\").GetMethod(\"Start\").Invoke(null, null) == null";
			var location = locationFactory.Value.Create(moduleId, (uint)method.MetadataToken, 0);
			var settings = new DbgCodeBreakpointSettings {
				IsEnabled = true,
				Condition = new DbgCodeBreakpointCondition(DbgCodeBreakpointConditionKind.IsTrue, condition),
			};
			var bp = breakpointsService.Value.Add(new DbgCodeBreakpointInfo(location, settings, DbgCodeBreakpointOptions.Hidden));
			lock (lockObj) {
				injectBreakpoint = bp;
				injectStarted = DateTime.UtcNow;
			}
		}

		void StopInjection() {
			DbgCodeBreakpoint? bp;
			string? loader;
			lock (lockObj) {
				bp = injectBreakpoint;
				injectBreakpoint = null;
				loader = injectLoaderFile;
				injectLoaderFile = null;
			}
			if (bp is not null && !bp.IsClosed)
				breakpointsService.Value.Remove(bp);
			if (loader is not null) {
				// Oxide unloads the plugin when its file goes; the agent stays loaded
				try { File.Delete(loader); } catch { }
			}
		}

		static string GetLoaderPlugin(string agentFile) =>
			"// Written by dnSpy to load its agent (Plugins window, MCP server). dnSpy deletes this file again.\r\n" +
			"namespace Oxide.Plugins\r\n{\r\n" +
			"    [Info(\"dnSpy Agent Loader\", \"dnSpy\", \"1.0.0\")]\r\n" +
			"    [Description(\"Loads dnSpy's in-process agent. Temporary.\")]\r\n" +
			"    public class DnSpyAgentLoader : CovalencePlugin\r\n    {\r\n" +
			"        private void Init()\r\n        {\r\n" +
			"            System.Reflection.Assembly.LoadFrom(@\"" + agentFile.Replace("\"", "\"\"") + "\").GetType(\"" + AgentEntryType + "\").GetMethod(\"Start\").Invoke(null, null);\r\n" +
			"        }\r\n    }\r\n}\r\n";

		// ---- plugin method breakpoints ----

		/// <summary>A plugin method, identified by name so it survives plugin reloads</summary>
		public readonly struct PluginMethodKey : IEquatable<PluginMethodKey> {
			public string Plugin { get; }
			public string DeclaringType { get; }
			public string Signature { get; }
			public PluginMethodKey(string plugin, string declaringType, string signature) {
				Plugin = plugin;
				DeclaringType = declaringType;
				Signature = signature;
			}
			public bool Equals(PluginMethodKey other) => StringComparer.OrdinalIgnoreCase.Equals(Plugin, other.Plugin) && DeclaringType == other.DeclaringType && Signature == other.Signature;
			public override bool Equals(object? obj) => obj is PluginMethodKey k && Equals(k);
			public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(Plugin) ^ DeclaringType.GetHashCode() ^ Signature.GetHashCode();
			public override string ToString() => Plugin + ": " + DeclaringType + "." + Signature;
		}

		sealed class PluginBreakpoint {
			public Guid Mvid;
			public DbgCodeBreakpoint? Breakpoint;
		}

		readonly Dictionary<PluginMethodKey, PluginBreakpoint> pluginBreakpoints = new Dictionary<PluginMethodKey, PluginBreakpoint>();
		Timer? followTimer;
		int following;

		// While there are plugin breakpoints, checks every 2 s whether Oxide reloaded their plugins (a new
		// assembly, so a new MVID) and moves the breakpoints to the new code
		void FollowReloads() {
			if (Interlocked.Exchange(ref following, 1) != 0)
				return;
			try {
				string[] plugins;
				lock (lockObj) {
					PruneRemovedBreakpoints();
					plugins = pluginBreakpoints.Keys.Select(a => a.Plugin).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
					if (plugins.Length == 0) {
						followTimer?.Dispose();
						followTimer = null;
						return;
					}
				}
				var process = FindFerriteProcess();
				if (process is null || process.State != DbgProcessState.Running)
					return;
				if (Call("plugins", new JObject { ["includeCore"] = true }, 5000) is not JArray list)
					return;
				foreach (var p in list.OfType<JObject>()) {
					var name = p.Value<string>("name");
					if (name is null || !plugins.Contains(name, StringComparer.OrdinalIgnoreCase) || !Guid.TryParse(p.Value<string>("mvid"), out var mvid))
						continue;
					if (!HasPendingBreakpoints(name, mvid))
						continue;
					if ((Call("methods", new JObject { ["plugin"] = name }, 5000) as JObject)?["methods"] is JArray methods)
						UpdatePluginBreakpoints(name, mvid, methods);
				}
			}
			catch {
				// Not connected, paused, plugin reloading: try again next time
			}
			finally {
				Interlocked.Exchange(ref following, 0);
			}
		}

		public bool HasPluginBreakpoint(PluginMethodKey key) {
			lock (lockObj) {
				PruneRemovedBreakpoints();
				return pluginBreakpoints.ContainsKey(key);
			}
		}

		// A plugin breakpoint whose breakpoint is closed was removed by the user (Breakpoints window, or the
		// MCP remove_breakpoint tool): this service sets Breakpoint to null when it removes one itself
		void PruneRemovedBreakpoints() {
			foreach (var kv in pluginBreakpoints.ToArray()) {
				if (kv.Value.Breakpoint is not null && kv.Value.Breakpoint.IsClosed)
					pluginBreakpoints.Remove(kv.Key);
			}
		}

		/// <summary>Removes plugin breakpoints without asking the agent (it can't answer while the process is paused)</summary>
		public int RemovePluginBreakpoints(string plugin, string method) {
			int count = 0;
			lock (lockObj) {
				foreach (var kv in pluginBreakpoints.ToArray()) {
					if (!StringComparer.OrdinalIgnoreCase.Equals(kv.Key.Plugin, plugin))
						continue;
					var sig = kv.Key.Signature;
					int paren = sig.IndexOf('(');
					var name = paren < 0 ? sig : sig.Substring(0, paren);
					name = name.Substring(name.LastIndexOf(' ') + 1);
					// Readable names of obfuscated names match too (see IdentifierEscaper.MakeReadable)
					if (sig != method && name != method && dnSpy.Contracts.Decompiler.IdentifierEscaper.MakeReadable(sig) != method && dnSpy.Contracts.Decompiler.IdentifierEscaper.MakeReadable(name) != method)
						continue;
					pluginBreakpoints.Remove(kv.Key);
					if (kv.Value.Breakpoint is not null && !kv.Value.Breakpoint.IsClosed)
						breakpointsService.Value.Remove(kv.Value.Breakpoint);
					count++;
				}
			}
			return count;
		}

		public PluginMethodKey[] GetPluginBreakpoints() {
			lock (lockObj) {
				PruneRemovedBreakpoints();
				return pluginBreakpoints.Keys.ToArray();
			}
		}

		/// <summary>
		/// Adds or removes a breakpoint at the start of a plugin method in the plugin's current assembly
		/// </summary>
		public string? SetPluginBreakpoint(PluginMethodKey key, Guid mvid, int token, bool enable) {
			lock (lockObj) {
				if (pluginBreakpoints.TryGetValue(key, out var existing)) {
					pluginBreakpoints.Remove(key);
					if (existing.Breakpoint is not null && !existing.Breakpoint.IsClosed)
						breakpointsService.Value.Remove(existing.Breakpoint);
				}
				if (!enable)
					return null;
				var pb = new PluginBreakpoint { Mvid = mvid };
				pluginBreakpoints[key] = pb;
				var error = AddBreakpoint(pb, mvid, token);
				followTimer ??= new Timer(_ => FollowReloads(), null, 2000, 2000);
				return error;
			}
		}

		string? AddBreakpoint(PluginBreakpoint pb, Guid mvid, int token) {
			var process = FindFerriteProcess();
			if (process is null)
				return "Not debugging a Ferrite process";
			var module = FindModuleByMvid(process, mvid);
			if (module is null)
				return "The plugin's assembly isn't loaded in the debugger yet";
			var moduleId = DbgEngineImpl.TryGetModuleId(module);
			if (moduleId is null)
				return "No module id for " + module.Name;
			var location = locationFactory.Value.Create(moduleId.Value, (uint)token, 0);
			pb.Breakpoint = breakpointsService.Value.Add(new DbgCodeBreakpointInfo(location, new DbgCodeBreakpointSettings { IsEnabled = true }));
			pb.Mvid = mvid;
			return null;
		}

		/// <summary>
		/// Moves breakpoints of <paramref name="plugin"/> to its newest assembly after Oxide reloaded it.
		/// <paramref name="methods"/> is the agent's 'methods' result for the plugin.
		/// </summary>
		public void UpdatePluginBreakpoints(string plugin, Guid mvid, JArray methods) {
			lock (lockObj) {
				foreach (var kv in pluginBreakpoints.ToArray()) {
					if (!StringComparer.OrdinalIgnoreCase.Equals(kv.Key.Plugin, plugin))
						continue;
					var pb = kv.Value;
					// The user removed it (Breakpoints window, remove_breakpoint): don't bring it back after a reload
					if (pb.Breakpoint is not null && pb.Breakpoint.IsClosed) {
						pluginBreakpoints.Remove(kv.Key);
						continue;
					}
					if (pb.Mvid == mvid && pb.Breakpoint is not null)
						continue;
					if (pb.Breakpoint is not null && !pb.Breakpoint.IsClosed)
						breakpointsService.Value.Remove(pb.Breakpoint);
					pb.Breakpoint = null;
					var m = methods.OfType<JObject>().FirstOrDefault(a => a.Value<string>("declaringType") == kv.Key.DeclaringType && a.Value<string>("signature") == kv.Key.Signature);
					if (m is null)
						continue;	// Method was removed or renamed, keep the key in case it comes back
					AddBreakpoint(pb, mvid, m.Value<int>("token"));
				}
			}
		}

		public bool HasPendingBreakpoints(string plugin, Guid mvid) {
			lock (lockObj)
				return pluginBreakpoints.Any(kv => StringComparer.OrdinalIgnoreCase.Equals(kv.Key.Plugin, plugin) && (kv.Value.Mvid != mvid || kv.Value.Breakpoint is null));
		}
	}
}
