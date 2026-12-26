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
using System.Diagnostics;
using System.Threading;

namespace dnSpy.FerriteAgent {
	/// <summary>
	/// Entry point. dnSpy loads this assembly into the server with a func-eval and calls <see cref="Start"/>,
	/// which starts a named pipe server (<c>dnSpyFerriteAgent_&lt;pid&gt;</c>) on a background thread.
	/// </summary>
	public static class AgentEntry {
		public const int ProtocolVersion = 1;
		static int started;
		static PipeServer? server;

		public static string PipeName => "dnSpyFerriteAgent_" + Environment.ProcessId.ToString();

		/// <summary>
		/// Starts the agent. Safe to call more than once. Returns the pipe name.
		/// </summary>
		public static string Start() {
			if (Interlocked.Exchange(ref started, 1) == 0) {
				server = new PipeServer(PipeName, new Agent());
				server.Start();
				Trace.WriteLine("[dnSpy agent] listening on pipe " + PipeName);
			}
			return PipeName;
		}
	}
}
