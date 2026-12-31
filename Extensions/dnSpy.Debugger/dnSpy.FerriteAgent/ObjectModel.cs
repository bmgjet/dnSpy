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
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace dnSpy.FerriteAgent {
	static class Reflect {
		public const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
		public const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

		/// <summary>
		/// Finds a type by full name. When several loaded assemblies define it (eg. Oxide loads every compiled
		/// version of a plugin), the last loaded one wins, which is the newest.
		/// </summary>
		public static Type? FindType(string fullName) {
			Type? found = null;
			foreach (var asm in AppDomain.CurrentDomain.GetAssemblies()) {
				Type? t;
				try {
					t = asm.GetType(fullName, false);
				}
				catch {
					continue;
				}
				if (t is not null)
					found = t;
			}
			if (found is null && Readable.MakeReadable(fullName) == fullName) {
				// A type name with readable names of obfuscated names (see Readable)
				foreach (var asm in AppDomain.CurrentDomain.GetAssemblies()) {
					Type[] types;
					try {
						types = asm.GetTypes();
					}
					catch (System.Reflection.ReflectionTypeLoadException ex) {
						types = Array.FindAll(ex.Types, a => a is not null)!;
					}
					catch {
						continue;
					}
					foreach (var t in types) {
						var n = t.FullName;
						if (n is not null && n != fullName && Readable.MakeReadable(n) == fullName)
							found = t;
					}
				}
			}
			return found;
		}

		public static string TypeName(Type? type) {
			if (type is null)
				return "?";
			if (type.IsArray)
				return TypeName(type.GetElementType()) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
			if (Nullable.GetUnderlyingType(type) is Type u)
				return TypeName(u) + "?";
			var name = type.Name;
			int tick = name.IndexOf('`');
			if (tick >= 0)
				name = name.Substring(0, tick);
			if (type.IsGenericType)
				name += "<" + string.Join(", ", type.GetGenericArguments().Select(TypeName)) + ">";
			return Alias(type) ?? name;
		}

		static string? Alias(Type t) {
			if (t == typeof(int)) return "int";
			if (t == typeof(uint)) return "uint";
			if (t == typeof(long)) return "long";
			if (t == typeof(ulong)) return "ulong";
			if (t == typeof(short)) return "short";
			if (t == typeof(ushort)) return "ushort";
			if (t == typeof(byte)) return "byte";
			if (t == typeof(sbyte)) return "sbyte";
			if (t == typeof(bool)) return "bool";
			if (t == typeof(float)) return "float";
			if (t == typeof(double)) return "double";
			if (t == typeof(decimal)) return "decimal";
			if (t == typeof(string)) return "string";
			if (t == typeof(char)) return "char";
			if (t == typeof(object)) return "object";
			if (t == typeof(void)) return "void";
			return null;
		}
	}

	/// <summary>Static members of a type, used as a node ("s:" path segment or "type:" root)</summary>
	sealed class StaticsOf {
		public readonly Type Type;
		public StaticsOf(Type type) => Type = type;
	}

	/// <summary>A member, element or entry of a node</summary>
	sealed class Child {
		public string Segment = "";
		public string Name = "";
		public string Kind = "";	// field, property, item, entry, static
		public Type? DeclaredType;
		public object? Value;
		public string? Error;
		public bool CanWrite;
	}

	/// <summary>
	/// Values are addressed by paths, re-resolved on every request, so a view follows plugin reloads and
	/// replaced objects. Segments are separated by '/', and their argument is URI-escaped:
	///	root:	plugin:&lt;name&gt;, type:&lt;full type name&gt;, players, entities
	///	m:&lt;name&gt;	field or property
	///	s:	static members of the current object's type
	///	i:&lt;n&gt;	n-th element of a list/array/collection
	///	k:&lt;key&gt;	dictionary value whose key's text is &lt;key&gt;
	///	w:&lt;member.path&gt;=&lt;text&gt;	first element (dictionary value) whose member path's text is &lt;text&gt;
	/// </summary>
	static class ObjectModel {
		public const int MaxItems = 1000;

		public static string[] Split(string path) => path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);

		static string Arg(string segment) {
			int i = segment.IndexOf(':');
			return i < 0 ? string.Empty : Uri.UnescapeDataString(segment.Substring(i + 1));
		}

		public static string Escape(string s) => Uri.EscapeDataString(s);

		public static object? ResolveRoot(string segment) {
			if (segment.StartsWith("plugin:", StringComparison.Ordinal))
				return Oxide.GetPlugin(Arg(segment)) ?? throw new AgentException("No loaded plugin named " + Arg(segment));
			if (segment.StartsWith("type:", StringComparison.Ordinal)) {
				var type = Reflect.FindType(Arg(segment)) ?? throw new AgentException("Type not found: " + Arg(segment));
				return new StaticsOf(type);
			}
			if (segment.StartsWith("harmony:", StringComparison.Ordinal))
				return new HarmonyModView(Harmony.GetMod(Arg(segment)) ?? throw new AgentException("No loaded Harmony mod named " + Arg(segment)));
			if (segment == "players")
				return GetStatic("BasePlayer", "activePlayerList") ?? throw new AgentException("BasePlayer.activePlayerList wasn't found");
			if (segment == "entities")
				return GetStatic("BaseNetworkable", "serverEntities") ?? throw new AgentException("BaseNetworkable.serverEntities wasn't found");
			throw new AgentException("Unknown root '" + segment + "': use plugin:<name>, harmony:<name>, type:<full name>, players or entities");
		}

		static object? GetStatic(string typeName, string member) {
			var type = Reflect.FindType(typeName);
			if (type is null)
				return null;
			var f = type.GetField(member, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
			if (f is not null)
				return f.GetValue(null);
			return type.GetProperty(member, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
		}

		/// <summary>Resolves a path. <paramref name="chain"/> gets (owner, segment) of every step, for write back.</summary>
		public static object? Resolve(string path, List<(object? owner, string segment)>? chain = null) {
			var segs = Split(path);
			if (segs.Length == 0)
				throw new AgentException("Empty path");
			object? current = ResolveRoot(segs[0]);
			for (int i = 1; i < segs.Length; i++) {
				chain?.Add((current, segs[i]));
				current = Step(current, segs[i], path);
			}
			return current;
		}

		static object? Step(object? current, string seg, string path) {
			if (current is null)
				throw new AgentException($"null value before '{seg}' in {path}");
			if (current is HarmonyModView hm) {
				if (seg.StartsWith("t:", StringComparison.Ordinal)) {
					var name = Arg(seg);
					var t = Harmony.TypesOf(hm.Mod).FirstOrDefault(a => a.FullName == name) ?? Harmony.TypesOf(hm.Mod).FirstOrDefault(a => a.FullName is not null && Readable.MakeReadable(a.FullName) == name);
					return new StaticsOf(t ?? throw new AgentException($"Harmony mod {hm.Name} has no type {name}"));
				}
				if (seg.StartsWith("m:", StringComparison.Ordinal))
					return GetMember(hm.Mod, Arg(seg), out _);
				throw new AgentException("A Harmony mod has t:<type> and m:<member> segments, not " + seg);
			}
			if (seg == "s:")
				return current is StaticsOf ? current : new StaticsOf(current.GetType());
			if (seg.StartsWith("m:", StringComparison.Ordinal))
				return GetMember(current, Arg(seg), out _);
			if (seg.StartsWith("i:", StringComparison.Ordinal)) {
				if (!int.TryParse(Arg(seg), NumberStyles.Integer, CultureInfo.InvariantCulture, out int index) || index < 0)
					throw new AgentException("Bad index: " + seg);
				return ElementAt(current, index);
			}
			if (seg.StartsWith("k:", StringComparison.Ordinal)) {
				var key = Arg(seg);
				if (current is IDictionary dict) {
					foreach (DictionaryEntry e in dict) {
						if (Text(e.Key) == key)
							return e.Value;
					}
				}
				else {
					foreach (var item in Enumerate(current)) {
						if (TryGetKeyValuePair(item, out var k, out var v) && Text(k) == key)
							return v;
					}
				}
				throw new AgentException("Key not found: " + key);
			}
			if (seg.StartsWith("w:", StringComparison.Ordinal)) {
				var arg = Arg(seg);
				int eq = arg.IndexOf('=');
				if (eq <= 0)
					throw new AgentException("Filter must be w:<member.path>=<value>: " + seg);
				var memberPath = arg.Substring(0, eq);
				var want = arg.Substring(eq + 1);
				foreach (var item in Values(current)) {
					if (item is not null && MatchesMemberPath(item, memberPath, want))
						return item;
				}
				throw new AgentException($"No element with {memberPath} = {want}");
			}
			throw new AgentException("Unknown path segment: " + seg);
		}

		public static bool MatchesMemberPath(object item, string memberPath, string want) {
			object? v = item;
			foreach (var name in memberPath.Split('.')) {
				if (v is null)
					return false;
				try {
					v = GetMember(v, name, out _);
				}
				catch {
					return false;
				}
			}
			return string.Equals(Text(v), want, StringComparison.Ordinal) || string.Equals(Display(v), want, StringComparison.Ordinal);
		}

		/// <summary>Elements of a collection; for dictionaries, their values</summary>
		public static IEnumerable<object?> Values(object collection) {
			if (collection is IDictionary dict) {
				foreach (DictionaryEntry e in dict)
					yield return e.Value;
				yield break;
			}
			foreach (var item in Enumerate(collection)) {
				if (TryGetKeyValuePair(item, out _, out var v))
					yield return v;
				else
					yield return item;
			}
		}

		public static IEnumerable<object?> Enumerate(object collection) {
			if (collection is string || collection is not IEnumerable e)
				throw new AgentException(Reflect.TypeName(collection.GetType()) + " isn't a collection");
			foreach (var item in e)
				yield return item;
		}

		static object? ElementAt(object collection, int index) {
			if (collection is IList list)
				return index < list.Count ? list[index] : throw new AgentException("Index out of range: " + index);
			int i = 0;
			foreach (var item in Enumerate(collection)) {
				if (i++ == index)
					return TryGetKeyValuePair(item, out _, out var v) ? v : item;
			}
			throw new AgentException("Index out of range: " + index);
		}

		static bool TryGetKeyValuePair(object? item, out object? key, out object? value) {
			key = value = null;
			if (item is null)
				return false;
			var t = item.GetType();
			if (!t.IsGenericType || t.GetGenericTypeDefinition() != typeof(KeyValuePair<,>))
				return false;
			key = t.GetProperty("Key")!.GetValue(item);
			value = t.GetProperty("Value")!.GetValue(item);
			return true;
		}

		// ---- members ----

		static FieldInfo? FindField(Type type, string name, bool isStatic) {
			for (var t = type; t is not null; t = t.BaseType) {
				var f = t.GetField(name, isStatic ? Reflect.Static : Reflect.Instance) ?? t.GetField("<" + name + ">k__BackingField", isStatic ? Reflect.Static : Reflect.Instance);
				if (f is not null)
					return f;
			}
			// A readable name of an obfuscated field (see Readable)
			for (var t = type; t is not null; t = t.BaseType) {
				foreach (var f in t.GetFields(isStatic ? Reflect.Static : Reflect.Instance)) {
					if (Readable.Matches(f.Name, name))
						return f;
				}
			}
			return null;
		}

		static PropertyInfo? FindProperty(Type type, string name, bool isStatic) {
			for (var t = type; t is not null; t = t.BaseType) {
				var p = t.GetProperty(name, isStatic ? Reflect.Static : Reflect.Instance);
				if (p is not null && p.GetIndexParameters().Length == 0)
					return p;
			}
			for (var t = type; t is not null; t = t.BaseType) {
				foreach (var p in t.GetProperties(isStatic ? Reflect.Static : Reflect.Instance)) {
					if (p.GetIndexParameters().Length == 0 && Readable.Matches(p.Name, name))
						return p;
				}
			}
			return null;
		}

		public static object? GetMember(object owner, string name, out Type declaredType) {
			bool isStatic = owner is StaticsOf;
			var type = owner is StaticsOf so ? so.Type : owner.GetType();
			object? target = isStatic ? null : owner;
			var f = FindField(type, name, isStatic);
			if (f is not null) {
				declaredType = f.FieldType;
				return f.GetValue(target);
			}
			var p = FindProperty(type, name, isStatic);
			if (p is not null && p.GetGetMethod(true) is not null) {
				declaredType = p.PropertyType;
				return p.GetValue(target);
			}
			throw new AgentException($"{Reflect.TypeName(type)} has no field or property '{name}'");
		}

		public static void SetMember(object owner, string name, object? value) {
			bool isStatic = owner is StaticsOf;
			var type = owner is StaticsOf so ? so.Type : owner.GetType();
			object? target = isStatic ? null : owner;
			var f = FindField(type, name, isStatic);
			if (f is not null) {
				if (f.IsLiteral)
					throw new AgentException(name + " is a constant");
				f.SetValue(target, value);
				return;
			}
			var p = FindProperty(type, name, isStatic);
			if (p is not null && p.GetSetMethod(true) is not null) {
				p.SetValue(target, value);
				return;
			}
			throw new AgentException($"{Reflect.TypeName(type)}.{name} can't be written");
		}

		public static Type? MemberType(object owner, string name) {
			bool isStatic = owner is StaticsOf;
			var type = owner is StaticsOf so ? so.Type : owner.GetType();
			return FindField(type, name, isStatic)?.FieldType ?? FindProperty(type, name, isStatic)?.PropertyType;
		}

		/// <summary>Lists the members, elements or entries of a value</summary>
		public static List<Child> GetChildren(object? value, bool includeProperties, int maxItems = MaxItems) {
			var list = new List<Child>();
			if (value is null || IsSimple(value.GetType()))
				return list;
			if (value is HarmonyModView hm) {
				foreach (var t in Harmony.TypesOf(hm.Mod))
					list.Add(new Child { Segment = "t:" + Escape(t.FullName ?? t.Name), Name = Reflect.TypeName(t), Kind = "type", DeclaredType = t, Value = new StaticsOf(t) });
				if (Oxide.Get<ICollection>(hm.Mod, "Hooks") is ICollection hooks && hooks.Count > 0)
					list.Add(new Child { Segment = "m:Hooks", Name = "Hooks", Kind = "property", DeclaredType = hooks.GetType(), Value = hooks });
				return list;
			}

			bool isStatic = value is StaticsOf;
			var type = value is StaticsOf so ? so.Type : value.GetType();

			if (!isStatic && value is not string && value is IEnumerable && !(value is Delegate)) {
				int index = 0;
				if (value is IDictionary dict) {
					foreach (DictionaryEntry e in dict) {
						if (index++ >= maxItems)
							break;
						list.Add(new Child { Segment = "k:" + Escape(Text(e.Key)), Name = "[" + Display(e.Key) + "]", Kind = "entry", DeclaredType = e.Value?.GetType(), Value = e.Value, CanWrite = false });
					}
				}
				else {
					try {
						foreach (var item in Enumerate(value)) {
							if (index >= maxItems)
								break;
							if (TryGetKeyValuePair(item, out var k, out var v))
								list.Add(new Child { Segment = "k:" + Escape(Text(k)), Name = "[" + Display(k) + "]", Kind = "entry", DeclaredType = v?.GetType(), Value = v });
							else
								list.Add(new Child { Segment = "i:" + index.ToString(CultureInfo.InvariantCulture), Name = "[" + index.ToString(CultureInfo.InvariantCulture) + "]", Kind = "item", DeclaredType = item?.GetType(), Value = item, CanWrite = value is IList l && !l.IsReadOnly && !(value is Array) || value is Array });
							index++;
						}
					}
					catch (InvalidOperationException ex) {
						list.Add(new Child { Segment = "", Name = "(enumeration failed)", Kind = "error", Error = ex.Message });
					}
				}
			}

			// Built-in collections: show their items and Count, not their implementation
			if (!isStatic && value is IEnumerable && (type.Namespace?.StartsWith("System", StringComparison.Ordinal) == true || type.IsArray)) {
				if (value is ICollection col)
					list.Add(new Child { Segment = "", Name = "Count", Kind = "property", DeclaredType = typeof(int), Value = col.Count });
				return list;
			}

			var seen = new HashSet<string>(StringComparer.Ordinal);
			for (var t = type; t is not null && t != typeof(object) && t != typeof(ValueType); t = t.BaseType) {
				foreach (var f in t.GetFields(isStatic ? Reflect.Static : Reflect.Instance)) {
					if (f.IsLiteral && !isStatic)
						continue;
					var name = f.Name;
					bool backing = name.StartsWith("<", StringComparison.Ordinal) && name.EndsWith(">k__BackingField", StringComparison.Ordinal);
					if (backing)
						name = name.Substring(1, name.Length - "<>k__BackingField".Length);
					else if (name.Contains('<') || f.IsDefined(typeof(CompilerGeneratedAttribute), false))
						continue;
					if (!seen.Add(name))
						continue;
					var c = new Child { Segment = "m:" + Escape(name), Name = name, Kind = backing ? "property" : "field", DeclaredType = f.FieldType, CanWrite = !f.IsLiteral && !f.IsInitOnly };
					try {
						c.Value = f.GetValue(isStatic ? null : value);
					}
					catch (Exception ex) {
						c.Error = ex.GetType().Name + ": " + ex.Message;
					}
					list.Add(c);
				}
				if (includeProperties) {
					foreach (var p in t.GetProperties(isStatic ? Reflect.Static : Reflect.Instance)) {
						// Skip indexers and explicit interface implementations (their names contain '.')
						if (p.GetIndexParameters().Length != 0 || p.Name.Contains('.') || !seen.Add(p.Name))
							continue;
						var getter = p.GetGetMethod(true);
						if (getter is null)
							continue;
						var c = new Child { Segment = "m:" + Escape(p.Name), Name = p.Name, Kind = "property", DeclaredType = p.PropertyType, CanWrite = p.GetSetMethod(true) is not null };
						try {
							c.Value = p.GetValue(isStatic ? null : value);
						}
						catch (TargetInvocationException ex) {
							c.Error = (ex.InnerException ?? ex).GetType().Name + ": " + (ex.InnerException ?? ex).Message;
						}
						catch (Exception ex) {
							c.Error = ex.GetType().Name + ": " + ex.Message;
						}
						list.Add(c);
					}
				}
			}

			if (!isStatic && type.GetFields(Reflect.Static).Length + type.GetProperties(Reflect.Static).Length > 0)
				list.Add(new Child { Segment = "s:", Name = "[static]", Kind = "static", DeclaredType = type, Value = new StaticsOf(type) });
			return list;
		}

		// ---- formatting and parsing ----

		public static bool IsSimple(Type type) {
			if (Nullable.GetUnderlyingType(type) is Type u)
				type = u;
			return type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) || type == typeof(DateTime) ||
				type == typeof(TimeSpan) || type == typeof(Guid) || type == typeof(DateTimeOffset);
		}

		public static bool HasChildren(object? value) {
			if (value is null)
				return false;
			if (value is HarmonyModView)
				return true;
			var t = value is StaticsOf so ? so.Type : value.GetType();
			return value is StaticsOf || !IsSimple(t);
		}

		/// <summary>Text used for keys and filters (no quotes)</summary>
		public static string Text(object? value) => value switch {
			null => "null",
			string s => s,
			IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
			_ => value.ToString() ?? "",
		};

		/// <summary>Text shown in the UI</summary>
		public static string Display(object? value) {
			if (value is null)
				return "null";
			if (value is StaticsOf so)
				return Reflect.TypeName(so.Type);
			if (value is HarmonyModView hmv)
				return "Harmony mod " + hmv.Name;
			if (value is string s)
				return "\"" + (s.Length > 4000 ? s.Substring(0, 4000) + "..." : s) + "\"";
			if (value is char ch)
				return "'" + ch + "'";
			if (value is bool b)
				return b ? "true" : "false";
			var type = value.GetType();
			if (IsSimple(type))
				return Text(value);
			if (value is ICollection col)
				return Reflect.TypeName(type) + " (Count = " + col.Count.ToString(CultureInfo.InvariantCulture) + ")";
			if (value is Delegate d)
				return Reflect.TypeName(type) + " → " + (d.Method.DeclaringType?.Name ?? "?") + "." + d.Method.Name;
			string? text = null;
			try {
				var toString = type.GetMethod("ToString", Type.EmptyTypes);
				if (toString is not null && toString.DeclaringType != typeof(object) && toString.DeclaringType != typeof(ValueType))
					text = value.ToString();
			}
			catch {
			}
			if (string.IsNullOrEmpty(text) || text == type.FullName)
				return "{" + Reflect.TypeName(type) + "}";
			return text!.Length > 300 ? text.Substring(0, 300) + "..." : text;
		}

		public static bool IsEditable(Type? type) {
			if (type is null)
				return false;
			if (Nullable.GetUnderlyingType(type) is Type u)
				type = u;
			return IsSimple(type) || IsVectorLike(type);
		}

		static FieldInfo[]? VectorFields(Type type) {
			if (!type.IsValueType)
				return null;
			var names = new[] { "x", "y", "z", "w" };
			var fields = new List<FieldInfo>();
			foreach (var n in names) {
				var f = type.GetField(n, BindingFlags.Public | BindingFlags.Instance);
				if (f is null)
					break;
				if (f.FieldType != typeof(float) && f.FieldType != typeof(double) && f.FieldType != typeof(int))
					return null;
				fields.Add(f);
			}
			return fields.Count >= 2 ? fields.ToArray() : null;
		}

		static bool IsVectorLike(Type type) => VectorFields(type) is not null;

		public static object? Parse(string text, Type type) {
			if (Nullable.GetUnderlyingType(type) is Type u) {
				if (text == "null" || text.Length == 0)
					return null;
				type = u;
			}
			if (type == typeof(string)) {
				if (text == "null")
					return null;
				if (text.Length >= 2 && text[0] == '"' && text[text.Length - 1] == '"')
					return text.Substring(1, text.Length - 2);
				return text;
			}
			if (type == typeof(bool)) {
				if (text == "1") return true;
				if (text == "0") return false;
				return bool.Parse(text);
			}
			if (type == typeof(char))
				return text.Trim('\'')[0];
			if (type.IsEnum)
				return Enum.Parse(type, text, true);
			if (type == typeof(Guid))
				return Guid.Parse(text);
			if (type == typeof(TimeSpan))
				return TimeSpan.Parse(text, CultureInfo.InvariantCulture);
			if (type == typeof(DateTime))
				return DateTime.Parse(text, CultureInfo.InvariantCulture);
			if (type.IsPrimitive || type == typeof(decimal))
				return Convert.ChangeType(text.Trim(), type, CultureInfo.InvariantCulture);
			var vf = VectorFields(type);
			if (vf is not null) {
				var parts = text.Trim().Trim('(', ')', '[', ']').Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
				if (parts.Length != vf.Length)
					throw new AgentException($"Expected {vf.Length} numbers, eg. ({string.Join(", ", vf.Select(a => "0"))})");
				object boxed = Activator.CreateInstance(type)!;
				for (int i = 0; i < vf.Length; i++)
					vf[i].SetValue(boxed, Convert.ChangeType(parts[i], vf[i].FieldType, CultureInfo.InvariantCulture));
				return boxed;
			}
			throw new AgentException("Values of type " + Reflect.TypeName(type) + " can't be edited");
		}

		/// <summary>Writes a value at a path, writing modified structs back to their owners</summary>
		public static void Set(string path, string text) {
			var chain = new List<(object? owner, string segment)>();
			Resolve(path, chain);
			if (chain.Count == 0)
				throw new AgentException("A root can't be written");
			var (owner, segment) = chain[chain.Count - 1];
			if (owner is null)
				throw new AgentException("Owner is null");
			object? newValue;
			if (segment.StartsWith("m:", StringComparison.Ordinal)) {
				var name = Arg(segment);
				var type = MemberType(owner, name) ?? throw new AgentException("Unknown member " + name);
				newValue = Parse(text, type);
				SetMember(owner, name, newValue);
			}
			else if (segment.StartsWith("i:", StringComparison.Ordinal) && owner is IList list) {
				int index = int.Parse(Arg(segment), CultureInfo.InvariantCulture);
				var elemType = owner.GetType().IsArray ? owner.GetType().GetElementType()! : (owner.GetType().IsGenericType ? owner.GetType().GetGenericArguments()[0] : list[index]?.GetType() ?? typeof(object));
				list[index] = Parse(text, elemType);
			}
			else if (segment.StartsWith("k:", StringComparison.Ordinal) && owner is IDictionary dict) {
				var key = Arg(segment);
				object? realKey = null;
				foreach (DictionaryEntry e in dict) {
					if (Text(e.Key) == key) {
						realKey = e.Key;
						break;
					}
				}
				if (realKey is null)
					throw new AgentException("Key not found: " + key);
				var valueType = owner.GetType().IsGenericType ? owner.GetType().GetGenericArguments()[1] : dict[realKey]?.GetType() ?? typeof(object);
				dict[realKey] = Parse(text, valueType);
			}
			else
				throw new AgentException("This value can't be written: " + segment);

			// Structs are copies: write each modified struct back to its owner
			for (int i = chain.Count - 1; i > 0; i--) {
				var (o, _) = chain[i];
				if (o is null || !o.GetType().IsValueType)
					break;
				var (parent, parentSeg) = chain[i - 1];
				if (parent is null || !parentSeg.StartsWith("m:", StringComparison.Ordinal))
					break;
				SetMember(parent, Arg(parentSeg), o);
			}
		}
	}
}
