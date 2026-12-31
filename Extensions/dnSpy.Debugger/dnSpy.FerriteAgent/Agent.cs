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
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace dnSpy.FerriteAgent {
	sealed class Agent {
		readonly object locksLock = new object();
		readonly Dictionary<string, LockInfo> locks = new Dictionary<string, LockInfo>(StringComparer.Ordinal);
		bool lockApplierPosted;

		sealed class LockInfo {
			public string Value = "";
			public string? LastError;
		}

		public JsonNode? Execute(string cmd, JsonObject args) {
			switch (cmd) {
			case "ping":
				return new JsonObject {
					["protocol"] = AgentEntry.ProtocolVersion,
					["pid"] = Environment.ProcessId,
					["oxide"] = Oxide.IsPresent,
					["ferrite"] = GameThread.Available,
					["agent"] = typeof(Agent).Assembly.GetName().Version?.ToString(),
				};
			case "batch": {
				var requests = args["requests"] as JsonArray ?? throw new AgentException("batch needs 'requests'");
				return OnGameThread(() => {
					var results = new JsonArray();
					foreach (var r in requests) {
						var o = r as JsonObject;
						try {
							var c = (string?)o?["cmd"] ?? throw new AgentException("Missing 'cmd'");
							if (c == "batch")
								throw new AgentException("Nested batch");
							results.Add(new JsonObject { ["ok"] = true, ["result"] = ExecuteCore(c, o!["args"] as JsonObject ?? new JsonObject()) });
						}
						catch (Exception ex) {
							results.Add(new JsonObject { ["ok"] = false, ["error"] = ex is AgentException ? ex.Message : ex.GetType().Name + ": " + ex.Message });
						}
					}
					return (JsonNode)results;
				});
			}
			default:
				return OnGameThread(() => ExecuteCore(cmd, args));
			}
		}

		static T OnGameThread<T>(Func<T> func) => GameThread.Available ? GameThread.Invoke(func) : func();

		JsonNode? ExecuteCore(string cmd, JsonObject args) {
			switch (cmd) {
			case "plugins": return Plugins((bool?)args["includeCore"] ?? false);
			case "children": return Children(Path(args), (bool?)args["props"] ?? true, (int?)args["max"] ?? ObjectModel.MaxItems);
			case "get": return Get(Path(args));
			case "set": return SetValue(Path(args), Str(args, "value"));
			case "lock": return Lock(Path(args), (string?)args["value"]);
			case "unlock": return Unlock(Path(args));
			case "locks": return Locks();
			case "methods": return Methods(Str(args, "plugin"));
			case "search": return Search(Str(args, "text"), (string?)args["root"], (int?)args["depth"] ?? 4, (int?)args["max"] ?? 200, (bool?)args["props"] ?? false);
			case "reload": {
				var name = Str(args, "plugin");
				if (Oxide.GetPlugin(name) is null && Harmony.GetMod(name) is not null)
					return Harmony.Reload(name);
				return Oxide.ReloadPlugin(name);
			}
			default: throw new AgentException("Unknown command: " + cmd);
			}
		}

		static string Path(JsonObject args) => Str(args, "path");
		static string Str(JsonObject args, string name) => (string?)args[name] ?? throw new AgentException($"Missing '{name}'");

		static JsonObject PluginInfo(object p) {
			var type = p.GetType();
			var asm = type.Assembly;
			return new JsonObject {
				["name"] = Oxide.GetText(p, "Name"),
				["title"] = Oxide.GetText(p, "Title"),
				["version"] = Oxide.GetText(p, "Version"),
				["author"] = Oxide.GetText(p, "Author"),
				["description"] = Oxide.GetText(p, "Description"),
				["filename"] = Oxide.GetText(p, "Filename"),
				["isLoaded"] = Oxide.Get<bool>(p, "IsLoaded"),
				["isCore"] = Oxide.Get<bool>(p, "IsCorePlugin"),
				["hookTime"] = Oxide.Get<double>(p, "TotalHookTime"),
				["type"] = type.FullName,
				["assembly"] = asm.GetName().Name,
				["module"] = asm.ManifestModule.ScopeName,
				["mvid"] = asm.ManifestModule.ModuleVersionId.ToString(),
				["path"] = "plugin:" + ObjectModel.Escape(Oxide.GetText(p, "Name") ?? ""),
			};
		}

		JsonArray Plugins(bool includeCore) {
			var array = new JsonArray();
			foreach (var p in Oxide.GetPlugins()) {
				if (!includeCore && Oxide.Get<bool>(p, "IsCorePlugin"))
					continue;
				// dnSpy's temporary loader plugin
				if (p.GetType().Name == "DnSpyAgentLoader")
					continue;
				array.Add(PluginInfo(p));
			}
			// Harmony mods (always listed, they're never "core")
			foreach (var m in Harmony.GetMods())
				array.Add(Harmony.Info(m));
			return array;
		}

		JsonObject Get(string path) {
			var value = ObjectModel.Resolve(path);
			return new JsonObject {
				["path"] = path,
				["value"] = ObjectModel.Display(value),
				["text"] = ObjectModel.Text(value),
				["type"] = value is null ? null : Reflect.TypeName(value is StaticsOf so ? so.Type : value.GetType()),
				["hasChildren"] = ObjectModel.HasChildren(value),
			};
		}

		JsonObject Children(string path, bool props, int max) {
			var value = ObjectModel.Resolve(path);
			var children = new JsonArray();
			string[] lockedPaths;
			lock (locksLock)
				lockedPaths = locks.Keys.ToArray();
			foreach (var c in ObjectModel.GetChildren(value, props, max)) {
				var childPath = c.Segment.Length == 0 ? null : path + "/" + c.Segment;
				var actualType = c.Value is null ? c.DeclaredType : (c.Value is StaticsOf so ? so.Type : c.Value.GetType());
				children.Add(new JsonObject {
					["segment"] = c.Segment,
					["path"] = childPath,
					["name"] = c.Name,
					["kind"] = c.Kind,
					["type"] = Reflect.TypeName(actualType),
					["value"] = c.Error is not null ? "<" + c.Error + ">" : ObjectModel.Display(c.Value),
					["text"] = c.Error is not null ? null : ObjectModel.Text(c.Value),
					["error"] = c.Error is not null,
					["hasChildren"] = c.Error is null && ObjectModel.HasChildren(c.Value),
					["editable"] = c.CanWrite && c.Error is null && ObjectModel.IsEditable(c.DeclaredType ?? actualType),
					["locked"] = childPath is not null && Array.IndexOf(lockedPaths, childPath) >= 0,
				});
			}
			return new JsonObject {
				["path"] = path,
				["value"] = ObjectModel.Display(value),
				["type"] = value is null ? null : Reflect.TypeName(value is StaticsOf s2 ? s2.Type : value.GetType()),
				["children"] = children,
			};
		}

		JsonObject SetValue(string path, string text) {
			ObjectModel.Set(path, text);
			lock (locksLock) {
				if (locks.TryGetValue(path, out var info))
					info.Value = text;
			}
			return Get(path);
		}

		JsonObject Lock(string path, string? text) {
			text ??= ObjectModel.Text(ObjectModel.Resolve(path));
			ObjectModel.Set(path, text);
			lock (locksLock) {
				locks[path] = new LockInfo { Value = text };
				if (!lockApplierPosted) {
					lockApplierPosted = true;
					GameThread.Post(ApplyLocks);
				}
			}
			return new JsonObject { ["path"] = path, ["value"] = text, ["locked"] = true };
		}

		JsonObject Unlock(string path) {
			bool removed;
			lock (locksLock)
				removed = locks.Remove(path);
			return new JsonObject { ["path"] = path, ["locked"] = false, ["removed"] = removed };
		}

		JsonArray Locks() {
			var array = new JsonArray();
			lock (locksLock) {
				foreach (var kv in locks)
					array.Add(new JsonObject { ["path"] = kv.Key, ["value"] = kv.Value.Value, ["error"] = kv.Value.LastError });
			}
			return array;
		}

		// Runs once per frame on the main thread while there are locks
		void ApplyLocks() {
			KeyValuePair<string, LockInfo>[] items;
			lock (locksLock) {
				if (locks.Count == 0) {
					lockApplierPosted = false;
					return;
				}
				items = locks.ToArray();
			}
			foreach (var kv in items) {
				try {
					var current = ObjectModel.Text(ObjectModel.Resolve(kv.Key));
					if (current != kv.Value.Value)
						ObjectModel.Set(kv.Key, kv.Value.Value);
					kv.Value.LastError = null;
				}
				catch (Exception ex) {
					// Eg. the player left or the plugin is reloading: keep the lock, it applies again when the path resolves
					kv.Value.LastError = ex.Message;
				}
			}
			GameThread.Post(ApplyLocks);
		}

		JsonObject Methods(string pluginName) {
			var plugin = Oxide.GetPlugin(pluginName);
			var harmonyMod = plugin is null ? Harmony.GetMod(pluginName) : null;
			if (plugin is null && harmonyMod is null)
				throw new AgentException("No loaded plugin or Harmony mod named " + pluginName);
			var array = new JsonArray();
			void Add(Type t, bool nested) {
				foreach (var m in t.GetMethods(Reflect.Instance | BindingFlags.Static).Cast<MethodBase>().Concat(t.GetConstructors(Reflect.Instance | BindingFlags.Static))) {
					if (m.DeclaringType != t || m.GetMethodBody() is null)
						continue;
					var generated = m.IsDefined(typeof(CompilerGeneratedAttribute), false) || m.Name.Contains('<') || t.IsDefined(typeof(CompilerGeneratedAttribute), false);
					array.Add(new JsonObject {
						["name"] = m.Name,
						["declaringType"] = t.FullName,
						["signature"] = Signature(m),
						["token"] = m.MetadataToken,
						["isStatic"] = m.IsStatic,
						["isPublic"] = m.IsPublic,
						["nested"] = nested,
						["generated"] = generated,
					});
				}
				foreach (var n in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
					Add(n, true);
			}
			JsonObject info;
			if (plugin is not null) {
				Add(plugin.GetType(), false);
				info = PluginInfo(plugin);
			}
			else {
				// All the mod's classes (Harmony patch classes, hooks...), nested ones through Add
				foreach (var t in Harmony.TypesOf(harmonyMod!).Where(t => !t.IsNested))
					Add(t, false);
				info = Harmony.Info(harmonyMod!);
			}
			info["methods"] = array;
			return info;
		}

		static string Signature(MethodBase m) {
			var ret = m is MethodInfo mi ? Reflect.TypeName(mi.ReturnType) + " " : "";
			var ps = string.Join(", ", m.GetParameters().Select(p => Reflect.TypeName(p.ParameterType) + " " + p.Name));
			return ret + m.Name + "(" + ps + ")";
		}

		JsonObject Search(string text, string? root, int depth, int max, bool props) {
			var results = new JsonArray();
			var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
			int nodes = 0;
			const int MaxNodes = 50000;
			var roots = new List<string>();
			if (root is not null)
				roots.Add(root);
			else {
				foreach (var p in Oxide.GetPlugins()) {
					if (!Oxide.Get<bool>(p, "IsCorePlugin"))
						roots.Add("plugin:" + ObjectModel.Escape(Oxide.GetText(p, "Name") ?? ""));
				}
				foreach (var m in Harmony.GetMods())
					roots.Add("harmony:" + ObjectModel.Escape(Oxide.GetText(m, "Name") ?? ""));
			}
			var queue = new Queue<(string path, object? value, int level)>();
			foreach (var r in roots) {
				try {
					queue.Enqueue((r, ObjectModel.Resolve(r), 0));
				}
				catch {
				}
			}
			while (queue.Count > 0 && results.Count < max && nodes < MaxNodes) {
				var (path, value, level) = queue.Dequeue();
				if (value is null || (!value.GetType().IsValueType && !visited.Add(value)))
					continue;
				List<Child> children;
				try {
					children = ObjectModel.GetChildren(value, props, 500);
				}
				catch {
					continue;
				}
				foreach (var c in children) {
					nodes++;
					if (c.Segment.Length == 0 || c.Kind == "static")
						continue;
					var childPath = path + "/" + c.Segment;
					var display = c.Error is null ? ObjectModel.Display(c.Value) : "";
					if (c.Name.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0 || display.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0) {
						results.Add(new JsonObject {
							["path"] = childPath,
							["name"] = c.Name,
							["value"] = display,
							["type"] = Reflect.TypeName(c.Value?.GetType() ?? c.DeclaredType),
						});
						if (results.Count >= max)
							break;
					}
					if (level + 1 < depth && c.Error is null && ObjectModel.HasChildren(c.Value))
						queue.Enqueue((childPath, c.Value, level + 1));
				}
			}
			return new JsonObject { ["results"] = results, ["visited"] = nodes, ["truncated"] = results.Count >= max || nodes >= MaxNodes };
		}
	}
}
