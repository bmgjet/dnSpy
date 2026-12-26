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
using System.Reflection;

namespace dnSpy.FerriteAgent {
	/// <summary>
	/// Oxide (uMod) access through reflection: Oxide.Core.Interface.Oxide (OxideMod) and its RootPluginManager.
	/// The plugin manager only holds the loaded instance of each plugin, which comes from the newest compiled
	/// assembly (Oxide never unloads older ones).
	/// </summary>
	static class Oxide {
		static object? GetOxideMod() {
			var iface = Reflect.FindType("Oxide.Core.Interface");
			return iface?.GetProperty("Oxide", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
		}

		public static bool IsPresent => GetOxideMod() is not null;

		public static IEnumerable<object> GetPlugins() {
			var mod = GetOxideMod();
			var manager = mod?.GetType().GetProperty("RootPluginManager")?.GetValue(mod);
			var plugins = manager?.GetType().GetMethod("GetPlugins", Type.EmptyTypes)?.Invoke(manager, null) as IEnumerable;
			if (plugins is null)
				yield break;
			var list = new List<object>();
			foreach (var p in plugins) {
				if (p is not null)
					list.Add(p);
			}
			foreach (var p in list)
				yield return p;
		}

		public static object? GetPlugin(string name) {
			foreach (var p in GetPlugins()) {
				if (string.Equals(Get<string>(p, "Name"), name, StringComparison.OrdinalIgnoreCase))
					return p;
			}
			return null;
		}

		public static T? Get<T>(object obj, string property) {
			try {
				var value = obj.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(obj);
				return value is T t ? t : default;
			}
			catch {
				return default;
			}
		}

		public static string? GetText(object obj, string property) {
			try {
				return obj.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(obj)?.ToString();
			}
			catch {
				return null;
			}
		}

		public static bool ReloadPlugin(string name) {
			var mod = GetOxideMod() ?? throw new AgentException("Oxide isn't loaded");
			var m = mod.GetType().GetMethod("ReloadPlugin", new[] { typeof(string) }) ?? throw new AgentException("OxideMod.ReloadPlugin wasn't found");
			return m.Invoke(mod, new object[] { name }) is true;
		}
	}
}
