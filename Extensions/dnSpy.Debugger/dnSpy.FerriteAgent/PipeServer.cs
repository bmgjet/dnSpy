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
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace dnSpy.FerriteAgent {
	/// <summary>
	/// Line based JSON protocol. Request: <c>{"id":1,"cmd":"plugins","args":{...}}</c>,
	/// response: <c>{"id":1,"ok":true,"result":...}</c> or <c>{"id":1,"ok":false,"error":"..."}</c>.
	/// </summary>
	sealed class PipeServer {
		readonly string pipeName;
		readonly Agent agent;

		public PipeServer(string pipeName, Agent agent) {
			this.pipeName = pipeName;
			this.agent = agent;
		}

		public void Start() {
			var thread = new Thread(AcceptLoop) { IsBackground = true, Name = "dnSpy agent pipe" };
			thread.Start();
		}

		void AcceptLoop() {
			for (;;) {
				NamedPipeServerStream? pipe = null;
				try {
					pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 8, PipeTransmissionMode.Byte, PipeOptions.None);
					pipe.WaitForConnection();
					var p = pipe;
					pipe = null;
					new Thread(() => Serve(p)) { IsBackground = true, Name = "dnSpy agent client" }.Start();
				}
				catch {
					pipe?.Dispose();
					Thread.Sleep(500);
				}
			}
		}

		void Serve(NamedPipeServerStream pipe) {
			using (pipe)
			using (var reader = new StreamReader(pipe, new UTF8Encoding(false)))
			using (var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" }) {
				try {
					for (;;) {
						var line = reader.ReadLine();
						if (line is null)
							break;
						if (line.Length == 0)
							continue;
						writer.WriteLine(Handle(line));
					}
				}
				catch (IOException) {
				}
				catch (ObjectDisposedException) {
				}
			}
		}

		string Handle(string line) {
			JsonNode? id = null;
			try {
				var request = JsonNode.Parse(line) as JsonObject ?? throw new AgentException("Request must be a JSON object");
				id = request["id"]?.DeepClone();
				var cmd = (string?)request["cmd"] ?? throw new AgentException("Missing 'cmd'");
				var args = request["args"] as JsonObject ?? new JsonObject();
				var result = agent.Execute(cmd, args);
				return new JsonObject { ["id"] = id, ["ok"] = true, ["result"] = result }.ToJsonString();
			}
			catch (Exception ex) {
				var msg = ex is AgentException ? ex.Message : ex.GetType().Name + ": " + ex.Message;
				return new JsonObject { ["id"] = id, ["ok"] = false, ["error"] = msg }.ToJsonString();
			}
		}
	}

	sealed class AgentException : Exception {
		public AgentException(string message) : base(message) { }
	}
}
