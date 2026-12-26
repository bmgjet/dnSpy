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
using System.ComponentModel;
using System.ComponentModel.Composition;
using System.Diagnostics;
using dnSpy.Contracts.Debugger;
using dnSpy.Contracts.Extension;

namespace dnSpy.Debugger.DotNet.CorDebug.Mcp {
	/// <summary>
	/// Starts the MCP server when dnSpy starts, and restarts or stops it when its settings change
	/// </summary>
	[ExportAutoLoaded]
	sealed class McpServerHost : IAutoLoaded {
		readonly DebuggerSettings settings;
		readonly Lazy<McpTools> tools;
		McpHttpServer? server;

		public static string? LastError { get; private set; }
		public static int? RunningPort { get; private set; }

		[ImportingConstructor]
		McpServerHost(DebuggerSettings settings, Lazy<McpTools> tools) {
			this.settings = settings;
			this.tools = tools;
			settings.PropertyChanged += Settings_PropertyChanged;
			Update();
		}

		void Settings_PropertyChanged(object? sender, PropertyChangedEventArgs e) {
			if (e.PropertyName == nameof(DebuggerSettings.EnableMcpServer) || e.PropertyName == nameof(DebuggerSettings.McpServerPort))
				Update();
		}

		void Update() {
			server?.Dispose();
			server = null;
			RunningPort = null;
			if (!settings.EnableMcpServer)
				return;
			try {
				var s = new McpHttpServer(tools.Value, settings.McpServerPort);
				s.Start();
				server = s;
				RunningPort = s.Port;
				LastError = null;
			}
			catch (Exception ex) {
				// Eg. the port is in use (another dnSpy is running)
				LastError = $"MCP server couldn't listen on 127.0.0.1:{settings.McpServerPort}: {ex.Message}";
				Debug.WriteLine(LastError);
			}
		}
	}
}
