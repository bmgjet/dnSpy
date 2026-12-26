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
using System.Reflection;
using System.Threading;

namespace dnSpy.FerriteAgent {
	/// <summary>
	/// Runs code on the game's main thread with Ferrite.Host.MainThread.Post, which runs queued work once per
	/// frame (work posted while it runs waits for the next frame). Game state is read and changed there so the
	/// agent never races the game.
	/// </summary>
	static class GameThread {
		static Action<Action>? post;
		static Func<bool>? isMainThread;
		static bool initialized;

		static void Initialize() {
			if (initialized)
				return;
			initialized = true;
			var type = Reflect.FindType("Ferrite.Host.MainThread");
			var postMethod = type?.GetMethod("Post", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Action) }, null);
			if (postMethod is not null)
				post = (Action<Action>)Delegate.CreateDelegate(typeof(Action<Action>), postMethod);
			var isMain = type?.GetProperty("IsMainThread", BindingFlags.Public | BindingFlags.Static)?.GetGetMethod();
			if (isMain is not null)
				isMainThread = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), isMain);
		}

		public static bool Available {
			get {
				Initialize();
				return post is not null;
			}
		}

		public static void Post(Action action) {
			Initialize();
			if (post is null)
				throw new AgentException("Ferrite.Host.MainThread wasn't found: is this a Ferrite server?");
			post(action);
		}

		/// <summary>
		/// Runs <paramref name="func"/> on the main thread and waits for it. Throws if it doesn't run in time,
		/// eg. because the process is paused in the debugger or the server is loading.
		/// </summary>
		public static T Invoke<T>(Func<T> func, int timeoutMs = 3000) {
			Initialize();
			if (post is null || isMainThread?.Invoke() == true)
				return func();
			T result = default!;
			Exception? error = null;
			using var done = new ManualResetEventSlim(false);
			int state = 0;	// 0 = waiting, 1 = running/ran, 2 = abandoned
			post(() => {
				if (Interlocked.CompareExchange(ref state, 1, 0) != 0)
					return;
				try {
					result = func();
				}
				catch (Exception ex) {
					error = ex;
				}
				finally {
					try { done.Set(); } catch (ObjectDisposedException) { }
				}
			});
			if (!done.Wait(timeoutMs)) {
				if (Interlocked.CompareExchange(ref state, 2, 0) == 0)
					throw new AgentException($"The game's main thread didn't run the request within {timeoutMs} ms (server paused, loading or busy)");
				done.Wait();
			}
			if (error is not null) {
				if (error is AgentException)
					throw error;
				throw new AgentException(error.GetType().Name + ": " + error.Message);
			}
			return result;
		}
	}
}
