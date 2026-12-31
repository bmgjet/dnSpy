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
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using dnSpy.Contracts.Decompiler;
using Newtonsoft.Json.Linq;

namespace dnSpy.Debugger.DotNet.CorDebug.Ferrite.Plugins {
	/// <summary>
	/// Plugins window: a tree of the server's Oxide plugins (and players, watches) on the left; their values,
	/// methods, search results and details on the right. Values refresh on a timer; only changed cells update.
	/// </summary>
	sealed class PluginsControl : UserControl {
		static readonly int[] intervals = { 1, 5, 10, 20, 60, 120, 500, 1000, 2000, 5000, 10000 };

		readonly FerriteAgentService service;
		readonly PluginDecompiler decompiler;
		readonly DispatcherTimer timer;
		readonly ObservableCollection<TreeNodeVM> roots = new ObservableCollection<TreeNodeVM>();
		readonly ObservableCollection<ValueRowVM> rows = new ObservableCollection<ValueRowVM>();
		readonly ObservableCollection<MethodRowVM> methods = new ObservableCollection<MethodRowVM>();
		readonly ObservableCollection<SearchRowVM> searchResults = new ObservableCollection<SearchRowVM>();
		readonly Dictionary<string, JObject> plugins = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
		readonly List<string> watches = new List<string>();
		readonly Stack<string> history = new Stack<string>();
		readonly TreeNodeVM pluginsGroup, harmonyGroup, globalsGroup, watchesGroup;

