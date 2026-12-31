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
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace dnSpy.FerriteAgent {
	/// <summary>
	/// Rust's Harmony mods (DLLs in the server's HarmonyMods folder), through reflection on Rust.Harmony's
	/// HarmonyLoader: its static loadedMods list holds a HarmonyMod (Name, HarmonyId, Assembly, AllTypes,
	/// Hooks) per loaded mod. A reloaded mod is a new assembly, the old one stays loaded.
	/// </summary>
	static class Harmony {
		const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

		static Type? LoaderType => Reflect.FindType("HarmonyLoader");

		public static IEnumerable<object> GetMods() {
			if (LoaderType?.GetField("loadedMods", AnyStatic)?.GetValue(null) is not IEnumerable list)
				return Array.Empty<object>();
			var mods = new List<object>();
			foreach (var m in list) {
				if (m is not null)
					mods.Add(m);
			}
			return mods;
		}

		public static object? GetMod(string name) =>
			GetMods().FirstOrDefault(m => string.Equals(Oxide.GetText(m, "Name"), name, StringComparison.OrdinalIgnoreCase));

		public static Assembly? AssemblyOf(object mod) => Oxide.Get<Assembly>(mod, "Assembly");

		/// <summary>The mod's types, without compiler-generated ones</summary>
		public static Type[] TypesOf(object mod) {
			var types = Oxide.Get<Type[]>(mod, "AllTypes");
			if (types is null) {
				try {
					types = AssemblyOf(mod)?.GetTypes();
				}
				catch (ReflectionTypeLoadException ex) {
					types = ex.Types.Where(a => a is not null).ToArray()!;
				}
			}
			return (types ?? Array.Empty<Type>()).Where(t => t.Name != "<Module>" && !t.IsDefined(typeof(CompilerGeneratedAttribute), false) && !t.Name.Contains('<')).ToArray();
		}

		// The type shown for "the mod" (whole-mod decompile): the first Harmony patch class, else the first class
		static Type? MainType(object mod) {
			var types = TypesOf(mod).Where(t => !t.IsNested).ToArray();
			return types.FirstOrDefault(t => t.GetCustomAttributes(false).Any(a => a.GetType().Name == "HarmonyPatch")) ?? types.FirstOrDefault();
		}

		public static string FileOf(string name) {
			var dir = LoaderType?.GetField("modPath", AnyStatic)?.GetValue(null) as string;
			return dir is null ? name + ".dll" : System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, name + ".dll"));
		}

		public static JsonObject Info(object mod) {
			var name = Oxide.GetText(mod, "Name") ?? "";
			var asm = AssemblyOf(mod);
			var hooks = Oxide.Get<ICollection>(mod, "Hooks");
			return new JsonObject {
				["name"] = name,
				["title"] = name,
				["kind"] = "harmony",
				["version"] = asm?.GetName().Version?.ToString(),
				["author"] = null,
				["description"] = "Harmony mod, id " + Oxide.GetText(mod, "HarmonyId") + (hooks is null ? "" : ", " + hooks.Count + " IHarmonyModHooks"),
				["harmonyId"] = Oxide.GetText(mod, "HarmonyId"),
				["filename"] = FileOf(name),
				["isLoaded"] = true,
				["isCore"] = false,
				["type"] = MainType(mod)?.FullName,
				["assembly"] = asm?.GetName().Name,
				["module"] = asm?.ManifestModule.ScopeName,
				// Rust loads every (re)load of a mod under a new assembly name (name_<guid>) but the MVID stays the
				// same, so dnSpy identifies the module by a key made from both (see ModuleKey)
				["mvid"] = asm is null ? null : ModuleKey(asm.ManifestModule.ModuleVersionId, asm.GetName().Name).ToString(),
				["moduleMvid"] = asm?.ManifestModule.ModuleVersionId.ToString(),
				["path"] = "harmony:" + ObjectModel.Escape(name),
			};
		}

		/// <summary>
		/// Identifies a loaded copy of a module: MD5 of its MVID and assembly name. dnSpy's FerriteAgentService.ModuleKey
		/// must compute the same value.
		/// </summary>
		public static Guid ModuleKey(Guid mvid, string? assemblyName) {
			var bytes = System.Text.Encoding.UTF8.GetBytes("dnSpy.FerriteAgent|" + mvid.ToString() + "|" + assemblyName);
			return new Guid(System.Security.Cryptography.MD5.HashData(bytes));
		}

		/// <summary>Reloads a mod from its DLL (HarmonyLoader.TryLoadMod unloads it first)</summary>
		public static bool Reload(string name) {
			var m = LoaderType?.GetMethod("TryLoadMod", AnyStatic, null, new[] { typeof(string) }, null) ?? throw new AgentException("HarmonyLoader.TryLoadMod wasn't found");
			return m.Invoke(null, new object[] { name }) is true;
		}
	}

	/// <summary>
	/// A Harmony mod as a node ("harmony:&lt;name&gt;" root): its types' static members ("t:&lt;type&gt;" segments)
	/// and the loader's HarmonyMod object ("m:" segments, eg. m:Hooks)
	/// </summary>
	sealed class HarmonyModView {
		public readonly object Mod;
		public HarmonyModView(object mod) => Mod = mod;
		public string Name => Oxide.GetText(Mod, "Name") ?? "";
	}
}
