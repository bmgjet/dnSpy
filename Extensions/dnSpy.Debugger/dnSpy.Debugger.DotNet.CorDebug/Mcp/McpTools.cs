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
using System.Text;
using System.Threading;
using System.Windows;
using dnlib.DotNet;
using dnSpy.Contracts.Debugger;
using dnSpy.Contracts.Debugger.Breakpoints.Code;
using dnSpy.Contracts.Debugger.CallStack;
using dnSpy.Contracts.Debugger.DotNet.Code;
using dnSpy.Contracts.Debugger.DotNet.CorDebug;
using dnSpy.Contracts.Debugger.Evaluation;
using dnSpy.Contracts.Debugger.Steppers;
using dnSpy.Contracts.Debugger.Text;
using dnSpy.Contracts.Decompiler;
using dnSpy.Contracts.Documents;
using dnSpy.Debugger.DotNet.CorDebug.Ferrite;
using dnSpy.Debugger.DotNet.CorDebug.Ferrite.Plugins;
using dnSpy.Debugger.DotNet.CorDebug.Impl;
using dnSpy.Debugger.DotNet.CorDebug.Impl.Attach;
using dnSpy.Debugger.DotNet.CorDebug.Impl.Evaluation;
using dnSpy.Debugger.DotNet.Metadata;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace dnSpy.Debugger.DotNet.CorDebug.Mcp {
	/// <summary>
	/// The tools the MCP server offers. See MCP.md in the repository for how to use them.
	/// </summary>
	[Export(typeof(McpTools))]
	sealed class McpTools {
		public const string Instructions =
			"dnSpy: a .NET decompiler and debugger, with extra support for Ferrite (Rust) servers and their Oxide plugins. " +
			"Start with 'status'. Decompile with find_types/type_members/decompile. Debug a Ferrite server with list_processes + attach (or start_ferrite), " +
			"then break/continue/step/wait_for_pause, threads/stack/locals/evaluate, add_breakpoint. " +
			"Oxide plugins (live, without pausing the server): plugins_list, plugin_values (browse by path), plugin_set/plugin_lock, plugin_search, " +
			"plugin_methods/plugin_breakpoint, plugin_source_get/plugin_source_set (edit code; Oxide recompiles and reloads). " +
			"Plugin paths: plugin:<name>/m:<member>/i:<index>/k:<key>/w:<member.path>=<value>; roots also harmony:<mod name> (Harmony mods; then t:<type>), type:<full type name>, players, entities.";

		sealed class Tool {
			public string Name = "";
			public string Description = "";
			public JObject Schema = new JObject();
			public Func<JObject, JToken?> Handler = _ => null;
			public bool ReadOnly;
		}

		readonly Lazy<DbgManager> dbgManager;
		readonly Lazy<FerriteAgentService> agent;
		readonly Lazy<DbgCodeBreakpointsService> breakpoints;
		readonly Lazy<DbgDotNetCodeLocationFactory> locationFactory;
		readonly Lazy<DbgLanguageService> languageService;
		readonly Lazy<IDsDocumentService> documentService;
		readonly Lazy<IDecompilerService> decompilerService;
		readonly Lazy<PluginDecompiler> pluginDecompiler;
		readonly List<Tool> tools = new List<Tool>();
		readonly object outputLock = new object();
		readonly LinkedList<string> output = new LinkedList<string>();
		long outputCounter;
		bool hookedMessages;

		[ImportingConstructor]
		McpTools(Lazy<DbgManager> dbgManager, Lazy<FerriteAgentService> agent, Lazy<DbgCodeBreakpointsService> breakpoints, Lazy<DbgDotNetCodeLocationFactory> locationFactory,
			Lazy<DbgLanguageService> languageService, Lazy<IDsDocumentService> documentService, Lazy<IDecompilerService> decompilerService, Lazy<PluginDecompiler> pluginDecompiler) {
			this.pluginDecompiler = pluginDecompiler;
			this.dbgManager = dbgManager;
			this.agent = agent;
			this.breakpoints = breakpoints;
			this.locationFactory = locationFactory;
			this.languageService = languageService;
			this.documentService = documentService;
			this.decompilerService = decompilerService;
			Register();
		}

		// ---- protocol ----

		public JArray GetToolList() {
			HookMessages();
			var array = new JArray();
			foreach (var t in tools) {
				var o = new JObject { ["name"] = t.Name, ["description"] = t.Description, ["inputSchema"] = t.Schema };
				if (t.ReadOnly)
					o["annotations"] = new JObject { ["readOnlyHint"] = true };
				array.Add(o);
			}
			return array;
		}

		public JObject Call(string name, JObject args) {
			HookMessages();
			var tool = tools.FirstOrDefault(a => a.Name == name);
			if (tool is null)
				return ToolResult("Unknown tool: " + name, isError: true);
			try {
				var result = Readable(tool.Handler(args), null);
				var text = result is null ? "OK" : result.Type == JTokenType.String ? (string)result! : result.ToString(Formatting.Indented);
				return ToolResult(text, isError: false);
			}
			catch (Exception ex) {
				var e = ex is System.Reflection.TargetInvocationException tie && tie.InnerException is not null ? tie.InnerException : ex;
				return ToolResult(e.Message, isError: true);
			}
		}

		// Obfuscated names (eg. made of invisible characters) are returned as readable names, the same ones dnSpy's
		// windows show. Tools accept them as input too. "text" (a raw value to edit), "source" and "code" are left as is.
		static JToken? Readable(JToken? token, string? key) {
			switch (token) {
			case JValue v when v.Type == JTokenType.String:
				if (key == "text" || key == "source" || key == "code")
					return v;
				var str = (string)v!;
				var readable = key == "path" ? PluginsControl.ReadablePath(str) : IdentifierEscaper.MakeReadable(str);
				return ReferenceEquals(readable, str) || readable == str ? v : new JValue(readable);
			case JObject o:
				foreach (var prop in o.Properties().ToList()) {
					var nv = Readable(prop.Value, prop.Name);
					if (!ReferenceEquals(nv, prop.Value))
						prop.Value = nv!;
				}
				return o;
			case JArray a:
				for (int i = 0; i < a.Count; i++) {
					var nv = Readable(a[i], key);
					if (!ReferenceEquals(nv, a[i]))
						a[i] = nv!;
				}
				return a;
			default:
				return token;
			}
		}

		static bool NameIs(string? actual, string name) => actual == name || (actual is not null && IdentifierEscaper.MakeReadable(actual) == name);

		static JObject ToolResult(string text, bool isError) {
			const int MaxText = 400000;
			if (text.Length > MaxText)
				text = text.Substring(0, MaxText) + "\n... (truncated)";
			return new JObject { ["content"] = new JArray { new JObject { ["type"] = "text", ["text"] = text } }, ["isError"] = isError };
		}

		void Add(string name, string description, JObject schema, Func<JObject, JToken?> handler, bool readOnly = false) =>
			tools.Add(new Tool { Name = name, Description = description, Schema = schema, Handler = handler, ReadOnly = readOnly });

		static JObject Schema(params (string name, string type, string description, bool required)[] props) {
			var properties = new JObject();
			var required = new JArray();
			foreach (var (name, type, description, req) in props) {
				properties[name] = new JObject { ["type"] = type, ["description"] = description };
				if (req)
					required.Add(name);
			}
			var o = new JObject { ["type"] = "object", ["properties"] = properties };
			if (required.Count > 0)
				o["required"] = required;
			return o;
		}

		static string Str(JObject a, string name) => a.Value<string>(name) is string s && s.Length > 0 ? s : throw new ArgumentException($"'{name}' is required");
		static string? OptStr(JObject a, string name) => a.Value<string>(name) is string s && s.Length > 0 ? s : null;
		static int Int(JObject a, string name, int def) => a[name]?.Type == JTokenType.Integer ? a.Value<int>(name) : def;
		static bool Bool(JObject a, string name, bool def) => a[name]?.Type == JTokenType.Boolean ? a.Value<bool>(name) : def;

		// ---- threads ----

		static T OnUI<T>(Func<T> func) {
			var dispatcher = Application.Current?.Dispatcher ?? throw new InvalidOperationException("No UI thread");
			if (dispatcher.CheckAccess())
				return func();
			return dispatcher.Invoke(func, System.Windows.Threading.DispatcherPriority.Send, CancellationToken.None, TimeSpan.FromSeconds(60));
		}

		T OnDbg<T>(Func<T> func) {
			var dispatcher = dbgManager.Value.Dispatcher;
			if (dispatcher.CheckAccess())
				return func();
			T result = default!;
			Exception? error = null;
			using var done = new ManualResetEventSlim();
			dispatcher.BeginInvoke(() => {
				try {
					result = func();
				}
				catch (Exception ex) {
					error = ex;
				}
				finally {
					done.Set();
				}
			});
			if (!done.Wait(TimeSpan.FromSeconds(60)))
				throw new TimeoutException("The debugger didn't answer in time");
			if (error is not null)
				throw error;
			return result;
		}

		// ---- debug output buffer ----

		void HookMessages() {
			if (hookedMessages)
				return;
			hookedMessages = true;
			dbgManager.Value.Message += (s, e) => {
				string? line = e switch {
					DbgMessageProgramMessageEventArgs pm => "[program] " + pm.Message.TrimEnd(),
					DbgMessageAsyncProgramMessageEventArgs am => "[" + am.Source.ToString().ToLowerInvariant() + "] " + am.Message.TrimEnd(),
					DbgMessageExceptionThrownEventArgs ex => "[exception] " + ex.Exception.Id.Name + (ex.Exception.Message is string m ? ": " + m : "") + (ex.Exception.IsUnhandled ? " (unhandled)" : ""),
					DbgMessageBoundBreakpointEventArgs bp => "[breakpoint] #" + bp.BoundBreakpoint.Breakpoint.Id.ToString() + " hit",
					DbgMessageProcessCreatedEventArgs pc => "[process] created " + pc.Process.Id.ToString(),
					DbgMessageProcessExitedEventArgs px => "[process] exited " + px.Process.Id.ToString() + " code " + px.ExitCode.ToString(),
					DbgMessageBreakEventArgs => "[break]",
					DbgMessageEntryPointBreakEventArgs => "[break] entry point",
					DbgMessageStepCompleteEventArgs sc => "[step] complete" + (sc.Error is string err ? ": " + err : ""),
					DbgMessageUserMessageEventArgs um => "[dnSpy] " + um.Message,
					_ => null,
				};
				if (line is null)
					return;
				lock (outputLock) {
					output.AddLast(DateTime.Now.ToString("HH:mm:ss.fff") + " " + line);
					outputCounter++;
					while (output.Count > 2000)
						output.RemoveFirst();
				}
			};
		}

		// ---- helpers ----

		DbgProcess Process(JObject a) {
			var mgr = dbgManager.Value;
			if (!mgr.IsDebugging)
				throw new InvalidOperationException("Not debugging. Use attach or start_ferrite first.");
			if (a.Value<int?>("processId") is int pid)
				return mgr.Processes.FirstOrDefault(p => p.Id == pid) ?? throw new ArgumentException("No debugged process " + pid.ToString());
			return mgr.CurrentProcess.Current ?? mgr.Processes.FirstOrDefault() ?? throw new InvalidOperationException("No process");
		}

		DbgThread Thread(JObject a) {
			var process = Process(a);
			if (a["threadId"]?.Type == JTokenType.Integer) {
				var id = a.Value<ulong>("threadId");
				return process.Threads.FirstOrDefault(t => t.Id == id) ?? throw new ArgumentException("No thread " + id.ToString());
			}
			return dbgManager.Value.CurrentThread.Current ?? process.Threads.FirstOrDefault(t => t.IsMain) ?? process.Threads.FirstOrDefault() ?? throw new InvalidOperationException("No thread");
		}

		void RequirePaused(DbgProcess process) {
			if (process.State != DbgProcessState.Paused)
				throw new InvalidOperationException("The process is running. Pause it with 'break' (or wait for a breakpoint with 'wait_for_pause') first.");
		}

		static JObject Location(DbgStackFrame frame) {
			var o = new JObject { ["module"] = frame.Module?.Name };
			if (frame.Location is DbgDotNetCodeLocation loc) {
				o["token"] = "0x" + loc.Token.ToString("X8");
				o["ilOffset"] = loc.Offset;
				var method = frame.Module is null ? null : FerriteAgentService.GetReflectionModule(frame.Module)?.ResolveMethod((int)loc.Token, DmdResolveOptions.None);
				if (method is not null)
					o["method"] = method.DeclaringType?.FullName + "." + method.Name;
			}
			return o;
		}

		string FormatFrame(DbgLanguage language, DbgStackFrame frame) {
			var ctx = language.CreateContext(frame);
			try {
				var evalInfo = new DbgEvaluationInfo(ctx, frame);
				var sb = new StringBuilder();
				language.Formatter.FormatFrame(evalInfo, new DbgStringBuilderTextWriter(sb),
					DbgStackFrameFormatterOptions.ModuleNames | DbgStackFrameFormatterOptions.ParameterTypes | DbgStackFrameFormatterOptions.ParameterNames | DbgStackFrameFormatterOptions.DeclaringTypes | DbgStackFrameFormatterOptions.Namespaces | DbgStackFrameFormatterOptions.IntrinsicTypeKeywords,
					DbgValueFormatterOptions.None, null);
				return sb.ToString();
			}
			finally {
				ctx.Close();
			}
		}

		JObject PauseInfo() {
			var mgr = dbgManager.Value;
			var o = new JObject { ["debugging"] = mgr.IsDebugging, ["running"] = mgr.IsRunning };
			var thread = mgr.CurrentThread.Current;
			if (thread is not null && mgr.IsRunning == false) {
				o["thread"] = new JObject { ["id"] = thread.Id, ["name"] = thread.UIName };
				try {
					o["location"] = OnDbg(() => {
						var frames = thread.GetFrames(1);
						try {
							if (frames.Length == 0)
								return (JToken)JValue.CreateNull();
							var loc = Location(frames[0]);
							loc["frame"] = FormatFrame(languageService.Value.GetCurrentLanguage(thread.Runtime.RuntimeKindGuid), frames[0]);
							return loc;
						}
						finally {
							foreach (var f in frames)
								f.Close();
						}
					});
				}
				catch (Exception ex) {
					o["location"] = ex.Message;
				}
			}
			return o;
		}

		bool WaitForPause(int timeoutMs) {
			var sw = Stopwatch.StartNew();
			while (sw.ElapsedMilliseconds < timeoutMs) {
				var mgr = dbgManager.Value;
				if (!mgr.IsDebugging || mgr.IsRunning == false)
					return true;
				System.Threading.Thread.Sleep(50);
			}
			return false;
		}

		/// <summary>Runs code that evaluates in a frame of a paused thread</summary>
		T InFrame<T>(JObject a, Func<DbgLanguage, DbgEvaluationInfo, T> func) {
			var thread = Thread(a);
			RequirePaused(thread.Process);
			int index = Int(a, "frame", 0);
			return OnDbg(() => {
				var frames = thread.GetFrames(index + 1);
				try {
					if (index >= frames.Length)
						throw new ArgumentException($"The thread has only {frames.Length} frame(s)");
					var frame = frames[index];
					var language = languageService.Value.GetCurrentLanguage(thread.Runtime.RuntimeKindGuid);
					var ctx = language.CreateContext(frame, funcEvalTimeout: TimeSpan.FromSeconds(10));
					try {
						return func(language, new DbgEvaluationInfo(ctx, frame));
					}
					finally {
						ctx.Close();
					}
				}
				finally {
					foreach (var f in frames)
						f.Close();
				}
			});
		}

		static string FormatValue(DbgLanguage language, DbgEvaluationInfo evalInfo, DbgValue value) {
			var sb = new StringBuilder();
			language.Formatter.FormatValue(evalInfo, new DbgStringBuilderTextWriter(sb), value, DbgValueFormatterOptions.FuncEval | DbgValueFormatterOptions.ToString | DbgValueFormatterOptions.Decimal | DbgValueFormatterOptions.Namespaces | DbgValueFormatterOptions.IntrinsicTypeKeywords, null);
			return sb.ToString();
		}

		static string FormatType(DbgLanguage language, DbgEvaluationInfo evalInfo, DbgValue value) {
			var sb = new StringBuilder();
			language.Formatter.FormatType(evalInfo, new DbgStringBuilderTextWriter(sb), value, DbgValueFormatterTypeOptions.IntrinsicTypeKeywords | DbgValueFormatterTypeOptions.Namespaces, null);
			return sb.ToString();
		}

		IEnumerable<IDsDocument> Documents(string? assembly) {
			foreach (var d in documentService.Value.GetDocuments()) {
				if (d.ModuleDef is null)
					continue;
				if (assembly is null || Matches(d, assembly))
					yield return d;
			}
		}

		static bool Matches(IDsDocument d, string name) =>
			StringComparer.OrdinalIgnoreCase.Equals(d.AssemblyDef?.Name.String, name) || StringComparer.OrdinalIgnoreCase.Equals(d.ModuleDef?.Name.String, name) ||
			StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(d.Filename), name) || StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileNameWithoutExtension(d.Filename), name);

		TypeDef FindTypeDef(string typeName, string? assembly) {
			var matches = new List<TypeDef>();
			foreach (var d in Documents(assembly)) {
				var t = d.ModuleDef!.Find(typeName, isReflectionName: true) ?? d.ModuleDef.Find(typeName, isReflectionName: false)
					?? d.ModuleDef.GetTypes().FirstOrDefault(a => NameIs(a.ReflectionFullName, typeName) || NameIs(a.FullName, typeName));
				if (t is not null)
					matches.Add(t);
			}
			if (matches.Count == 0)
				throw new ArgumentException($"Type '{typeName}' wasn't found in the Assembly Explorer{(assembly is null ? "" : " assembly " + assembly)}. Open its assembly with open_assembly, or search with find_types.");
			return matches[0];
		}

		IDecompiler Decompiler(string? language) {
			if (language is null)
				return decompilerService.Value.Decompiler;
			return decompilerService.Value.AllDecompilers.FirstOrDefault(d => d.UniqueNameUI.Equals(language, StringComparison.OrdinalIgnoreCase) || d.GenericNameUI.Equals(language, StringComparison.OrdinalIgnoreCase))
				?? throw new ArgumentException("Unknown language. Available: " + string.Join(", ", decompilerService.Value.AllDecompilers.Select(d => d.UniqueNameUI)));
		}

		JToken AgentCall(string cmd, JObject args, int timeoutMs = 10000) => agent.Value.Call(cmd, args, timeoutMs) ?? JValue.CreateNull();

		JObject PluginInfo(string plugin) {
			var list = AgentCall("plugins", new JObject { ["includeCore"] = true }) as JArray;
			return list?.OfType<JObject>().FirstOrDefault(p => StringComparer.OrdinalIgnoreCase.Equals(p.Value<string>("name"), plugin)) ?? throw new ArgumentException("No loaded plugin named " + plugin);
		}

		static JObject? FindMethod(JArray methods, string method) {
			var list = methods.OfType<JObject>().ToList();
			return list.FirstOrDefault(m => NameIs(m.Value<string>("signature"), method))
				?? list.FirstOrDefault(m => NameIs(m.Value<string>("name"), method) && m.Value<bool>("nested") == false)
				?? list.FirstOrDefault(m => NameIs(m.Value<string>("name"), method));
		}

		// ---- tools ----

		void Register() {
			// General
			Add("status", "dnSpy and debugger state: debugged processes, whether paused and where, the Ferrite agent's state.", Schema(), a => {
				var mgr = dbgManager.Value;
				var o = new JObject {
					["dnSpy"] = typeof(McpTools).Assembly.GetName().Version?.ToString(),
					["debugging"] = mgr.IsDebugging,
					["running"] = mgr.IsRunning,
					["processes"] = new JArray(mgr.Processes.Select(p => new JObject {
						["id"] = p.Id, ["name"] = p.Name, ["state"] = p.State.ToString(), ["filename"] = p.Filename,
						["ferrite"] = FerriteAgentService.FindModule(p, "Ferrite.Host.dll") is not null,
					})),
					["agent"] = agent.Value.Status,
					["breakpoints"] = breakpoints.Value.VisibleBreakpoints.Count(),
				};
				var pause = PauseInfo();
				if (pause["location"] is JToken loc)
					o["pausedAt"] = loc;
				return o;
			}, readOnly: true);

			// Decompiler
			Add("list_assemblies", "Assemblies and modules open in dnSpy's Assembly Explorer.", Schema(("filter", "string", "Only names containing this text", false)), a => OnUI(() => {
				var filter = OptStr(a, "filter");
				return (JToken)new JArray(documentService.Value.GetDocuments().Where(d => d.ModuleDef is not null && (filter is null || (d.AssemblyDef?.FullName ?? d.ModuleDef.Name.String).IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0))
					.Select(d => new JObject { ["assembly"] = d.AssemblyDef?.FullName, ["module"] = d.ModuleDef!.Name.String, ["filename"] = d.Filename }));
			}), readOnly: true);

			Add("open_assembly", "Opens an assembly or module file in the Assembly Explorer.", Schema(("path", "string", "Full path of the .dll/.exe", true)), a => OnUI(() => {
				var path = Str(a, "path");
				if (!File.Exists(path))
					throw new FileNotFoundException("File not found: " + path);
				var doc = documentService.Value.TryGetOrCreate(DsDocumentInfo.CreateDocument(path)) ?? throw new InvalidOperationException("Couldn't open " + path);
				return (JToken)new JObject { ["assembly"] = doc.AssemblyDef?.FullName, ["module"] = doc.ModuleDef?.Name.String, ["filename"] = doc.Filename };
			}));

			Add("find_types", "Finds types by name in the open assemblies.", Schema(("query", "string", "Part of the type's full name (case-insensitive)", true), ("assembly", "string", "Only this assembly (simple name or file name)", false), ("max", "integer", "Most results (default 100)", false)), a => OnUI(() => {
				var q = Str(a, "query");
				int max = Int(a, "max", 100);
				var results = new JArray();
				foreach (var d in Documents(OptStr(a, "assembly"))) {
					foreach (var t in d.ModuleDef!.GetTypes()) {
						if (t.FullName.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0 && IdentifierEscaper.MakeReadable(t.FullName).IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0)
							continue;
						results.Add(new JObject { ["type"] = t.FullName, ["assembly"] = d.AssemblyDef?.Name.String ?? d.ModuleDef.Name.String, ["token"] = "0x" + t.MDToken.Raw.ToString("X8") });
						if (results.Count >= max)
							return (JToken)results;
					}
				}
				return results;
			}), readOnly: true);

			Add("type_members", "Lists a type's fields, properties, events, methods and nested types, with tokens.", Schema(("type", "string", "Full type name, eg. BasePlayer or Oxide.Plugins.MyPlugin", true), ("assembly", "string", "Assembly to look in", false)), a => OnUI(() => {
				var t = FindTypeDef(Str(a, "type"), OptStr(a, "assembly"));
				return (JToken)new JObject {
					["type"] = t.FullName,
					["baseType"] = t.BaseType?.FullName,
					["fields"] = new JArray(t.Fields.Select(f => f.FieldType.FullName + " " + f.Name + (f.IsStatic ? " (static)" : ""))),
					["properties"] = new JArray(t.Properties.Select(p => p.PropertySig?.RetType.FullName + " " + p.Name)),
					["events"] = new JArray(t.Events.Select(e => e.Name.String)),
					["methods"] = new JArray(t.Methods.Select(m => new JObject { ["signature"] = m.FullName, ["token"] = "0x" + m.MDToken.Raw.ToString("X8") })),
					["nestedTypes"] = new JArray(t.NestedTypes.Select(n => n.FullName)),
				};
			}), readOnly: true);

			Add("decompile", "Decompiles a type, or members of it with the given name, to C# (or another dnSpy language).", Schema(("type", "string", "Full type name", true), ("member", "string", "Method/property/field/event name; all overloads are decompiled", false), ("assembly", "string", "Assembly to look in", false), ("language", "string", "C#, IL, Visual Basic... (default: dnSpy's current language)", false)), a => OnUI(() => {
				var t = FindTypeDef(Str(a, "type"), OptStr(a, "assembly"));
				var decompiler = Decompiler(OptStr(a, "language"));
				var output = new StringBuilderDecompilerOutput();
				var ctx = new DecompilationContext();
				var member = OptStr(a, "member");
				if (member is null)
					decompiler.Decompile(t, output, ctx);
				else {
					bool found = false;
					foreach (var m in t.Methods.Where(m => NameIs(m.Name, member))) { decompiler.Decompile(m, output, ctx); found = true; }
					foreach (var p in t.Properties.Where(p => NameIs(p.Name, member))) { decompiler.Decompile(p, output, ctx); found = true; }
					foreach (var f in t.Fields.Where(f => NameIs(f.Name, member))) { decompiler.Decompile(f, output, ctx); found = true; }
					foreach (var e in t.Events.Where(e => NameIs(e.Name, member))) { decompiler.Decompile(e, output, ctx); found = true; }
					if (!found)
						throw new ArgumentException($"{t.FullName} has no member named {member}");
				}
				return (JToken)output.ToString();
			}), readOnly: true);

			// Debugger: processes
			Add("list_processes", "Running Ferrite servers that can be debugged (CoreCLR builds).", Schema(), a => {
				var array = new JArray();
				foreach (var p in System.Diagnostics.Process.GetProcesses()) {
					using (p) {
						var install = FerriteInstall.TryCreate(p);
						if (install is null)
							continue;
						array.Add(new JObject { ["pid"] = p.Id, ["exe"] = install.ExeFilename, ["kind"] = install.KindName, ["debuggable"] = !install.IsNativeAot, ["debugged"] = dbgManager.Value.Processes.Any(d => d.Id == p.Id) });
					}
				}
				return array;
			}, readOnly: true);

			Add("attach", "Attaches the debugger to a running CoreCLR process (eg. a Ferrite server from list_processes).", Schema(("pid", "integer", "Process id", true)), a => {
				int pid = a.Value<int?>("pid") ?? throw new ArgumentException("'pid' is required");
				var error = OnUI(() => dbgManager.Value.Start(new DotNetAttachToProgramOptions { ProcessId = pid }));
				if (error is not null)
					throw new InvalidOperationException(error);
				var sw = Stopwatch.StartNew();
				while (sw.ElapsedMilliseconds < 15000 && !dbgManager.Value.Processes.Any(p => p.Id == pid))
					System.Threading.Thread.Sleep(100);
				return "Attached to " + pid.ToString() + ". Code is already JIT-optimized when attaching, so some locals may be unavailable; start_ferrite avoids that.";
			});

			Add("start_ferrite", "Starts a Ferrite server (eg. RustDedicated.exe) under the debugger, with JIT optimizations off so all locals are visible.", Schema(
				("executable", "string", "Path of RustDedicated.exe", true), ("arguments", "string", "Command line arguments", false), ("workingDirectory", "string", "Default: the exe's folder", false),
				("noCrashReports", "boolean", "Add --no-crash-reports (default true; needed under a debugger)", false), ("noConsole", "boolean", "Add -noconsole (default true)", false)), a => {
				var exe = Str(a, "executable");
				var install = FerriteInstall.TryCreate(exe) ?? throw new ArgumentException("Not a Ferrite install: " + exe);
				if (install.IsNativeAot)
					throw new ArgumentException("NativeAOT builds can't be debugged");
				var args = OptStr(a, "arguments") ?? "";
				if (Bool(a, "noCrashReports", true) && !args.Contains("--no-crash-reports"))
					args += " --no-crash-reports";
				if (Bool(a, "noConsole", true) && !args.Contains("-noconsole"))
					args += " -noconsole";
				var options = new DotNetStartDebuggingOptions {
					UseHost = false, Filename = install.ExeFilename, CommandLine = args.Trim(), WorkingDirectory = OptStr(a, "workingDirectory") ?? install.RootDirectory,
					ConnectionTimeout = TimeSpan.FromSeconds(60),
				};
				var error = OnUI(() => dbgManager.Value.Start(options));
				if (error is not null)
					throw new InvalidOperationException(error);
				return "Starting " + install.ExeFilename + " " + options.CommandLine;
			});

			Add("detach", "Detaches from all debugged processes (they keep running).", Schema(), a => { dbgManager.Value.DetachAll(); return "Detached"; });
			Add("terminate", "Ends all debugged processes.", Schema(), a => { dbgManager.Value.TerminateAll(); return "Terminated"; });
			Add("break", "Pauses all debugged processes.", Schema(), a => { dbgManager.Value.BreakAll(); WaitForPause(5000); return PauseInfo(); });
			Add("continue", "Resumes all debugged processes.", Schema(), a => { dbgManager.Value.RunAll(); return "Running"; });

			Add("wait_for_pause", "Waits until the debugger pauses (breakpoint, exception, step) and returns where.", Schema(("timeoutMs", "integer", "Default 30000", false)), a => {
				bool paused = WaitForPause(Int(a, "timeoutMs", 30000));
				var info = PauseInfo();
				info["timedOut"] = !paused;
				lock (outputLock)
					info["recentOutput"] = new JArray(output.Skip(Math.Max(0, output.Count - 10)));
				return info;
			}, readOnly: true);

			Add("step", "Steps the current (or given) thread and waits for it to stop.", Schema(("kind", "string", "into, over or out", true), ("threadId", "integer", "Thread id (default: current thread)", false)), a => {
				var thread = Thread(a);
				RequirePaused(thread.Process);
				var kind = Str(a, "kind").ToLowerInvariant() switch {
					"into" => DbgStepKind.StepInto,
					"over" => DbgStepKind.StepOver,
					"out" => DbgStepKind.StepOut,
					_ => throw new ArgumentException("kind must be into, over or out"),
				};
				var stepper = thread.CreateStepper();
				stepper.Step(kind, autoClose: true);
				System.Threading.Thread.Sleep(50);
				WaitForPause(15000);
				return PauseInfo();
			});

			Add("skip_rest_of_method", "Returns from the current void method without running the rest (eg. to skip Environment.FailFast/Exit).", Schema(("threadId", "integer", "Thread id (default: current thread)", false)), a => {
				var thread = Thread(a);
				RequirePaused(thread.Process);
				var engine = (thread.Runtime.InternalRuntime as DbgCorDebugInternalRuntimeImpl)?.Engine ?? throw new InvalidOperationException("Not a .NET (CoreCLR) thread");
				var error = engine.GetSkipRestOfMethodError(thread);
				if (error is not null)
					throw new InvalidOperationException(error);
				engine.SkipRestOfMethod(thread);
				System.Threading.Thread.Sleep(200);
				return PauseInfo();
			});

			Add("threads", "Threads of the debugged process.", Schema(("processId", "integer", "Default: current process", false)), a => {
				var process = Process(a);
				var current = dbgManager.Value.CurrentThread.Current;
				return new JArray(process.Threads.Select(t => new JObject { ["id"] = t.Id, ["managedId"] = t.ManagedId, ["name"] = t.UIName, ["kind"] = t.Kind, ["current"] = t == current }));
			}, readOnly: true);

			Add("set_current_thread", "Makes a thread the current thread (for stack, locals, evaluate, step).", Schema(("threadId", "integer", "Thread id", true)), a => {
				var thread = Thread(a);
				OnUI(() => dbgManager.Value.CurrentThread.Current = thread);
				return "Current thread: " + thread.UIName;
			});

			Add("stack", "Call stack of a thread (the process must be paused).", Schema(("threadId", "integer", "Default: current thread", false), ("max", "integer", "Most frames (default 50)", false)), a => {
				var thread = Thread(a);
				RequirePaused(thread.Process);
				int max = Int(a, "max", 50);
				return OnDbg(() => {
					var frames = thread.GetFrames(max);
					try {
						var language = languageService.Value.GetCurrentLanguage(thread.Runtime.RuntimeKindGuid);
						var array = new JArray();
						for (int i = 0; i < frames.Length; i++) {
							var o = Location(frames[i]);
							o["index"] = i;
							try { o["frame"] = FormatFrame(language, frames[i]); } catch (Exception ex) { o["frame"] = "<" + ex.Message + ">"; }
							array.Add(o);
						}
						return (JToken)array;
					}
					finally {
						foreach (var f in frames)
							f.Close();
					}
				});
			}, readOnly: true);

			Add("locals", "Parameters and locals of a frame with their values (the process must be paused).", Schema(("frame", "integer", "Frame index from 'stack' (default 0)", false), ("threadId", "integer", "Default: current thread", false)), a => InFrame(a, (language, evalInfo) => {
				var nodes = language.LocalsProvider.GetNodes(evalInfo, DbgValueNodeEvaluationOptions.None, DbgLocalsValueNodeEvaluationOptions.None);
				var array = new JArray();
				try {
					foreach (var n in nodes) {
						var node = n.ValueNode;
						var o = new JObject { ["name"] = node.Expression, ["kind"] = n.Kind.ToString() };
						if (node.Value is DbgValue v) {
							o["value"] = FormatValue(language, evalInfo, v);
							o["type"] = FormatType(language, evalInfo, v);
						}
						else
							o["error"] = node.ErrorMessage;
						array.Add(o);
					}
				}
				finally {
					foreach (var n in nodes)
						dbgManager.Value.Close(n.ValueNode);
				}
				return (JToken)array;
			}), readOnly: true);

			Add("evaluate", "Evaluates a C# expression in a frame (can call methods and read fields/properties). The process must be paused.", Schema(("expression", "string", "C# expression, eg. player.displayName or this.config.Enabled", true), ("frame", "integer", "Frame index (default 0)", false), ("threadId", "integer", "Default: current thread", false)), a => InFrame(a, (language, evalInfo) => {
				var res = language.ExpressionEvaluator.Evaluate(evalInfo, Str(a, "expression"), DbgEvaluationOptions.Expression, null);
				if (res.Error is not null)
					throw new InvalidOperationException(res.Error);
				var v = res.Value!;
				try {
					return (JToken)new JObject { ["value"] = FormatValue(language, evalInfo, v), ["type"] = FormatType(language, evalInfo, v), ["exception"] = res.IsThrownException };
				}
				finally {
					v.Close();
				}
			}));

			Add("assign", "Assigns a value to a variable, field or property in a frame (eg. expression=health, value=100). The process must be paused.", Schema(("expression", "string", "What to assign to", true), ("value", "string", "C# expression for the new value", true), ("frame", "integer", "Frame index (default 0)", false), ("threadId", "integer", "Default: current thread", false)), a => InFrame(a, (language, evalInfo) => {
				var res = language.ExpressionEvaluator.Assign(evalInfo, Str(a, "expression"), Str(a, "value"), DbgEvaluationOptions.None);
				if (res.Error is not null)
					throw new InvalidOperationException(res.Error);
				return (JToken)"Assigned";
			}));

			Add("modules", "Modules loaded in the debugged process (in-memory ones too, eg. Oxide plugins).", Schema(("filter", "string", "Only names containing this text", false), ("processId", "integer", "Default: current process", false)), a => {
				var process = Process(a);
				var filter = OptStr(a, "filter");
				var array = new JArray();
				foreach (var r in process.Runtimes) {
					foreach (var m in r.Modules) {
						if (filter is not null && m.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
							continue;
						array.Add(new JObject { ["name"] = m.Name, ["filename"] = m.Filename, ["inMemory"] = m.IsInMemory, ["dynamic"] = m.IsDynamic, ["address"] = "0x" + m.Address.ToString("X"), ["mvid"] = FerriteAgentService.GetReflectionModule(m)?.ModuleVersionId.ToString() });
					}
				}
				return array;
			}, readOnly: true);

			Add("debug_output", "Recent debugger messages: program output, exceptions, breakpoint hits, process events.", Schema(("max", "integer", "Most lines (default 100)", false)), a => {
				int max = Int(a, "max", 100);
				lock (outputLock)
					return new JArray(output.Skip(Math.Max(0, output.Count - max)));
			}, readOnly: true);

			// Breakpoints
			Add("add_breakpoint", "Adds a breakpoint in a method of a module loaded in the debugged process.", Schema(
				("module", "string", "Module name, eg. Assembly-CSharp.dll", true), ("type", "string", "Full type name", true), ("method", "string", "Method name (.ctor for constructors)", true),
				("overload", "integer", "Which overload, if there are several (index from the error message)", false), ("ilOffset", "integer", "IL offset (default 0, the start)", false), ("condition", "string", "Break only when this C# expression is true", false)), a => {
				var process = Process(a);
				var module = FerriteAgentService.FindModule(process, Str(a, "module")) ?? throw new ArgumentException("Module not loaded: " + Str(a, "module") + ". See 'modules'.");
				var rm = FerriteAgentService.GetReflectionModule(module) ?? throw new InvalidOperationException("No metadata for " + module.Name);
				var type = rm.GetType(Str(a, "type")) ?? rm.GetTypes().FirstOrDefault(t => NameIs(t.FullName, Str(a, "type"))) ?? throw new ArgumentException("Type not found: " + Str(a, "type"));
				var name = Str(a, "method");
				var methods = type.GetMethods(DmdBindingFlags.Instance | DmdBindingFlags.Static | DmdBindingFlags.Public | DmdBindingFlags.NonPublic | DmdBindingFlags.DeclaredOnly).Cast<DmdMethodBase>()
					.Concat(type.GetConstructors(DmdBindingFlags.Instance | DmdBindingFlags.Static | DmdBindingFlags.Public | DmdBindingFlags.NonPublic | DmdBindingFlags.DeclaredOnly)).Where(m => NameIs(m.Name, name)).ToList();
				if (methods.Count == 0)
					throw new ArgumentException($"{type.FullName} has no method {name}");
				int overload = Int(a, "overload", -1);
				if (methods.Count > 1 && overload < 0)
					throw new ArgumentException("Several overloads, pass 'overload': " + string.Join("; ", methods.Select((m, i) => i.ToString() + ": " + m.ToString())));
				var method = methods[Math.Max(0, overload)];
				var moduleId = DbgEngineImpl.TryGetModuleId(module) ?? throw new InvalidOperationException("No module id");
				var settings = new DbgCodeBreakpointSettings { IsEnabled = true };
				if (OptStr(a, "condition") is string cond)
					settings.Condition = new DbgCodeBreakpointCondition(DbgCodeBreakpointConditionKind.IsTrue, cond);
				var bp = breakpoints.Value.Add(new DbgCodeBreakpointInfo(locationFactory.Value.Create(moduleId, (uint)method.MetadataToken, (uint)Int(a, "ilOffset", 0)), settings));
				return new JObject { ["id"] = bp?.Id, ["method"] = method.ToString() ?? "" };
			});

			Add("list_breakpoints", "Breakpoints (not hidden ones).", Schema(), a => new JArray(breakpoints.Value.VisibleBreakpoints.Select(bp => {
				var o = new JObject { ["id"] = bp.Id, ["enabled"] = bp.IsEnabled, ["condition"] = bp.Settings.Condition?.Condition, ["bound"] = bp.BoundBreakpoints.Length, ["message"] = bp.BoundBreakpointsMessage.Message };
				if (bp.Location is DbgDotNetCodeLocation loc) {
					o["module"] = loc.Module.ModuleName;
					o["token"] = "0x" + loc.Token.ToString("X8");
					o["ilOffset"] = loc.Offset;
				}
				return o;
			})), readOnly: true);

			Add("remove_breakpoint", "Removes a breakpoint, or all of them with id=-1.", Schema(("id", "integer", "Breakpoint id from list_breakpoints, -1 for all", true)), a => {
				int id = a.Value<int?>("id") ?? throw new ArgumentException("'id' is required");
				var list = breakpoints.Value.VisibleBreakpoints.Where(b => id == -1 || b.Id == id).ToArray();
				if (list.Length == 0)
					throw new ArgumentException("No breakpoint " + id.ToString());
				breakpoints.Value.Remove(list);
				return $"Removed {list.Length} breakpoint(s)";
			});

			Add("enable_breakpoint", "Enables or disables a breakpoint.", Schema(("id", "integer", "Breakpoint id", true), ("enabled", "boolean", "true to enable", true)), a => {
				int id = a.Value<int?>("id") ?? throw new ArgumentException("'id' is required");
				var bp = breakpoints.Value.VisibleBreakpoints.FirstOrDefault(b => b.Id == id) ?? throw new ArgumentException("No breakpoint " + id.ToString());
				bp.IsEnabled = Bool(a, "enabled", true);
				return bp.IsEnabled ? "Enabled" : "Disabled";
			});

			// Oxide plugins (agent)
			Add("plugins_list", "Oxide plugins and Harmony mods (kind=harmony, path harmony:<name>) loaded in the debugged Ferrite server (newest versions), with their source files and in-memory module names. Loads dnSpy's agent the first time.", Schema(("includeCore", "boolean", "Include Oxide's core plugins", false)), a =>
				AgentCall("plugins", new JObject { ["includeCore"] = Bool(a, "includeCore", false) }), readOnly: true);

			Add("plugin_values", "Members, items or entries of a value, read live without pausing the server. Paths: plugin:<name>, harmony:<name> (a Harmony mod: t:<type> segments for each class's statics, m:Hooks), type:<full type name>, players, entities; then /m:<member>, /i:<index>, /k:<key>, /w:<member.path>=<value> (first item that matches, eg. w:userID=7656119...), /s: (statics).", Schema(
				("path", "string", "Path of the value, eg. plugin:TugMe or plugin:TugMe/m:config", true), ("props", "boolean", "Also read properties (default true)", false), ("max", "integer", "Most items for collections (default 200)", false)), a =>
				AgentCall("children", new JObject { ["path"] = Str(a, "path"), ["props"] = Bool(a, "props", true), ["max"] = Int(a, "max", 200) }), readOnly: true);

			Add("plugin_get", "Reads one value by path (see plugin_values).", Schema(("path", "string", "Path", true)), a => AgentCall("get", new JObject { ["path"] = Str(a, "path") }), readOnly: true);
			Add("plugin_set", "Writes a value by path: numbers, bools, strings, enums, vectors like (1, 2, 3).", Schema(("path", "string", "Path of a field, property, item or entry", true), ("value", "string", "New value as text", true)), a =>
				AgentCall("set", new JObject { ["path"] = Str(a, "path"), ["value"] = Str(a, "value") }));
			Add("plugin_lock", "Locks a value: it's written back every frame if the game changes it.", Schema(("path", "string", "Path", true), ("value", "string", "Value to keep (default: the current one)", false)), a => {
				var args = new JObject { ["path"] = Str(a, "path") };
				if (OptStr(a, "value") is string v)
					args["value"] = v;
				return AgentCall("lock", args);
			});
			Add("plugin_unlock", "Removes a lock.", Schema(("path", "string", "Path", true)), a => AgentCall("unlock", new JObject { ["path"] = Str(a, "path") }));
			Add("plugin_locks", "Lists locked values.", Schema(), a => AgentCall("locks", new JObject()), readOnly: true);
			Add("plugin_search", "Searches names and values in the plugins (or under a path), breadth first.", Schema(("text", "string", "Text to find (case-insensitive)", true), ("root", "string", "Search under this path only", false), ("depth", "integer", "How deep (default 4)", false), ("max", "integer", "Most results (default 200)", false)), a => {
				var args = new JObject { ["text"] = Str(a, "text"), ["depth"] = Int(a, "depth", 4), ["max"] = Int(a, "max", 200) };
				if (OptStr(a, "root") is string root)
					args["root"] = root;
				return AgentCall("search", args, 60000);
			}, readOnly: true);
			Add("plugin_methods", "Methods of a plugin (and its nested types) with tokens, for breakpoints and source edits.", Schema(("plugin", "string", "Plugin name", true)), a => AgentCall("methods", new JObject { ["plugin"] = Str(a, "plugin") }), readOnly: true);

			Add("plugin_breakpoint", "Sets or removes a breakpoint at the start of a plugin method. It follows the plugin when Oxide reloads it (while dnSpy's Plugins window is open, or on the next plugin_breakpoint call).", Schema(
				("plugin", "string", "Plugin name", true), ("method", "string", "Method name or exact signature from plugin_methods", true), ("enable", "boolean", "false to remove (default true)", false)), a => {
				var plugin = Str(a, "plugin");
				if (!Bool(a, "enable", true)) {
					int removed = agent.Value.RemovePluginBreakpoints(plugin, Str(a, "method"));
					if (removed == 0)
						throw new ArgumentException("No plugin breakpoint on " + plugin + " " + Str(a, "method"));
					return $"Removed {removed} breakpoint(s)";
				}
				var info = AgentCall("methods", new JObject { ["plugin"] = plugin }) as JObject ?? throw new InvalidOperationException("No methods");
				var m = FindMethod(info["methods"] as JArray ?? new JArray(), Str(a, "method")) ?? throw new ArgumentException("Method not found: " + Str(a, "method"));
				var mvid = Guid.Parse(info.Value<string>("mvid")!);
				agent.Value.UpdatePluginBreakpoints(plugin, mvid, info["methods"] as JArray ?? new JArray());
				var key = new FerriteAgentService.PluginMethodKey(info.Value<string>("name") ?? plugin, m.Value<string>("declaringType")!, m.Value<string>("signature")!);
				var error = agent.Value.SetPluginBreakpoint(key, mvid, m.Value<int>("token"), Bool(a, "enable", true));
				if (error is not null)
					throw new InvalidOperationException(error);
				return (Bool(a, "enable", true) ? "Breakpoint set on " : "Breakpoint removed from ") + key.ToString();
			});

			Add("plugin_source_get", "Reads a plugin's C# source file, or one method of it. Plugins without a .cs file (eg. core plugins from Oxide extension DLLs) return code decompiled from the loaded module (read-only, \"decompiled\": true).", Schema(("plugin", "string", "Plugin name", true), ("method", "string", "Method name or signature (default: the whole file)", false), ("language", "string", "For decompiled code: C#, IL, Visual Basic... (default: dnSpy's current language)", false)), a => {
				var plugin = Str(a, "plugin");
				var pinfo = PluginInfo(plugin);
				var file = pinfo.Value<string>("filename");
				if (string.IsNullOrEmpty(file) || !file!.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || !System.IO.File.Exists(file)) {
					JObject? mi = null;
					if (OptStr(a, "method") is string dm) {
						var minfo = AgentCall("methods", new JObject { ["plugin"] = plugin }) as JObject;
						mi = FindMethod(minfo?["methods"] as JArray ?? new JArray(), dm) ?? throw new ArgumentException("Method not found: " + dm);
						mi["mvid"] = minfo?.Value<string>("mvid");
					}
					return OnUI(() => {
						var member = mi is not null ? pluginDecompiler.Value.Find(mi.Value<string>("mvid") ?? pinfo.Value<string>("mvid"), mi.Value<int>("token"), null)
							: pluginDecompiler.Value.Find(pinfo.Value<string>("mvid"), 0, pinfo.Value<string>("type"));
						var code = mi is null && pinfo.Value<string>("kind") == "harmony" ? pluginDecompiler.Value.DecompileAllTypes(member.Module!, OptStr(a, "language")) : pluginDecompiler.Value.Decompile(member, OptStr(a, "language"));
						return (JToken)new JObject { ["decompiled"] = true, ["module"] = member.Module?.Name.String, ["method"] = mi?.Value<string>("signature"), ["source"] = code };
					});
				}
				var text = PluginSource.ReadAllText(file, out _);
				if (OptStr(a, "method") is not string method)
					return new JObject { ["file"] = file, ["source"] = text };
				var info = AgentCall("methods", new JObject { ["plugin"] = plugin }) as JObject;
				var m = FindMethod(info?["methods"] as JArray ?? new JArray(), method) ?? throw new ArgumentException("Method not found: " + method);
				var span = PluginSource.FindMethod(text, m.Value<string>("declaringType")!, m.Value<string>("name")!, m.Value<string>("signature")!) ?? throw new ArgumentException("The method wasn't found in the source file");
				return new JObject { ["file"] = file, ["method"] = m.Value<string>("signature"), ["source"] = text.Substring(span.Start, span.Length).Trim('\r', '\n') };
			}, readOnly: true);

			Add("plugin_source_set", "Replaces a plugin method's source (or the whole file) and waits for Oxide to recompile and reload the plugin. This is how running plugin code is changed.", Schema(
				("plugin", "string", "Plugin name", true), ("method", "string", "Method name or signature to replace (omit to replace the whole file)", false), ("code", "string", "New source of the method (whole declaration) or file", true),
				("waitForReload", "boolean", "Wait for the reload (default true)", false)), a => {
				var plugin = Str(a, "plugin");
				var pinfo = PluginInfo(plugin);
				var file = pinfo.Value<string>("filename");
				if (string.IsNullOrEmpty(file) || !file!.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || !File.Exists(file))
					throw new InvalidOperationException("The plugin has no .cs file (eg. a core plugin from an Oxide extension DLL), so its code can't be changed and recompiled here. plugin_source_get returns its decompiled code.");
				var startMvid = pinfo.Value<string>("mvid");
				var text = PluginSource.ReadAllText(file, out var encoding);
				var code = Str(a, "code");
				string newText;
				if (OptStr(a, "method") is string method) {
					var info = AgentCall("methods", new JObject { ["plugin"] = plugin }) as JObject;
					var m = FindMethod(info?["methods"] as JArray ?? new JArray(), method) ?? throw new ArgumentException("Method not found: " + method);
					var span = PluginSource.FindMethod(text, m.Value<string>("declaringType")!, m.Value<string>("name")!, m.Value<string>("signature")!) ?? throw new ArgumentException("The method wasn't found in the source file");
					var original = text.Substring(span.Start, span.Length);
					int lead = original.Length - original.TrimStart('\r', '\n').Length;
					int trail = original.Length - original.TrimEnd('\r', '\n').Length;
					newText = text.Substring(0, span.Start) + original.Substring(0, lead) + code.Trim('\r', '\n') + original.Substring(original.Length - trail) + text.Substring(span.End);
				}
				else
					newText = code;
				var errors = PluginSource.GetSyntaxErrors(newText);
				if (errors.Length > 0)
					throw new ArgumentException("Not saved, the source has syntax errors:\n" + string.Join("\n", errors.Take(20)));
				PluginSource.WriteAllText(file, newText, encoding);
				if (!Bool(a, "waitForReload", true))
					return "Saved " + file;
				for (int i = 0; i < 40; i++) {
					System.Threading.Thread.Sleep(500);
					if (i == 16)
						AgentCall("reload", new JObject { ["plugin"] = plugin }, 15000);
					try {
						var mvid = PluginInfo(plugin).Value<string>("mvid");
						if (mvid is not null && mvid != startMvid)
							return "Saved and reloaded: the plugin runs the new code (module " + PluginInfo(plugin).Value<string>("module") + ").";
					}
					catch (ArgumentException) {
						// Unloaded while it recompiles
					}
				}
				return "Saved, but the plugin wasn't reloaded with new code within 20 s. It probably failed to compile: check debug_output or the server log.";
			});

			Add("plugin_reload", "Asks Oxide to reload a plugin.", Schema(("plugin", "string", "Plugin name", true)), a => AgentCall("reload", new JObject { ["plugin"] = Str(a, "plugin") }, 15000));
		}
	}
}
