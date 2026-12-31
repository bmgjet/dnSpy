// Copyright (c) 2011 AlphaSierraPapa for the SharpDevelop Team
//
// Permission is hereby granted, free of charge, to any person obtaining a copy of this
// software and associated documentation files (the "Software"), to deal in the Software
// without restriction, including without limitation the rights to use, copy, modify, merge,
// publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons
// to whom the Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all copies or
// substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED,
// INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR
// PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE
// FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
// OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.


using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using dnSpy.Contracts.Decompiler;
using ICSharpCode.NRefactory.CSharp;

namespace dnSpy.Decompiler.ILSpy.Core.CSharp {
	/// <summary>
	/// The decompiler names local variables after their type or the member they come from. For an obfuscated
	/// name (eg. made of invisible characters) it escapes each character as _uXXXX, giving names like
	/// u200E_u202D_u206C. This gives those variables the readable name dnSpy shows for the original name
	/// (<see cref="IdentifierEscaper.GetReadableName(string)"/>), with a lower case first letter.
	/// </summary>
	static class ReadableVariableNames {
		// Every character escaped, the first escape without its '_', and an optional number the decompiler
		// adds to make the name unique
		static readonly Regex escapedName = new Regex(@"^_?u([0-9A-F]{4})((?:_u[0-9A-F]{4})*)([0-9]*)$", RegexOptions.CultureInvariant);

		public static void Run(AstNode root) {
			if (!IdentifierEscaper.ReadableObfuscatedNames)
				return;
			foreach (var id in root.Descendants.OfType<Identifier>()) {
				if (id.IsNull || id.Name.Length < 5 || id.Name[0] != 'u' && id.Name[0] != '_')
					continue;
				var readable = GetReadableName(id.Name);
				if (readable is not null)
					id.Name = readable;
			}
		}

		static string? GetReadableName(string name) {
			var m = escapedName.Match(name);
			if (!m.Success)
				return null;
			var sb = new StringBuilder();
			sb.Append((char)System.Convert.ToUInt16(m.Groups[1].Value, 16));
			var rest = m.Groups[2].Value;
			for (int i = 0; i + 6 <= rest.Length; i += 6)
				sb.Append((char)System.Convert.ToUInt16(rest.Substring(i + 2, 4), 16));
			var original = sb.ToString();
			if (!IdentifierEscaper.IsObfuscatedName(original))
				return null;
			var readable = IdentifierEscaper.GetReadableName(original);
			return char.ToLowerInvariant(readable[0]) + readable.Substring(1) + m.Groups[3].Value;
		}
	}
}
