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
using System.IO.Pipes;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace dnSpy.Debugger.DotNet.CorDebug.Ferrite.Plugins {
	sealed class FerriteAgentException : Exception {
		public FerriteAgentException(string message) : base(message) { }
	}

	/// <summary>
	/// Connection to the agent's named pipe (see dnSpy.FerriteAgent). One request at a time.
	/// </summary>
	sealed class FerriteAgentClient : IDisposable {
		public int ProcessId { get; }
		public bool IsConnected => pipe.IsConnected && !disposed;

		readonly NamedPipeClientStream pipe;
		readonly StreamReader reader;
		readonly StreamWriter writer;
		readonly object lockObj = new object();
		int nextId;
		bool disposed;

		public static string GetPipeName(int pid) => "dnSpyFerriteAgent_" + pid.ToString();

		FerriteAgentClient(int pid, NamedPipeClientStream pipe) {
			ProcessId = pid;
			this.pipe = pipe;
			reader = new StreamReader(pipe, new UTF8Encoding(false));
			writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
		}

		public static FerriteAgentClient? TryConnect(int pid, int timeoutMs) {
			var pipe = new NamedPipeClientStream(".", GetPipeName(pid), PipeDirection.InOut, PipeOptions.Asynchronous);
			try {
				pipe.Connect(timeoutMs);
				return new FerriteAgentClient(pid, pipe);
			}
			catch {
				pipe.Dispose();
				return null;
			}
		}

		/// <summary>
		/// Sends a request and returns its result. Throws <see cref="FerriteAgentException"/> if the agent
		/// reports an error, or if it doesn't answer in time (the connection is then closed: it's out of sync).
		/// </summary>
		public JToken? Request(string cmd, JObject? args = null, int timeoutMs = 6000) {
			lock (lockObj) {
				if (disposed)
					throw new FerriteAgentException("Not connected to the agent");
				int id = ++nextId;
				var request = new JObject { ["id"] = id, ["cmd"] = cmd, ["args"] = args ?? new JObject() };
				string? line;
				try {
					writer.WriteLine(request.ToString(Formatting.None));
					var task = reader.ReadLineAsync();
					if (!task.Wait(timeoutMs)) {
						Dispose();
						throw new FerriteAgentException("The agent didn't answer in time (is the process paused?)");
					}
					line = task.Result;
				}
				catch (FerriteAgentException) {
					throw;
				}
				catch (Exception ex) {
					Dispose();
					throw new FerriteAgentException("Lost the connection to the agent: " + (ex.InnerException ?? ex).Message);
				}
				if (line is null) {
					Dispose();
					throw new FerriteAgentException("The agent closed the connection");
				}
				var response = JObject.Parse(line);
				if (response.Value<bool?>("ok") != true)
					throw new FerriteAgentException(response.Value<string>("error") ?? "Unknown agent error");
				return response["result"];
			}
		}

		public Task<JToken?> RequestAsync(string cmd, JObject? args = null, int timeoutMs = 6000) =>
			Task.Run(() => Request(cmd, args, timeoutMs));

		public void Dispose() {
			if (disposed)
				return;
			disposed = true;
			try { pipe.Dispose(); } catch { }
		}
	}
}
