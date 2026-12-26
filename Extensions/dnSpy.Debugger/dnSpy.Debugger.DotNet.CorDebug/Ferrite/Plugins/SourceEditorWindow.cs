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
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using dnSpy.Contracts.App;
using dnSpy.Contracts.Controls;
using Newtonsoft.Json.Linq;

namespace dnSpy.Debugger.DotNet.CorDebug.Ferrite.Plugins {
	/// <summary>
	/// Edits a plugin method (or the whole file) in the plugin's .cs file. On save Oxide recompiles and
	/// reloads the plugin (its file watcher, or an explicit reload if the plugin didn't change in time).
	/// </summary>
	sealed class SourceEditorWindow : WindowBase {
		readonly FerriteAgentService service;
		readonly string plugin;
		readonly string file;
		readonly string? declaringType, methodName, signature;
		readonly string? startMvid;
		readonly TextBox editor = new TextBox {
			AcceptsReturn = true, AcceptsTab = true, FontFamily = new FontFamily("Consolas"), FontSize = 13,
			HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.NoWrap,
			// dnSpy's TextBox style centers it vertically; fill the window instead
			VerticalAlignment = VerticalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Top,
		};
		readonly TextBlock status = new TextBlock { Margin = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };

		public SourceEditorWindow(FerriteAgentService service, string plugin, string file, string? declaringType, string? methodName, string? signature, string? mvid) {
			this.service = service;
			this.plugin = plugin;
			this.file = file;
			this.declaringType = declaringType;
			this.methodName = methodName;
			this.signature = signature;
			startMvid = mvid;
			Title = methodName is null ? $"{plugin}: {System.IO.Path.GetFileName(file)}" : $"{plugin}: {signature}";
			// dnSpy's themed dialog look (dark/light/blue), like the other dnSpy windows
			SetResourceReference(StyleProperty, "DialogWindowStyle");
			ResizeMode = ResizeMode.CanResizeWithGrip;
			Width = 900;
			Height = 650;
			WindowStartupLocation = WindowStartupLocation.CenterOwner;

			var top = new TextBlock { Text = file, Margin = new Thickness(6, 4, 6, 4), TextTrimming = TextTrimming.CharacterEllipsis };
			var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
			var save = new Button { Content = "Save & reload", Margin = new Thickness(4), Padding = new Thickness(8, 2, 8, 2), ToolTip = "Write the change to the .cs file; Oxide recompiles and reloads the plugin" };
			var close = new Button { Content = "Close", Margin = new Thickness(4), Padding = new Thickness(8, 2, 8, 2), IsCancel = true };
			save.Click += (s, e) => Save();
			close.Click += (s, e) => Close();
			buttons.Children.Add(save);
			buttons.Children.Add(close);
			var bottom = new DockPanel();
			DockPanel.SetDock(buttons, Dock.Right);
			bottom.Children.Add(buttons);
			bottom.Children.Add(status);

			var root = new DockPanel { Margin = new Thickness(4) };
			DockPanel.SetDock(top, Dock.Top);
			DockPanel.SetDock(bottom, Dock.Bottom);
			root.Children.Add(top);
			root.Children.Add(bottom);
			root.Children.Add(editor);
			Content = root;
			Load();
		}

		void Load() {
			try {
				var text = PluginSource.ReadAllText(file, out _);
				if (methodName is null) {
					editor.Text = text;
					return;
				}
				var span = PluginSource.FindMethod(text, declaringType!, methodName, signature!);
				if (span is null) {
					status.Text = "The method wasn't found in the source (it may be compiler-generated). Showing the whole file.";
					editor.Text = text;
					return;
				}
				editor.Text = TrimBlankLines(text.Substring(span.Value.Start, span.Value.Length));
			}
			catch (Exception ex) {
				status.Text = ex.Message;
			}
		}

		// Drops whitespace-only lines before and after the declaration, keeping its indentation
		static string TrimBlankLines(string s) {
			var lines = s.Replace("\r\n", "\n").Split('\n').ToList();
			while (lines.Count > 0 && lines[0].Trim().Length == 0)
				lines.RemoveAt(0);
			while (lines.Count > 0 && lines[lines.Count - 1].Trim().Length == 0)
				lines.RemoveAt(lines.Count - 1);
			return string.Join("\r\n", lines);
		}

		void Save() {
			string newText;
			System.Text.Encoding encoding;
			try {
				var text = PluginSource.ReadAllText(file, out encoding);
				var span = methodName is null ? null : PluginSource.FindMethod(text, declaringType!, methodName, signature!);
				if (methodName is not null && span is not null) {
					var original = text.Substring(span.Value.Start, span.Value.Length);
					// Keep the original leading/trailing line breaks around the declaration
					// (the whitespace-only lines TrimBlankLines() removed when loading)
					int first = original.Length - original.TrimStart().Length;
					int lead = first == original.Length ? 0 : original.LastIndexOf('\n', Math.Max(0, first - 1), first) + 1;
					int lastNl = original.IndexOf('\n', original.TrimEnd().Length);
					int trail = lastNl < 0 ? 0 : original.Length - (lastNl > 0 && original[lastNl - 1] == '\r' ? lastNl - 1 : lastNl);
					newText = text.Substring(0, span.Value.Start) + original.Substring(0, lead) + editor.Text + original.Substring(original.Length - trail) + text.Substring(span.Value.End);
				}
				else
					newText = editor.Text;
			}
			catch (Exception ex) {
				status.Text = ex.Message;
				return;
			}

			var errors = PluginSource.GetSyntaxErrors(newText);
			if (errors.Length > 0) {
				var msg = "The file has syntax errors and won't compile:\n\n" + string.Join("\n", errors.Take(10)) + "\n\nSave anyway?";
				if (MsgBox.Instance.Show(msg, MsgBoxButton.Yes | MsgBoxButton.No, this) != MsgBoxButton.Yes)
					return;
			}
			try {
				PluginSource.WriteAllText(file, newText, encoding);
			}
			catch (Exception ex) {
				status.Text = "Couldn't write the file: " + ex.Message;
				return;
			}
			status.Text = "Saved. Waiting for Oxide to recompile and reload the plugin...";
			Task.Run(() => WaitForReload()).ContinueWith(t => Dispatcher.BeginInvoke(new Action(() => status.Text = t.IsFaulted ? (t.Exception?.InnerException ?? t.Exception)?.Message : t.Result)));
		}

		string WaitForReload() {
			string? Mvid() {
				try {
					var list = service.Call("plugins", new JObject { ["includeCore"] = false }) as JArray;
					return list?.OfType<JObject>().FirstOrDefault(p => StringComparer.OrdinalIgnoreCase.Equals(p.Value<string>("name"), plugin))?.Value<string>("mvid");
				}
				catch {
					return null;
				}
			}
			// Oxide's plugin watcher usually picks the change up within a second or two
			for (int i = 0; i < 16; i++) {
				Thread.Sleep(500);
				var mvid = Mvid();
				if (mvid is not null && mvid != startMvid)
					return "Reloaded: the plugin is running the new code.";
			}
			service.Call("reload", new JObject { ["plugin"] = plugin }, 15000);
			for (int i = 0; i < 20; i++) {
				Thread.Sleep(500);
				var mvid = Mvid();
				if (mvid is not null && mvid != startMvid)
					return "Reloaded: the plugin is running the new code.";
			}
			return "Saved, but the plugin wasn't reloaded with new code. Check the server log or oxide/logs for compile errors.";
		}
	}
}
