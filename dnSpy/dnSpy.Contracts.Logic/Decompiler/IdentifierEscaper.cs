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

namespace dnSpy.Contracts.Decompiler {
	/// <summary>
	/// Escapes identifiers
	/// </summary>
	public static class IdentifierEscaper {
		const int MAX_IDENTIFIER_LENGTH = 512;
		const string EMPTY_NAME = "<<EMPTY_NAME>>";

		/// <summary>
		/// true (default) to show obfuscated identifiers, eg. names made of invisible characters such as
		/// <c>\u200D\u202C\u202E</c>, as readable generated names (see <see cref="GetReadableName(string)"/>)
		/// instead of escape sequences
		/// </summary>
		public static bool ReadableObfuscatedNames { get; set; } = true;

		/// <summary>
		/// Truncates the length of <paramref name="s"/> if it's too long
		/// </summary>
		/// <param name="s">Identifier string</param>
		/// <returns></returns>
		public static string? Truncate(string? s) => Truncate(s, MAX_IDENTIFIER_LENGTH);

		/// <summary>
		/// Truncates the length of <paramref name="s"/> if it's too long
		/// </summary>
		/// <param name="s">Identifier string</param>
		/// <param name="maxLength">Max length</param>
		/// <returns></returns>
		public static string? Truncate(string? s, int maxLength) {
			if (s is null || s.Length <= maxLength)
				return s;

			return s.Substring(0, maxLength) + "…";
		}

		/// <summary>
		/// Escapes an identifier
		/// </summary>
		/// <param name="id">Identifier</param>
		/// <returns></returns>
		public static string Escape(string? id) => Escape(id, false);

		/// <summary>
		/// Escapes an identifier
		/// </summary>
		/// <param name="id">Identifier</param>
		/// <param name="allowSpaces">true to allow spaces</param>
		/// <returns></returns>
		public static string Escape(string? id, bool allowSpaces) => Escape(id, MAX_IDENTIFIER_LENGTH, allowSpaces);

		/// <summary>
		/// Escapes an identifier
		/// </summary>
		/// <param name="id">Identifier</param>
		/// <param name="maxLength">Max length</param>
		/// <param name="allowSpaces">true to allow spaces</param>
		/// <returns></returns>
		public static string Escape(string? id, int maxLength, bool allowSpaces) {
			if (string2.IsNullOrEmpty(id))
				return EMPTY_NAME;

			// Common case is a valid string
			int i = 0;
			if (id.Length <= maxLength) {
				for (; ; i++) {
					if (i >= id.Length)
						return id;
					if (!IsValidChar(id[i], allowSpaces))
						break;
				}
			}

			// Here if obfuscated or weird string
			if (ReadableObfuscatedNames && IsObfuscatedName(id))
				return GetReadableName(id);
			var sb = new StringBuilder(id.Length + 10);
			if (i != 0)
				sb.Append(id, 0, i);

			for (; i < id.Length; i++) {
				char c = id[i];
				if (!IsValidChar(c, allowSpaces)) {
					sb.Append(@"\u");
					sb.Append(((ushort)c).ToString("X4"));
				}
				else
					sb.Append(c);
				if (sb.Length >= maxLength)
					break;
			}

			if (sb.Length > maxLength) {
				sb.Length = maxLength;
				sb.Append('…');
			}

			return sb.ToString();
		}

		/// <summary>
		/// Returns true if <paramref name="id"/> looks like an obfuscated name: it has two or more invisible or
		/// unprintable characters (format characters such as <c>\u200B-\u200F</c>, <c>\u202A-\u202E</c>,
		/// <c>\u2060-\u206F</c>, control characters, separators, private use or unassigned characters,
		/// Hangul fillers), or consists only of them
		/// </summary>
		/// <param name="id">Identifier</param>
		/// <returns></returns>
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

		const string Consonants = "bdfghjklmnprstvz";
		const string Vowels = "aeiou";

		/// <summary>
		/// Returns a readable name for an obfuscated name, eg. <c>Zekomiravu</c>. The same name always gives the
		/// same result (it's made from a hash of the name), in every dnSpy view and every session.
		/// </summary>
		/// <param name="id">Identifier</param>
		/// <returns></returns>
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

		/// <summary>
		/// Replaces obfuscated names found in <paramref name="text"/> (eg. a type name, signature or path) with
		/// their readable names (see <see cref="GetReadableName(string)"/>)
		/// </summary>
		/// <param name="text">Text</param>
		/// <returns></returns>
		public static string MakeReadable(string? text) {
			if (text is null)
				return string.Empty;
			if (!ReadableObfuscatedNames)
				return text;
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

		// A character that can be part of a name in a type name or signature. ASCII control characters
		// (eg. new lines) separate names so multi-line text isn't treated as one name.
		static bool IsNamePart(char c) {
			if (c < 0x80)
				return c == '_' || char.IsLetterOrDigit(c);
			return true;
		}

		static bool IsValidChar(char c, bool allowSpaces) {
			if (0x21 <= c && c <= 0x7E)
				return true;
			if (c <= 0x20)
				return c == ' ' && allowSpaces;

			switch (char.GetUnicodeCategory(c)) {
			case UnicodeCategory.UppercaseLetter:
			case UnicodeCategory.LowercaseLetter:
			case UnicodeCategory.DecimalDigitNumber:
				return true;

			case UnicodeCategory.OtherLetter:
				// Don't allow Hangul Filler characters
				return c != 0x115F && c != 0x1160 && c != 0x3164 && c != 0xFFA0;

			case UnicodeCategory.TitlecaseLetter:
			case UnicodeCategory.ModifierLetter:
			case UnicodeCategory.NonSpacingMark:
			case UnicodeCategory.SpacingCombiningMark:
			case UnicodeCategory.EnclosingMark:
			case UnicodeCategory.LetterNumber:
			case UnicodeCategory.OtherNumber:
			case UnicodeCategory.SpaceSeparator:
			case UnicodeCategory.LineSeparator:
			case UnicodeCategory.ParagraphSeparator:
			case UnicodeCategory.Control:
			case UnicodeCategory.Format:
			case UnicodeCategory.Surrogate:
			case UnicodeCategory.PrivateUse:
			case UnicodeCategory.ConnectorPunctuation:
			case UnicodeCategory.DashPunctuation:
			case UnicodeCategory.OpenPunctuation:
			case UnicodeCategory.ClosePunctuation:
			case UnicodeCategory.InitialQuotePunctuation:
			case UnicodeCategory.FinalQuotePunctuation:
			case UnicodeCategory.OtherPunctuation:
			case UnicodeCategory.MathSymbol:
			case UnicodeCategory.CurrencySymbol:
			case UnicodeCategory.ModifierSymbol:
			case UnicodeCategory.OtherSymbol:
			case UnicodeCategory.OtherNotAssigned:
			default:
				return false;
			}
		}
	}
}
