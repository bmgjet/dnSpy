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
using System.Globalization;
using System.Text;

namespace dnSpy.FerriteAgent {
	/// <summary>
	/// Readable names for obfuscated names. This is a copy of the algorithm in dnSpy's IdentifierEscaper
	/// (dnSpy.Contracts.Logic) and must give the same results, so names typed in dnSpy resolve here.
	/// </summary>
	static class Readable {
		public static bool IsObfuscatedName(string? id) {
			if (id is null || id.Length == 0)
				return false;
			int count = 0;
			foreach (var c in id) {
				if (IsObfuscationChar(c))
					count++;
			}
			return count >= 2 || count == id.Length;
		}

		static bool IsObfuscationChar(char c) {
			if (c < 0x20 || c == 0x7F)
				return true;
			if (c < 0x80)
				return false;
			if (c == 0x115F || c == 0x1160 || c == 0x3164 || c == 0xFFA0)
				return true;
			switch (char.GetUnicodeCategory(c)) {
			case UnicodeCategory.Control:
			case UnicodeCategory.Format:
			case UnicodeCategory.SpaceSeparator:
			case UnicodeCategory.LineSeparator:
			case UnicodeCategory.ParagraphSeparator:
			case UnicodeCategory.PrivateUse:
			case UnicodeCategory.OtherNotAssigned:
				return true;
			default:
				return false;
			}
		}

		public static string GetReadableName(string id) {
			// FNV-1a, 64-bit (string.GetHashCode() is randomized per process)
			ulong h = 14695981039346656037UL;
			foreach (var c in id) {
				h ^= c;
				h *= 1099511628211UL;
			}
			// 5 syllables: 80^5 = 3.3 billion names
			var chars = new char[10];
			for (int i = 0; i < 5; i++) {
				int n = (int)(h % 80);
				h /= 80;
				chars[i * 2] = Consonants[n / 5];
				chars[i * 2 + 1] = Vowels[n % 5];
			}
			chars[0] = char.ToUpperInvariant(chars[0]);
			return new string(chars);
		}

		public static string MakeReadable(string? text) {
			if (text is null)
				return string.Empty;
			StringBuilder? sb = null;
			int copied = 0;
			for (int i = 0; i < text.Length;) {
				if (!IsNamePart(text[i])) {
					i++;
					continue;
				}
				int start = i;
				while (i < text.Length && IsNamePart(text[i]))
					i++;
				var name = text.Substring(start, i - start);
				if (!IsObfuscatedName(name))
					continue;
				sb ??= new StringBuilder(text.Length);
				sb.Append(text, copied, start - copied);
				sb.Append(GetReadableName(name));
				copied = i;
			}
			if (sb is null)
				return text;
			sb.Append(text, copied, text.Length - copied);
			return sb.ToString();
		}

		static bool IsNamePart(char c) {
			if (c < 0x80)
				return c == '_' || char.IsLetterOrDigit(c);
			return true;
		}

		const string Consonants = "bdfghjklmnprstvz";
		const string Vowels = "aeiou";

		/// <summary>true if <paramref name="actual"/> is <paramref name="name"/>, or its readable name is</summary>
		public static bool Matches(string actual, string name) =>
			actual == name || (IsObfuscatedName(actual) && GetReadableName(actual) == name);
	}
}