		readonly TextBlock statusText = new TextBlock { Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
		readonly ComboBox intervalBox = new ComboBox { Width = 90, Margin = new Thickness(2) };
		readonly CheckBox pausedBox = new CheckBox { Content = "Pause", Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
		readonly CheckBox propsBox = new CheckBox { Content = "Properties", IsChecked = true, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "Also read properties (runs their getters on the main thread)" };
		readonly CheckBox coreBox = new CheckBox { Content = "Core plugins", Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
		readonly TextBox pathBox = new TextBox { Margin = new Thickness(2), VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "Path of the value shown below. Edit it and press Enter.\nRoots: plugin:<name>, type:<full type name>, players, entities\nSegments: m:<member>, i:<index>, k:<key>, w:<member.path>=<value> (first item that matches), s: (statics)" };
		readonly TextBox filterBox = new TextBox { Margin = new Thickness(2), Width = 160, VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "Show only rows whose name or value contains this text" };
		readonly TextBox searchBox = new TextBox { Margin = new Thickness(2), Width = 200, VerticalContentAlignment = VerticalAlignment.Center };
		readonly ComboBox searchDepthBox = new ComboBox { Width = 60, Margin = new Thickness(2) };
		readonly CheckBox showGeneratedBox = new CheckBox { Content = "Show compiler-generated", Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
		readonly TextBox infoBox = new TextBox { IsReadOnly = true, FontFamily = new FontFamily("Consolas"), BorderThickness = new Thickness(0), TextWrapping = TextWrapping.Wrap };
		readonly TreeView tree = new TreeView();
		readonly ListView valuesList = new ListView();
		readonly ListView methodsList = new ListView();
		readonly ListView searchList = new ListView();
		readonly TabControl tabs = new TabControl();

		string currentPath = "";
		string? methodsPlugin;
		string? methodsMvid;
		bool busy;
		bool connecting;
		DateTime lastPluginsRefresh = DateTime.MinValue;
		bool isVisibleInUI;

		public PluginsControl(FerriteAgentService service, PluginDecompiler decompiler) {
			this.service = service;
			this.decompiler = decompiler;
			pluginsGroup = new TreeNodeVM("Plugins", "", false, isGroup: true) { IsExpanded = true };
			harmonyGroup = new TreeNodeVM("Harmony mods", "", false, isGroup: true) { IsExpanded = true };
			globalsGroup = new TreeNodeVM("Game", "", false, isGroup: true) { IsExpanded = true };
			watchesGroup = new TreeNodeVM("Watches", "", false, isGroup: true) { IsExpanded = true };
			roots.Add(pluginsGroup);
			roots.Add(harmonyGroup);
			roots.Add(globalsGroup);
			roots.Add(watchesGroup);
			AddNode(globalsGroup, new TreeNodeVM("Players (BasePlayer.activePlayerList)", "players", true));
			AddNode(globalsGroup, new TreeNodeVM("Entities (BaseNetworkable.serverEntities)", "entities", true));

			Content = BuildUI();

			foreach (var ms in intervals)
				intervalBox.Items.Add(ms >= 1000 ? (ms / 1000).ToString(CultureInfo.InvariantCulture) + " s" : ms.ToString(CultureInfo.InvariantCulture) + " ms");
			intervalBox.SelectedIndex = Array.IndexOf(intervals, 500);
			intervalBox.SelectionChanged += (s, e) => timer!.Interval = TimeSpan.FromMilliseconds(intervals[Math.Max(0, intervalBox.SelectedIndex)]);
			foreach (var d in new[] { 1, 2, 3, 4, 5, 6, 8 })
				searchDepthBox.Items.Add(d);
			searchDepthBox.SelectedItem = 4;

			timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
			timer.Tick += (s, e) => Refresh();
		}

		public void SetVisible(bool visible) {
			isVisibleInUI = visible;
			if (visible) {
				timer.Start();
				Refresh();
			}
			else
				timer.Stop();
		}

		// ---- UI ----

		UIElement BuildUI() {
			var toolbar = new DockPanel { LastChildFill = true, Margin = new Thickness(2) };
			var left = new StackPanel { Orientation = Orientation.Horizontal };
			left.Children.Add(new TextBlock { Text = "Refresh", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 4, 0) });
			left.Children.Add(intervalBox);
			left.Children.Add(pausedBox);
			left.Children.Add(propsBox);
			left.Children.Add(coreBox);
			left.Children.Add(MakeButton("Reconnect", (s, e) => ForceReconnect(), "Connect to the agent again, loading it into the server if needed"));
			DockPanel.SetDock(left, Dock.Left);
			toolbar.Children.Add(left);
			toolbar.Children.Add(statusText);

			tree.ItemsSource = roots;
			tree.SetResourceReference(BackgroundProperty, "TreeViewBackground");
			tree.SetResourceReference(ForegroundProperty, "GridViewListViewForeground");
			tree.BorderThickness = new Thickness(0);
			// The default selection colors are white/system blue, unreadable with the dark theme's light text
			var selected = new SolidColorBrush(Color.FromRgb(0x33, 0x66, 0x99));
			tree.Resources[SystemColors.HighlightBrushKey] = selected;
			tree.Resources[SystemColors.InactiveSelectionHighlightBrushKey] = new SolidColorBrush(Color.FromRgb(0x3F, 0x3F, 0x46));
			tree.Resources[SystemColors.HighlightTextBrushKey] = Brushes.White;
			tree.Resources[SystemColors.InactiveSelectionHighlightTextBrushKey] = Brushes.White;
			tree.ItemTemplate = (HierarchicalDataTemplate)XamlReader.Parse(
				"<HierarchicalDataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' ItemsSource='{Binding Children}'>" +
				"<TextBlock Text='{Binding Header}' Foreground='{Binding Foreground, RelativeSource={RelativeSource AncestorType=TreeView}}'/></HierarchicalDataTemplate>");
			var itemStyle = new Style(typeof(TreeViewItem));
			itemStyle.Setters.Add(new Setter(TreeViewItem.IsExpandedProperty, new System.Windows.Data.Binding("IsExpanded") { Mode = System.Windows.Data.BindingMode.TwoWay }));
			itemStyle.Setters.Add(new Setter(TreeViewItem.IsSelectedProperty, new System.Windows.Data.Binding("IsSelected") { Mode = System.Windows.Data.BindingMode.TwoWay }));
			tree.ItemContainerStyle = itemStyle;
			tree.SelectedItemChanged += (s, e) => {
				if (e.NewValue is TreeNodeVM node && !node.IsGroup && node.Path.Length > 0)
					Navigate(node.Path, addHistory: true);
			};
			tree.ContextMenu = new ContextMenu();
			tree.ContextMenu.Items.Add(MakeMenuItem("Remove watch", (s, e) => {
				if (tree.SelectedItem is TreeNodeVM n && watches.Remove(n.Path)) {
					watchesGroup.Children.Remove(n);
				}
			}));

			// Values tab
			var valuesPanel = new DockPanel();
			var pathBar = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
			var pathButtons = new StackPanel { Orientation = Orientation.Horizontal };
			pathButtons.Children.Add(MakeButton("Back", (s, e) => GoBack(), "Go back"));
			pathButtons.Children.Add(MakeButton("Up", (s, e) => GoUp(), "Go to the parent"));
			pathButtons.Children.Add(MakeButton("Watch", (s, e) => AddWatch(currentPath), "Add this path to the Watches in the tree"));
			pathButtons.Children.Add(MakeButton("Follow by...", (s, e) => FollowBy(), "Replace the index or key of this item with a filter on one of its members (eg. userID), so the view keeps showing the same player even if it reconnects or the list changes"));
			pathButtons.Children.Add(new TextBlock { Text = "Filter", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 2, 0) });
			pathButtons.Children.Add(filterBox);
			DockPanel.SetDock(pathButtons, Dock.Right);
			pathBar.Children.Add(pathButtons);
			pathBar.Children.Add(pathBox);
			pathBox.KeyDown += (s, e) => {
				if (e.Key == Key.Enter) {
					Navigate(pathBox.Text.Trim(), addHistory: true);
					e.Handled = true;
				}
			};
			filterBox.TextChanged += (s, e) => ApplyFilter();
			DockPanel.SetDock(pathBar, Dock.Top);
			valuesPanel.Children.Add(pathBar);
			valuesList.ItemsSource = rows;
			valuesList.View = MakeValuesView();
			valuesList.MouseDoubleClick += (s, e) => {
				if (valuesList.SelectedItem is ValueRowVM row && row.HasChildren && row.Path is not null && !(e.OriginalSource is DependencyObject d && FindParent<TextBox>(d) is TextBox tb && !tb.IsReadOnly))
					Navigate(row.Path, addHistory: true);
			};
			valuesList.AddHandler(KeyDownEvent, new KeyEventHandler(ValueCell_KeyDown), true);
			valuesList.AddHandler(GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(ValueCell_GotFocus), true);
			valuesList.AddHandler(LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(ValueCell_LostFocus), true);
			valuesList.ContextMenu = new ContextMenu();
			valuesList.ContextMenu.Items.Add(MakeMenuItem("Open", (s, e) => { if (valuesList.SelectedItem is ValueRowVM r && r.Path is not null && r.HasChildren) Navigate(r.Path, true); }));
			valuesList.ContextMenu.Items.Add(MakeMenuItem("Copy path", (s, e) => { if (valuesList.SelectedItem is ValueRowVM r && r.Path is not null) Clipboard.SetText(r.Path); }));
			valuesList.ContextMenu.Items.Add(MakeMenuItem("Copy value", (s, e) => { if (valuesList.SelectedItem is ValueRowVM r) Clipboard.SetText(r.ServerText); }));
			valuesList.ContextMenu.Items.Add(MakeMenuItem("Add watch", (s, e) => { if (valuesList.SelectedItem is ValueRowVM r && r.Path is not null) AddWatch(r.Path); }));
			valuesList.ContextMenu.Items.Add(MakeMenuItem("Filter the parent list by this value", (s, e) => FilterParentByRow()));
			valuesPanel.Children.Add(valuesList);

			// Methods tab
			var methodsPanel = new DockPanel();
			var methodsBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
			methodsBar.Children.Add(MakeButton("Edit method source...", (s, e) => EditSource(methodOnly: true), "Edit the selected method in the plugin's .cs file. Saving makes Oxide recompile and reload the plugin. Plugins without a .cs file (eg. core plugins from extension DLLs) show the decompiled method instead."));
			methodsBar.Children.Add(MakeButton("Edit plugin source...", (s, e) => EditSource(methodOnly: false), "Edit the plugin's .cs file, or show the decompiled plugin class if it has none"));
			methodsBar.Children.Add(MakeButton("Go to code", (s, e) => GoToCode(), "Show the selected method (or the plugin class) in dnSpy's code view, where you can set breakpoints (F9) and browse the code"));
			methodsBar.Children.Add(MakeButton("Reload plugin", (s, e) => ReloadPlugin(), "Ask Oxide to reload the plugin"));
			methodsBar.Children.Add(showGeneratedBox);
			showGeneratedBox.Checked += (s, e) => ReloadMethods(force: true);
			showGeneratedBox.Unchecked += (s, e) => ReloadMethods(force: true);
			DockPanel.SetDock(methodsBar, Dock.Top);
			methodsPanel.Children.Add(methodsBar);
			methodsList.ItemsSource = methods;
			methodsList.View = MakeMethodsView();
			methodsList.MouseDoubleClick += (s, e) => EditSource(methodOnly: true);
			methodsPanel.Children.Add(methodsList);

			// Search tab
			var searchPanel = new DockPanel();
			var searchBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
			searchBar.Children.Add(new TextBlock { Text = "Find", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 2, 0) });
			searchBar.Children.Add(searchBox);
			searchBar.Children.Add(new TextBlock { Text = "Depth", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 2, 0) });
			searchBar.Children.Add(searchDepthBox);
			searchBar.Children.Add(MakeButton("Search", (s, e) => Search(), "Search names and values in the plugins (or under the current path if 'Under current path' is checked)"));
			var underBox = new CheckBox { Content = "Under current path", Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
			searchUnderCurrent = underBox;
			searchBar.Children.Add(underBox);
			searchBox.KeyDown += (s, e) => { if (e.Key == Key.Enter) { Search(); e.Handled = true; } };
			DockPanel.SetDock(searchBar, Dock.Top);
			searchPanel.Children.Add(searchBar);
			searchList.ItemsSource = searchResults;
			searchList.View = MakeGridView(("Name", "Name", 180), ("Value", "Value", 260), ("Type", "Type", 140), ("Path", "Path", 500));
			searchList.MouseDoubleClick += (s, e) => {
				if (searchList.SelectedItem is SearchRowVM r) {
					int i = r.Path.LastIndexOf('/');
					Navigate(i > 0 ? r.Path.Substring(0, i) : r.Path, addHistory: true);
					tabs.SelectedIndex = 0;
				}
			};
			searchPanel.Children.Add(searchList);

			tabs.Items.Add(new TabItem { Header = "Values", Content = valuesPanel });
			tabs.Items.Add(new TabItem { Header = "Methods", Content = methodsPanel });
			tabs.Items.Add(new TabItem { Header = "Search", Content = searchPanel });
			tabs.Items.Add(new TabItem { Header = "Info", Content = new ScrollViewer { Content = infoBox } });
			tabs.SelectionChanged += (s, e) => {
				if (e.Source == tabs && tabs.SelectedIndex == 1)
					ReloadMethods(force: false);
			};

			var grid = new Grid();
			grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(280) });
			grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
			grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			Grid.SetColumn(tree, 0);
			var splitter = new GridSplitter { Width = 4, HorizontalAlignment = HorizontalAlignment.Stretch, Background = Brushes.Transparent };
			Grid.SetColumn(splitter, 1);
			Grid.SetColumn(tabs, 2);
			grid.Children.Add(tree);
			grid.Children.Add(splitter);
			grid.Children.Add(tabs);

