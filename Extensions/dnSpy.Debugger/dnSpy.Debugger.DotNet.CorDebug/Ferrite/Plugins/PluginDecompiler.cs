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
using System.ComponentModel.Composition;
using System.Linq;
using dnlib.DotNet;
using dnSpy.Contracts.Debugger;
using dnSpy.Contracts.Debugger.DotNet.Metadata;
using dnSpy.Contracts.Decompiler;
using dnSpy.Contracts.Documents.Tabs;

namespace dnSpy.Debugger.DotNet.CorDebug.Ferrite.Plugins {
	/// <summary>
	/// Plugin code read from the loaded module, for plugins without a .cs file (eg. core plugins that come from
	/// Oxide extension DLLs). All methods must be called on the UI thread.
	/// </summary>
	[Export(typeof(PluginDecompiler))]
	sealed class PluginDecompiler {
		readonly Lazy<FerriteAgentService> service;
		readonly Lazy<DbgMetadataService> metadataService;
		readonly Lazy<IDecompilerService> decompilerService;
		readonly Lazy<IDocumentTabService> documentTabService;

		[ImportingConstructor]
		PluginDecompiler(Lazy<FerriteAgentService> service, Lazy<DbgMetadataService> metadataService, Lazy<IDecompilerService> decompilerService, Lazy<IDocumentTabService> documentTabService) {
			this.service = service;
			this.metadataService = metadataService;
			this.decompilerService = decompilerService;
			this.documentTabService = documentTabService;
		}

		/// <summary>The module with this MVID, loaded by the debugger (from disk, or from memory for Oxide's compiled plugins)</summary>
		public ModuleDef GetModule(string? mvid) {
			if (!Guid.TryParse(mvid, out var guid))
				throw new InvalidOperationException("The plugin's module isn't known");
			var process = service.Value.FindFerriteProcess() ?? throw new InvalidOperationException("Not debugging a Ferrite server");
			var module = FerriteAgentService.FindModuleByMvid(process, guid) ?? throw new InvalidOperationException("The plugin's module isn't loaded in the debugger yet");
			return metadataService.Value.TryGetMetadata(module) ?? throw new InvalidOperationException("Couldn't read the metadata of " + module.Name);
		}

		/// <summary>A method by metadata token, or a type by full name (reflection syntax, nested types use +)</summary>
		public IMemberDef Find(string? mvid, int token, string? typeName) {
			var module = GetModule(mvid);
			if (token != 0)
				return module.ResolveToken(token) as MethodDef ?? throw new InvalidOperationException($"Method 0x{token:X8} wasn't found in {module.Name}");
			if (typeName is null)
				throw new ArgumentNullException(nameof(typeName));
			return module.Find(typeName, isReflectionName: true) ?? module.Find(typeName, isReflectionName: false)
				?? module.GetTypes().FirstOrDefault(t => IdentifierEscaper.MakeReadable(t.ReflectionFullName) == typeName)
				?? throw new InvalidOperationException($"Type {IdentifierEscaper.MakeReadable(typeName)} wasn't found in {module.Name}");
		}

		/// <summary>Decompiles a method or type with dnSpy's current language (or <paramref name="language"/>)</summary>
		public string Decompile(IMemberDef member, string? language = null) {
			var decompiler = language is null ? decompilerService.Value.Decompiler :
				decompilerService.Value.AllDecompilers.FirstOrDefault(d => d.UniqueNameUI.Equals(language, StringComparison.OrdinalIgnoreCase) || d.GenericNameUI.Equals(language, StringComparison.OrdinalIgnoreCase))
				?? throw new ArgumentException("Unknown language. Available: " + string.Join(", ", decompilerService.Value.AllDecompilers.Select(d => d.UniqueNameUI)));
			var output = new StringBuilderDecompilerOutput();
			var ctx = new DecompilationContext();
			switch (member) {
			case MethodDef m:
				decompiler.Decompile(m, output, ctx);
				break;
			case TypeDef t:
				decompiler.Decompile(t, output, ctx);
				break;
			default:
				throw new ArgumentException("Only methods and types can be decompiled here");
			}
			return output.ToString();
		}

		/// <summary>Decompiles all top-level types of a module (eg. a Harmony mod's patch classes)</summary>
		public string DecompileAllTypes(ModuleDef module, string? language = null) {
			var sb = new System.Text.StringBuilder();
			foreach (var t in module.Types) {
				if (t.IsGlobalModuleType || t.CustomAttributes.IsDefined("System.Runtime.CompilerServices.CompilerGeneratedAttribute"))
					continue;
				sb.Append(Decompile(t, language));
				sb.AppendLine();
			}
			return sb.ToString();
		}

		/// <summary>Shows the member in dnSpy's code view, where breakpoints can be set (F9) and the code browsed</summary>
		public void GoTo(IMemberDef member) => documentTabService.Value.FollowReference(member);
	}
}
