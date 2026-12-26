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
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace dnSpy.Debugger.DotNet.CorDebug.Ferrite.Plugins {
	/// <summary>
	/// Reads and changes methods in an Oxide plugin's C# source file. Oxide watches the plugins folder and
	/// recompiles and reloads a plugin when its file changes, which is how a running plugin's code is edited
	/// (the server's runtime doesn't support hot reload of IL).
	/// </summary>
	static class PluginSource {
		public static string ReadAllText(string file, out Encoding encoding) {
			using var reader = new StreamReader(file, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
			var text = reader.ReadToEnd();
			encoding = reader.CurrentEncoding;
			return text;
		}

		/// <summary>
		/// Finds a method or constructor. <paramref name="declaringType"/> is the CLR full name, eg.
		/// "Oxide.Plugins.MyPlugin+PlayerData"; <paramref name="signature"/> is the agent's signature string,
		/// eg. "void OnPlayerConnected(BasePlayer player)". Returns the span of the whole declaration.
		/// </summary>
		public static TextSpan? FindMethod(string source, string declaringType, string name, string signature) {
			var root = CSharpSyntaxTree.ParseText(source).GetRoot();
			var typeNames = declaringType.Split('.', '+').Select(a => StripArity(a)).ToArray();
			var shortType = typeNames.Length == 0 ? "" : typeNames[typeNames.Length - 1];
			var paramNames = ParameterNames(signature);

			BaseMethodDeclarationSyntax? best = null;
			foreach (var decl in root.DescendantNodes().OfType<BaseMethodDeclarationSyntax>()) {
				var typeDecl = decl.Parent as TypeDeclarationSyntax;
				if (typeDecl is null || typeDecl.Identifier.ValueText != shortType)
					continue;
				string declName = decl switch {
					MethodDeclarationSyntax m => m.Identifier.ValueText,
					ConstructorDeclarationSyntax c => c.Modifiers.Any(SyntaxKind.StaticKeyword) ? ".cctor" : ".ctor",
					_ => "",
				};
				if (declName != name)
					continue;
				var names = decl.ParameterList.Parameters.Select(p => p.Identifier.ValueText).ToArray();
				if (paramNames is not null && names.SequenceEqual(paramNames))
					return DeclarationSpan(source, decl);
				best ??= decl;
			}
			return best is null ? null : DeclarationSpan(source, best);
		}

		// The declaration (attributes included) from the start of its first line, without leading trivia such as
		// comments or #region lines above it, which belong to the surrounding code
		static TextSpan DeclarationSpan(string source, BaseMethodDeclarationSyntax decl) {
			int start = decl.SpanStart;
			while (start > 0 && (source[start - 1] == ' ' || source[start - 1] == '\t'))
				start--;
			return TextSpan.FromBounds(start, decl.Span.End);
		}

		static string StripArity(string name) {
			int i = name.IndexOf('`');
			return i < 0 ? name : name.Substring(0, i);
		}

		static string[]? ParameterNames(string signature) {
			int open = signature.IndexOf('(');
			int close = signature.LastIndexOf(')');
			if (open < 0 || close < open)
				return null;
			var inner = signature.Substring(open + 1, close - open - 1).Trim();
			if (inner.Length == 0)
				return Array.Empty<string>();
			// Types can contain commas (generics), names can't: take the last identifier of each top level part
			var parts = new System.Collections.Generic.List<string>();
			int depth = 0, start = 0;
			for (int i = 0; i < inner.Length; i++) {
				char c = inner[i];
				if (c == '<' || c == '[' || c == '(') depth++;
				else if (c == '>' || c == ']' || c == ')') depth--;
				else if (c == ',' && depth == 0) {
					parts.Add(inner.Substring(start, i - start));
					start = i + 1;
				}
			}
			parts.Add(inner.Substring(start));
			return parts.Select(p => p.Trim().Split(' ').Last()).ToArray();
		}

		/// <summary>Checks that the edited file still parses</summary>
		public static string[] GetSyntaxErrors(string source) =>
			CSharpSyntaxTree.ParseText(source).GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)
				.Select(d => "line " + (d.Location.GetLineSpan().StartLinePosition.Line + 1).ToString() + ": " + d.GetMessage()).ToArray();

		public static void WriteAllText(string file, string text, Encoding encoding) {
			var tmp = file + ".dnspy.tmp";
			File.WriteAllText(tmp, text, encoding);
			File.Copy(tmp, file, overwrite: true);
			File.Delete(tmp);
		}
	}
}