			var root = new DockPanel();
			DockPanel.SetDock(toolbar, Dock.Top);
			root.Children.Add(toolbar);
			root.Children.Add(grid);
			return root;
		}

		CheckBox? searchUnderCurrent;

		static Button MakeButton(string text, RoutedEventHandler click, string tooltip) {
			var b = new Button { Content = text, Margin = new Thickness(2), Padding = new Thickness(6, 1, 6, 1), ToolTip = tooltip };
			b.Click += click;
			return b;
		}

		static MenuItem MakeMenuItem(string text, RoutedEventHandler click) {
			var m = new MenuItem { Header = text };
			m.Click += click;
			return m;
		}

		static GridView MakeGridView(params (string header, string binding, double width)[] columns) {
			var view = new GridView();
			foreach (var (header, binding, width) in columns)
				view.Columns.Add(new GridViewColumn { Header = header, Width = width, DisplayMemberBinding = new System.Windows.Data.Binding(binding) });
			return view;
		}

		GridView MakeValuesView() {
			var view = new GridView();
			view.Columns.Add(new GridViewColumn {
				Header = "Lock",
				Width = 40,
				CellTemplate = (DataTemplate)XamlReader.Parse(
					"<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'>" +
					"<CheckBox IsChecked='{Binding Locked, Mode=TwoWay}' IsEnabled='{Binding Editable}' ToolTip='Keep this value: it is written back every frame if the game changes it'/></DataTemplate>"),
			});
			view.Columns.Add(new GridViewColumn { Header = "Name", Width = 200, DisplayMemberBinding = new System.Windows.Data.Binding("Name") });
			view.Columns.Add(new GridViewColumn {
				Header = "Value",
				Width = 320,
				CellTemplate = (DataTemplate)XamlReader.Parse(
					"<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'>" +
					"<TextBox Text='{Binding EditText, Mode=TwoWay, UpdateSourceTrigger=PropertyChanged}' IsReadOnly='{Binding ReadOnly}' MinWidth='260' " +
					"Background='Transparent' Foreground='{Binding Foreground, RelativeSource={RelativeSource AncestorType=ListView}}' BorderThickness='0,0,0,1' " +
					"ToolTip='Editable values: type a new value and press Enter'/></DataTemplate>"),
			});
			view.Columns.Add(new GridViewColumn { Header = "Type", Width = 160, DisplayMemberBinding = new System.Windows.Data.Binding("Type") });
			view.Columns.Add(new GridViewColumn { Header = "Kind", Width = 70, DisplayMemberBinding = new System.Windows.Data.Binding("Kind") });
			return view;
		}

