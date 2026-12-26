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
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace dnSpy.Debugger.DotNet.CorDebug.Mcp {
	/// <summary>
	/// Model Context Protocol server, "Streamable HTTP" transport: JSON-RPC messages are POSTed to /mcp and
	/// answered with application/json. Listens on 127.0.0.1 only. GET (server-sent events) isn't offered.
	/// </summary>
	sealed class McpHttpServer : IDisposable {
		public const string ProtocolVersion = "2025-06-18";
		readonly McpTools tools;
		readonly TcpListener listener;
		readonly string sessionId = Guid.NewGuid().ToString("N");
		volatile bool disposed;

		public int Port { get; }

		public McpHttpServer(McpTools tools, int port) {
			this.tools = tools;
			Port = port;
			listener = new TcpListener(IPAddress.Loopback, port);
		}

		public void Start() {
			listener.Start();
			new Thread(AcceptLoop) { IsBackground = true, Name = "dnSpy MCP server" }.Start();
		}

		void AcceptLoop() {
			while (!disposed) {
				TcpClient client;
				try {
					client = listener.AcceptTcpClient();
				}
				catch {
					if (disposed)
						return;
					Thread.Sleep(200);
					continue;
				}
				new Thread(() => Serve(client)) { IsBackground = true, Name = "dnSpy MCP request" }.Start();
			}
		}

		void Serve(TcpClient client) {
			using (client) {
				try {
					client.ReceiveTimeout = 120000;
					var stream = client.GetStream();
					for (;;) {
						var request = ReadRequest(stream);
						if (request is null)
							return;
						bool keepAlive = Handle(stream, request);
						if (!keepAlive)
							return;
					}
				}
				catch (IOException) {
				}
				catch (ObjectDisposedException) {
				}
			}
		}

		sealed class HttpRequest {
			public string Method = "";
			public string Path = "";
			public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			public byte[] Body = Array.Empty<byte>();
		}

		static string? ReadLine(Stream stream) {
			var bytes = new List<byte>();
			for (;;) {
				int b = stream.ReadByte();
				if (b < 0)
					return bytes.Count == 0 ? null : Encoding.ASCII.GetString(bytes.ToArray());
				if (b == '\n')
					break;
				if (b != '\r')
					bytes.Add((byte)b);
				if (bytes.Count > 65536)
					throw new IOException("Header line too long");
			}
			return Encoding.ASCII.GetString(bytes.ToArray());
		}

		static HttpRequest? ReadRequest(Stream stream) {
			var line = ReadLine(stream);
			if (line is null)
				return null;
			var parts = line.Split(' ');
			if (parts.Length < 2)
				return null;
			var request = new HttpRequest { Method = parts[0], Path = parts[1] };
			for (;;) {
				var header = ReadLine(stream);
				if (header is null || header.Length == 0)
					break;
				int colon = header.IndexOf(':');
				if (colon > 0)
					request.Headers[header.Substring(0, colon).Trim()] = header.Substring(colon + 1).Trim();
			}
			if (request.Headers.TryGetValue("Content-Length", out var lenText) && int.TryParse(lenText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int len) && len > 0) {
				if (len > 64 * 1024 * 1024)
					throw new IOException("Body too large");
				var body = new byte[len];
				int read = 0;
				while (read < len) {
					int n = stream.Read(body, read, len - read);
					if (n <= 0)
						throw new IOException("Connection closed");
					read += n;
				}
				request.Body = body;
			}
			return request;
		}

		static void Write(Stream stream, int status, string reason, string? contentType, string body, IDictionary<string, string>? headers = null, bool keepAlive = true) {
			var bytes = Encoding.UTF8.GetBytes(body);
			var sb = new StringBuilder();
			sb.Append("HTTP/1.1 ").Append(status.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(reason).Append("\r\n");
			if (contentType is not null)
				sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
			sb.Append("Content-Length: ").Append(bytes.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
			sb.Append("Cache-Control: no-store\r\n");
			sb.Append(keepAlive ? "Connection: keep-alive\r\n" : "Connection: close\r\n");
			if (headers is not null) {
				foreach (var kv in headers)
					sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
			}
			sb.Append("\r\n");
			var head = Encoding.ASCII.GetBytes(sb.ToString());
			stream.Write(head, 0, head.Length);
			stream.Write(bytes, 0, bytes.Length);
			stream.Flush();
		}

		bool Handle(Stream stream, HttpRequest request) {
			bool keepAlive = !(request.Headers.TryGetValue("Connection", out var conn) && conn.Equals("close", StringComparison.OrdinalIgnoreCase));
			// DNS rebinding protection: only accept requests addressed to this machine
			if (request.Headers.TryGetValue("Origin", out var origin) && !IsLocalOrigin(origin)) {
				Write(stream, 403, "Forbidden", "text/plain", "Forbidden origin", keepAlive: false);
				return false;
			}
			var path = request.Path.Split('?')[0];
			if (path != "/mcp" && path != "/") {
				Write(stream, 404, "Not Found", "text/plain", "dnSpy MCP server: use /mcp", keepAlive: keepAlive);
				return keepAlive;
			}
			switch (request.Method) {
			case "POST":
				break;
			case "GET":
				// No server-initiated messages
				Write(stream, 405, "Method Not Allowed", "text/plain", "", new Dictionary<string, string> { ["Allow"] = "POST, DELETE" }, keepAlive);
				return keepAlive;
			case "DELETE":
				Write(stream, 200, "OK", null, "", keepAlive: keepAlive);
				return keepAlive;
			case "OPTIONS":
				Write(stream, 204, "No Content", null, "", new Dictionary<string, string> { ["Allow"] = "POST, DELETE" }, keepAlive);
				return keepAlive;
			default:
				Write(stream, 405, "Method Not Allowed", "text/plain", "", keepAlive: keepAlive);
				return keepAlive;
			}

			JToken message;
			try {
				message = JToken.Parse(Encoding.UTF8.GetString(request.Body));
			}
			catch (JsonException ex) {
				Write(stream, 400, "Bad Request", "application/json", Error(null, -32700, "Parse error: " + ex.Message).ToString(Formatting.None), keepAlive: keepAlive);
				return keepAlive;
			}

			var headers = new Dictionary<string, string> { ["Mcp-Session-Id"] = sessionId };
			if (message is JArray batch) {
				var responses = new JArray();
				foreach (var m in batch) {
					var r = HandleMessage(m as JObject);
					if (r is not null)
						responses.Add(r);
				}
				if (responses.Count == 0)
					Write(stream, 202, "Accepted", null, "", headers, keepAlive);
				else
					Write(stream, 200, "OK", "application/json", responses.ToString(Formatting.None), headers, keepAlive);
			}
			else {
				var r = HandleMessage(message as JObject);
				if (r is null)
					Write(stream, 202, "Accepted", null, "", headers, keepAlive);
				else
					Write(stream, 200, "OK", "application/json", r.ToString(Formatting.None), headers, keepAlive);
			}
			return keepAlive;
		}

		static bool IsLocalOrigin(string origin) {
			if (origin == "null")
				return true;
			if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
				return false;
			return uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
		}

		static JObject Error(JToken? id, int code, string message) =>
			new JObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JObject { ["code"] = code, ["message"] = message } };

		static JObject Result(JToken? id, JToken result) =>
			new JObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result };

		JObject? HandleMessage(JObject? message) {
			if (message is null)
				return Error(null, -32600, "Invalid request");
			var id = message["id"];
			var method = message.Value<string>("method");
			bool isNotification = id is null || id.Type == JTokenType.Null;
			if (method is null)
				return isNotification ? null : Error(id, -32600, "Invalid request: no method");
			try {
				switch (method) {
				case "initialize": {
					var requested = message["params"]?.Value<string>("protocolVersion");
					return Result(id, new JObject {
						["protocolVersion"] = requested ?? ProtocolVersion,
						["capabilities"] = new JObject { ["tools"] = new JObject { ["listChanged"] = false } },
						["serverInfo"] = new JObject { ["name"] = "dnspy", ["title"] = "dnSpy", ["version"] = typeof(McpHttpServer).Assembly.GetName().Version?.ToString() },
						["instructions"] = McpTools.Instructions,
					});
				}
				case "ping":
					return Result(id, new JObject());
				case "tools/list":
					return Result(id, new JObject { ["tools"] = tools.GetToolList() });
				case "tools/call": {
					var p = message["params"] as JObject ?? new JObject();
					var name = p.Value<string>("name") ?? "";
					var args = p["arguments"] as JObject ?? new JObject();
					return Result(id, tools.Call(name, args));
				}
				default:
					if (method.StartsWith("notifications/", StringComparison.Ordinal) || isNotification)
						return null;
					return Error(id, -32601, "Method not found: " + method);
				}
			}
			catch (Exception ex) {
				return isNotification ? null : Error(id, -32603, ex.Message);
			}
		}

		public void Dispose() {
			disposed = true;
			try { listener.Stop(); } catch { }
		}
	}
}
