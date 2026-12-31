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
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using dnSpy.Contracts.Controls;

namespace dnSpy.Debugger.DotNet.CorDebug.Ferrite.Plugins {
	/// <summary>
	/// Shows decompiled plugin code (read-only), for plugins that have no .cs file, eg. core plugins from
	/// Oxide extension DLLs
	/// </summary>
	sealed class DecompiledCodeWindow : WindowBase {
		public DecompiledCodeWindow(string title, string header, string code, Action? goToCode) {
			SetResourceReference(StyleProperty, "DialogWindowStyle");
			ResizeMode = ResizeMode.CanResizeWithGrip;
			Title = title;
			Width = 900;
			Height = 650;
			WindowStartupLocation = WindowStartupLocation.CenterOwner;

			var top = new TextBlock { Text = header, Margin = new Thickness(6, 4, 6, 4), TextWrapping = TextWrapping.Wrap };
			var editor = new TextBox {
				Text = code, IsReadOnly = true, AcceptsReturn = true, AcceptsTab = true, FontFamily = new FontFamily("Consolas"), FontSize = 13,
				HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.NoWrap,
				VerticalAlignment = VerticalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Top,
			};
			var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
			if (goToCode is not null) {
				var go = new Button { Content = "Go to code", Margin = new Thickness(4), Padding = new Thickness(8, 2, 8, 2), ToolTip = "Show it in dnSpy's code view, where you can set breakpoints (F9) and browse the code" };
				go.Click += (s, e) => goToCode();
				buttons.Children.Add(go);
			}
			var close = new Button { Content = "Close", Margin = new Thickness(4), Padding = new Thickness(8, 2, 8, 2), IsCancel = true };
			close.Click += (s, e) => Close();
			buttons.Children.Add(close);

			var root = new DockPanel { Margin = new Thickness(4) };
			DockPanel.SetDock(top, Dock.Top);
			DockPanel.SetDock(buttons, Dock.Bottom);
			root.Children.Add(top);
			root.Children.Add(buttons);
			root.Children.Add(editor);
			Content = root;
		}
	}
}