		GridView MakeMethodsView() {
			var view = new GridView();
			view.Columns.Add(new GridViewColumn {
				Header = "Break",
				Width = 46,
				CellTemplate = (DataTemplate)XamlReader.Parse(
					"<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'>" +
					"<CheckBox IsChecked='{Binding Break, Mode=TwoWay}' ToolTip='Break when this method starts (follows plugin reloads)'/></DataTemplate>"),
			});
			view.Columns.Add(new GridViewColumn { Header = "Method", Width = 380, DisplayMemberBinding = new System.Windows.Data.Binding("DisplaySignature") });
			view.Columns.Add(new GridViewColumn { Header = "Type", Width = 200, DisplayMemberBinding = new System.Windows.Data.Binding("ShortType") });
			view.Columns.Add(new GridViewColumn { Header = "Token", Width = 90, DisplayMemberBinding = new System.Windows.Data.Binding("TokenText") });
			return view;
		}

		static T? FindParent<T>(DependencyObject? d) where T : DependencyObject {
			while (d is not null && d is not T)
				d = VisualTreeHelper.GetParent(d);
			return d as T;
		}

		void SetStatus(string text, bool error = false) {
			statusText.Text = text;
			statusText.Foreground = error ? Brushes.OrangeRed : (Brush)(TryFindResource("GridViewListViewForeground") ?? Brushes.Gray);
		}

		// ---- tree ----

		void AddNode(TreeNodeVM parent, TreeNodeVM node) {
			node.OnExpanded = LoadTreeChildren;
			parent.Children.Add(node);
		}

		// Obfuscated names (eg. made of invisible characters) are shown as readable names, the same ones the
		// decompiler and the debugger windows use. Paths keep the real names; the agent accepts both.
		static string R(string? text) => IdentifierEscaper.MakeReadable(text);

		internal static string ReadablePath(string? path) {
			if (string.IsNullOrEmpty(path))
				return path ?? "";
			var segs = path!.Split('/');
			bool changed = false;
			for (int i = 0; i < segs.Length; i++) {
				int colon = segs[i].IndexOf(':');
				if (colon < 0)
					continue;
				string arg;
				try {
					arg = Uri.UnescapeDataString(segs[i].Substring(colon + 1));
				}
				catch (UriFormatException) {
					continue;
				}
				var readable = R(arg);
				if (readable == arg)
					continue;
				segs[i] = segs[i].Substring(0, colon + 1) + Uri.EscapeDataString(readable).Replace("%3D", "=").Replace("%2E", ".");
				changed = true;
			}
			return changed ? string.Join("/", segs) : path;
		}

		void LoadTreeChildren(TreeNodeVM node) {
			node.ChildrenLoaded = true;
			var args = new JObject { ["path"] = node.Path, ["props"] = propsBox.IsChecked == true, ["max"] = 300 };
			RunAgent("children", args, result => {
				node.Children.Clear();
				foreach (var c in result?["children"]?.OfType<JObject>() ?? Enumerable.Empty<JObject>()) {
					if (c.Value<bool>("hasChildren") && c.Value<string>("path") is string p)
						AddNode(node, new TreeNodeVM(R(c.Value<string>("name")) + " : " + R(c.Value<string>("value")), p, true));
				}
			}, onError: _ => node.ChildrenLoaded = false);
		}

		void UpdatePluginNodes(JArray list) {
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var p in list.OfType<JObject>()) {
				var name = p.Value<string>("name") ?? "";
				seen.Add(name);
				var mvid = p.Value<string>("mvid");
				bool reloaded = plugins.TryGetValue(name, out var old) && old.Value<string>("mvid") != mvid;
				plugins[name] = p;
				bool isHarmony = p.Value<string>("kind") == "harmony";
				var group = isHarmony ? harmonyGroup : pluginsGroup;
				var header = isHarmony ? name + " v" + p.Value<string>("version") : name + " v" + p.Value<string>("version") + " by " + p.Value<string>("author");
				var node = group.Children.FirstOrDefault(n => StringComparer.OrdinalIgnoreCase.Equals(n.Path, p.Value<string>("path")));
				if (node is null)
					AddNode(group, new TreeNodeVM(header, p.Value<string>("path") ?? "", true));
				else {
					node.Header = header;
					if (reloaded && node.ChildrenLoaded) {
						node.ChildrenLoaded = false;
						if (node.IsExpanded)
							LoadTreeChildren(node);
					}
				}
				if (mvid is not null && Guid.TryParse(mvid, out var g) && service.HasPendingBreakpoints(name, g))
					MovePluginBreakpoints(name, g);
				if (reloaded && StringComparer.OrdinalIgnoreCase.Equals(methodsPlugin, name))
					ReloadMethods(force: true);
			}
			foreach (var group in new[] { pluginsGroup, harmonyGroup }) {
				foreach (var node in group.Children.ToArray()) {
					var name = PluginNameOf(node.Path);
					if (name is not null && !seen.Contains(name))
						group.Children.Remove(node);
				}
			}
			UpdateInfo();
		}

		void MovePluginBreakpoints(string plugin, Guid mvid) {
			RunAgent("methods", new JObject { ["plugin"] = plugin }, result => {
				if (result?["methods"] is JArray m)
					service.UpdatePluginBreakpoints(plugin, mvid, m);
			});
		}

		void AddWatch(string path) {
			if (string.IsNullOrEmpty(path) || watches.Contains(path))
				return;
			watches.Add(path);
			AddNode(watchesGroup, new TreeNodeVM(path, path, true));
			SetStatus("Added watch " + path);
		}

		// ---- navigation ----

		void Navigate(string path, bool addHistory) {
			if (path.Length == 0)
				return;
			if (addHistory && currentPath.Length > 0 && currentPath != path)
				history.Push(currentPath);
			currentPath = path;
			pathBox.Text = ReadablePath(path);
			rows.Clear();
			allRows.Clear();
			UpdateInfo();
			if (tabs.SelectedIndex == 1)
				ReloadMethods(force: false);
			Refresh(force: true);
		}

		void GoBack() {
			if (history.Count > 0)
				Navigate(history.Pop(), addHistory: false);
		}

		void GoUp() {
			int i = currentPath.LastIndexOf('/');
			if (i > 0)
				Navigate(currentPath.Substring(0, i), addHistory: true);
		}

		// The plugin (plugin:<name>) or Harmony mod (harmony:<name>) a path is in
		static string? PluginNameOf(string path) {
			int start = path.StartsWith("plugin:", StringComparison.Ordinal) ? 7 : path.StartsWith("harmony:", StringComparison.Ordinal) ? 8 : -1;
			if (start < 0)
				return null;
			int slash = path.IndexOf('/');
			return Uri.UnescapeDataString(slash < 0 ? path.Substring(start) : path.Substring(start, slash - start));
		}

		// Replaces the last i:/k: segment with w:<member>=<value of that member>
		void FollowBy() {
			int i = currentPath.LastIndexOf('/');
			var last = i < 0 ? "" : currentPath.Substring(i + 1);
			if (!last.StartsWith("i:", StringComparison.Ordinal) && !last.StartsWith("k:", StringComparison.Ordinal)) {
				SetStatus("Open an item of a list or dictionary first (its path ends with i:<n> or k:<key>)", error: true);
				return;
			}
			var suggestions = rows.Where(r => !r.HasChildren && !r.IsError && r.Kind != "static").Select(r => r.Name).ToArray();
			var member = Prompt("Follow by", "Member whose value identifies this item (eg. userID, net.ID.Value):", suggestions.FirstOrDefault(n => n.IndexOf("userid", StringComparison.OrdinalIgnoreCase) >= 0 || n.Equals("ID", StringComparison.OrdinalIgnoreCase)) ?? suggestions.FirstOrDefault() ?? "");
			if (string.IsNullOrWhiteSpace(member))
				return;
			var memberPath = string.Join("/", member!.Split('.').Select(a => "m:" + Uri.EscapeDataString(a.Trim())));
			RunAgent("get", new JObject { ["path"] = currentPath + "/" + memberPath }, result => {
				var text = result?.Value<string>("text") ?? "";
				var followPath = currentPath.Substring(0, i) + "/w:" + Uri.EscapeDataString(member.Trim() + "=" + text);
				AddWatch(followPath);
				Navigate(followPath, addHistory: true);
			});
		}

		void FilterParentByRow() {
			if (valuesList.SelectedItem is not ValueRowVM row || row.HasChildren)
				return;
			// current = .../list/i:3 ; row = member of that item
			FollowByMember(row.Name, row.ServerText);
		}

		void FollowByMember(string member, string value) {
			int i = currentPath.LastIndexOf('/');
			var last = i < 0 ? "" : currentPath.Substring(i + 1);
			if (!last.StartsWith("i:", StringComparison.Ordinal) && !last.StartsWith("k:", StringComparison.Ordinal) && !last.StartsWith("w:", StringComparison.Ordinal)) {
				SetStatus("This value isn't in an item of a list or dictionary", error: true);
				return;
			}
			var followPath = currentPath.Substring(0, i) + "/w:" + Uri.EscapeDataString(member + "=" + value);
			AddWatch(followPath);
			Navigate(followPath, addHistory: true);
		}

		static string? Prompt(string title, string message, string defaultValue) {
			var window = new Window { Title = title, Width = 420, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = Application.Current?.MainWindow, ResizeMode = ResizeMode.NoResize };
			var panel = new StackPanel { Margin = new Thickness(10) };
			panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
			var box = new TextBox { Text = defaultValue };
			panel.Children.Add(box);
			var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
			var ok = new Button { Content = "OK", IsDefault = true, Width = 70, Margin = new Thickness(4, 0, 0, 0) };
			var cancel = new Button { Content = "Cancel", IsCancel = true, Width = 70, Margin = new Thickness(4, 0, 0, 0) };
			ok.Click += (s, e) => window.DialogResult = true;
			buttons.Children.Add(ok);
			buttons.Children.Add(cancel);
			panel.Children.Add(buttons);
			window.Content = panel;
			window.Loaded += (s, e) => { box.Focus(); box.SelectAll(); };
			return window.ShowDialog() == true ? box.Text : null;
		}

		// ---- refresh ----

		void ForceReconnect() {
			service.ResetConnection();
			Task.Run(() => {
				try {
					service.GetClient();
				}
				catch {
				}
			}).ContinueWith(_ => Dispatcher.BeginInvoke(new Action(() => { lastPluginsRefresh = DateTime.MinValue; Refresh(force: true); })));
		}

		void Refresh(bool force = false) {
			if (!isVisibleInUI || busy || (!force && pausedBox.IsChecked == true))
				return;
			var process = service.FindFerriteProcess();
			if (process is null) {
				SetStatus("Not debugging a Ferrite server. Start one with Debug > Start Debugging > Ferrite, or use Debug > Attach to Process (Unity/Ferrite).");
				return;
			}
			if (process.State == Contracts.Debugger.DbgProcessState.Paused) {
				SetStatus("Server paused in the debugger: values update when it runs");
				return;
			}

			var requests = new JArray();
			bool wantPlugins = DateTime.UtcNow - lastPluginsRefresh > TimeSpan.FromSeconds(2);
			if (wantPlugins)
				requests.Add(new JObject { ["cmd"] = "plugins", ["args"] = new JObject { ["includeCore"] = coreBox.IsChecked == true } });
			if (currentPath.Length > 0)
				requests.Add(new JObject { ["cmd"] = "children", ["args"] = new JObject { ["path"] = currentPath, ["props"] = propsBox.IsChecked == true } });
			if (requests.Count == 0)
				return;

			busy = true;
			if (!connecting && service.Status.StartsWith("Not connected", StringComparison.Ordinal))
				SetStatus("Connecting to the agent (it's loaded into the server the first time)...");
			connecting = true;
			var path = currentPath;
			var sw = Stopwatch.StartNew();
			Task.Run(() => service.Call("batch", new JObject { ["requests"] = requests }, 10000)).ContinueWith(t => Dispatcher.BeginInvoke(new Action(() => {
				busy = false;
				connecting = false;
				if (t.IsFaulted) {
					SetStatus((t.Exception?.InnerException ?? t.Exception)?.Message ?? "Error", error: true);
					return;
				}
				var results = t.Result as JArray;
				int index = 0;
				if (wantPlugins) {
					var r = results?[index++] as JObject;
					if (r?.Value<bool>("ok") == true && r["result"] is JArray list) {
						lastPluginsRefresh = DateTime.UtcNow;
						UpdatePluginNodes(list);
					}
				}
				if (path.Length > 0 && path == currentPath) {
					var r = results?[index] as JObject;
					if (r?.Value<bool>("ok") == true)
						ApplyChildren(r["result"] as JObject);
					else {
						SetStatus(r?.Value<string>("error") ?? "Error", error: true);
						return;
					}
				}
				SetStatus($"Updated {DateTime.Now:HH:mm:ss.fff} ({sw.ElapsedMilliseconds} ms)");
			})));
		}

		void ApplyChildren(JObject? result) {
			var list = result?["children"]?.OfType<JObject>().ToList() ?? new List<JObject>();
			bool sameShape = list.Count == allRows.Count;
			for (int i = 0; sameShape && i < list.Count; i++)
				sameShape = allRows[i].Segment == list[i].Value<string>("segment") && allRows[i].Name == R(list[i].Value<string>("name"));
			if (!sameShape) {
				allRows.Clear();
				foreach (var c in list) {
					var row = new ValueRowVM(c.Value<string>("segment") ?? "");
					row.LockChanged = OnLockChanged;
					UpdateRow(row, c);
					allRows.Add(row);
				}
				ApplyFilter();
			}
			else {
				for (int i = 0; i < list.Count; i++)
					UpdateRow(allRows[i], list[i]);
			}
		}

		readonly List<ValueRowVM> allRows = new List<ValueRowVM>();

		void ApplyFilter() {
			var f = filterBox.Text;
			var visible = string.IsNullOrEmpty(f) ? allRows : allRows.Where(r => r.Name.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0 || r.Value.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
			if (visible.Count == rows.Count && visible.SequenceEqual(rows))
				return;
			rows.Clear();
			foreach (var r in visible)
				rows.Add(r);
		}

		static void UpdateRow(ValueRowVM row, JObject c) {
			row.SetPath(c.Value<string>("path"));
			row.Name = R(c.Value<string>("name"));
			row.Kind = c.Value<string>("kind") ?? "";
			row.Type = R(c.Value<string>("type"));
			row.Value = R(c.Value<string>("value"));
			row.HasChildren = c.Value<bool>("hasChildren");
			row.IsError = c.Value<bool>("error");
			row.Editable = c.Value<bool>("editable");
			row.SetLockedFromServer(c.Value<bool>("locked"));
			var text = row.Editable ? (c.Value<string>("text") ?? "") : row.Value;
			row.ServerText = c.Value<string>("text") ?? row.Value;
			if (!row.IsEditing && row.EditText != text)
				row.EditText = text;
		}

		// ---- editing ----

		void ValueCell_GotFocus(object sender, KeyboardFocusChangedEventArgs e) {
			if (e.OriginalSource is TextBox tb && tb.DataContext is ValueRowVM row && !tb.IsReadOnly)
				row.IsEditing = true;
		}

		void ValueCell_LostFocus(object sender, KeyboardFocusChangedEventArgs e) {
			if (e.OriginalSource is TextBox tb && tb.DataContext is ValueRowVM row && row.IsEditing) {
				row.IsEditing = false;
				Commit(row);
			}
		}

		void ValueCell_KeyDown(object sender, KeyEventArgs e) {
			if (e.OriginalSource is not TextBox tb || tb.DataContext is not ValueRowVM row || tb.IsReadOnly)
				return;
			if (e.Key == Key.Enter) {
				Commit(row);
				e.Handled = true;
			}
			else if (e.Key == Key.Escape) {
				row.EditText = row.Editable ? row.ServerText : row.Value;
				row.IsEditing = false;
				valuesList.Focus();
				e.Handled = true;
			}
		}

		void Commit(ValueRowVM row) {
			if (!row.Editable || row.Path is null)
				return;
			var text = row.EditText;
			var current = row.ServerText;
			if (text == current)
				return;
			RunAgent("set", new JObject { ["path"] = row.Path, ["value"] = text }, result => {
				SetStatus($"{row.Name} = {R(result?.Value<string>("value"))}");
				Refresh(force: true);
			}, onError: _ => {
				if (!row.IsEditing)
					row.EditText = row.ServerText;
			});
		}

		void OnLockChanged(ValueRowVM row) {
			if (row.Path is null)
				return;
			if (row.Locked)
				RunAgent("lock", new JObject { ["path"] = row.Path, ["value"] = row.IsEditing ? row.EditText : row.ServerText }, _ => SetStatus("Locked " + row.Name), onError: _ => row.SetLockedFromServer(false));
			else
				RunAgent("unlock", new JObject { ["path"] = row.Path }, _ => SetStatus("Unlocked " + row.Name));
		}

		// ---- methods ----

		void ReloadMethods(bool force) {
			var plugin = PluginNameOf(currentPath);
			if (plugin is null) {
				methods.Clear();
				methodsPlugin = null;
				return;
			}
			var mvid = plugins.TryGetValue(plugin, out var p) ? p.Value<string>("mvid") : null;
			if (!force && plugin == methodsPlugin && mvid == methodsMvid && methods.Count > 0)
				return;
			RunAgent("methods", new JObject { ["plugin"] = plugin }, result => {
				methods.Clear();
				methodsPlugin = plugin;
				methodsMvid = result?.Value<string>("mvid");
				bool showGenerated = showGeneratedBox.IsChecked == true;
				foreach (var m in result?["methods"]?.OfType<JObject>() ?? Enumerable.Empty<JObject>()) {
					if (!showGenerated && m.Value<bool>("generated"))
						continue;
					var declaringType = m.Value<string>("declaringType") ?? "";
					var row = new MethodRowVM {
						Name = m.Value<string>("name") ?? "",
						Signature = m.Value<string>("signature") ?? "",
						DeclaringType = declaringType,
						ShortType = R(declaringType.Substring(declaringType.LastIndexOf('.') + 1)),
						Token = m.Value<int>("token"),
						Generated = m.Value<bool>("generated"),
					};
					row.SetBreakFromService(service.HasPluginBreakpoint(new FerriteAgentService.PluginMethodKey(plugin, declaringType, row.Signature)));
					row.BreakChanged = OnBreakChanged;
					methods.Add(row);
				}
			});
		}

		void OnBreakChanged(MethodRowVM row) {
			if (methodsPlugin is null || !Guid.TryParse(methodsMvid, out var mvid))
				return;
			var key = new FerriteAgentService.PluginMethodKey(methodsPlugin, row.DeclaringType, row.Signature);
			var error = service.SetPluginBreakpoint(key, mvid, row.Token, row.Break);
			if (error is not null) {
				SetStatus(error, error: true);
				row.SetBreakFromService(false);
				service.SetPluginBreakpoint(key, mvid, row.Token, false);
			}
			else
				SetStatus((row.Break ? "Breakpoint set on " : "Breakpoint removed from ") + row.Name);
		}

		void ReloadPlugin() {
			var plugin = methodsPlugin ?? PluginNameOf(currentPath);
			if (plugin is null)
				return;
			RunAgent("reload", new JObject { ["plugin"] = plugin }, r => SetStatus("Reloading " + plugin + "..."));
		}

		void EditSource(bool methodOnly) {
			var plugin = methodsPlugin ?? PluginNameOf(currentPath);
			if (plugin is null || !plugins.TryGetValue(plugin, out var info)) {
				SetStatus("Select a plugin first", error: true);
				return;
			}
			var file = info.Value<string>("filename");
			var row = methodOnly ? methodsList.SelectedItem as MethodRowVM : null;
			if (methodOnly && row is null) {
				SetStatus("Select a method first", error: true);
				return;
			}
			if (string.IsNullOrEmpty(file) || !file!.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || !System.IO.File.Exists(file)) {
				ShowDecompiled(plugin, info, row);
				return;
			}
			var dlg = new SourceEditorWindow(service, plugin, file!, row?.DeclaringType, row?.Name, row?.Signature, info.Value<string>("mvid")) { Owner = Application.Current?.MainWindow };
			dlg.Show();
		}

		// Plugins without a .cs file (core plugins from extension DLLs, or a deleted file): show the code
		// decompiled from the loaded module instead
		void ShowDecompiled(string plugin, JObject info, MethodRowVM? row) {
			try {
				var member = FindMember(info, row);
				bool isHarmony = info.Value<string>("kind") == "harmony";
				// A Harmony mod is a DLL of patch classes: show all of them
				var code = isHarmony && row is null ? decompiler.DecompileAllTypes(member.Module!) : decompiler.Decompile(member);
				var what = isHarmony ? (row is null ? "mod" : "method") : row is null ? "plugin class" : "method";
				var title = row is null ? (isHarmony ? $"{plugin} (Harmony mod, decompiled)" : $"{plugin}: {R(info.Value<string>("type"))} (decompiled)") : $"{plugin}: {row.DisplaySignature} (decompiled)";
				var header = isHarmony ? $"Decompiled from {member.Module?.Name}: Harmony mods are compiled DLLs, so this {what} can't be edited and recompiled here. Reload plugin reloads the mod from its DLL."
					: $"Decompiled from {member.Module?.Name}: the plugin has no .cs file, so this {what} can't be edited and recompiled here.";
				var dlg = new DecompiledCodeWindow(title, header, code, () => GoTo(member)) { Owner = Application.Current?.MainWindow };
				dlg.Show();
			}
			catch (Exception ex) {
				SetStatus("Couldn't decompile: " + ex.Message, error: true);
			}
		}

		dnlib.DotNet.IMemberDef FindMember(JObject info, MethodRowVM? row) =>
			row is not null ? decompiler.Find(methodsMvid ?? info.Value<string>("mvid"), row.Token, null) : decompiler.Find(info.Value<string>("mvid"), 0, info.Value<string>("type"));

		void GoTo(dnlib.DotNet.IMemberDef member) {
			try {
				decompiler.GoTo(member);
			}
			catch (Exception ex) {
				SetStatus("Couldn't show the code: " + ex.Message, error: true);
			}
		}

		void GoToCode() {
			var plugin = methodsPlugin ?? PluginNameOf(currentPath);
			if (plugin is null || !plugins.TryGetValue(plugin, out var info)) {
				SetStatus("Select a plugin first", error: true);
				return;
			}
			try {
				GoTo(FindMember(info, methodsList.SelectedItem as MethodRowVM));
			}
			catch (Exception ex) {
				SetStatus("Couldn't show the code: " + ex.Message, error: true);
			}
		}

		// ---- search ----

		void Search() {
			var text = searchBox.Text;
			if (string.IsNullOrWhiteSpace(text))
				return;
			searchResults.Clear();
			var args = new JObject { ["text"] = text, ["depth"] = (int)(searchDepthBox.SelectedItem ?? 4), ["max"] = 500, ["props"] = false };
			if (searchUnderCurrent?.IsChecked == true && currentPath.Length > 0)
				args["root"] = currentPath;
			SetStatus("Searching...");
			RunAgent("search", args, result => {
				foreach (var r in result?["results"]?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
					searchResults.Add(new SearchRowVM { Path = ReadablePath(r.Value<string>("path")), Name = R(r.Value<string>("name")), Value = R(r.Value<string>("value")), Type = R(r.Value<string>("type")) });
				SetStatus($"{searchResults.Count} result(s), {result?.Value<int>("visited")} values searched" + (result?.Value<bool>("truncated") == true ? " (stopped early: narrow the search or lower the depth)" : ""));
			}, timeoutMs: 30000);
		}

		// ---- info ----

		void UpdateInfo() {
			var plugin = PluginNameOf(currentPath);
			if (plugin is null || !plugins.TryGetValue(plugin, out var p)) {
				infoBox.Text = service.Status;
				return;
			}
			infoBox.Text =
				$"Name:        {p.Value<string>("name")}\n" +
				$"Title:       {p.Value<string>("title")}\n" +
				$"Version:     {p.Value<string>("version")}\n" +
				$"Author:      {p.Value<string>("author")}\n" +
				$"Description: {p.Value<string>("description")}\n" +
				$"File:        {p.Value<string>("filename")}\n" +
				$"Loaded:      {p.Value<bool>("isLoaded")}\n" +
				$"Hook time:   {p.Value<double>("hookTime"):0.000} s\n" +
				$"Type:        {R(p.Value<string>("type"))}\n" +
				$"Assembly:    {p.Value<string>("assembly")} (module {p.Value<string>("module")}, the newest loaded version)\n" +
				$"MVID:        {p.Value<string>("mvid")}\n\n" +
				service.Status;
		}

		// ---- helpers ----

		void RunAgent(string cmd, JObject args, Action<JToken?> onResult, Action<string>? onError = null, int timeoutMs = 8000) {
			Task.Run(() => service.Call(cmd, args, timeoutMs)).ContinueWith(t => Dispatcher.BeginInvoke(new Action(() => {
				if (t.IsFaulted) {
					var msg = (t.Exception?.InnerException ?? t.Exception)?.Message ?? "Error";
					SetStatus(msg, error: true);
					onError?.Invoke(msg);
				}
				else
					onResult(t.Result);
			})));
		}
	}
}
