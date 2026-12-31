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
using System.ComponentModel.Composition;
using System.Windows;
using dnSpy.Contracts.Debugger;
using dnSpy.Contracts.Menus;
using dnSpy.Contracts.ToolWindows;
using dnSpy.Contracts.ToolWindows.App;

namespace dnSpy.Debugger.DotNet.CorDebug.Ferrite.Plugins {
	[Export(typeof(IToolWindowContentProvider))]
	sealed class PluginsToolWindowContentProvider : IToolWindowContentProvider {
		readonly Lazy<FerriteAgentService> service;
		PluginsToolWindowContent? content;

		[ImportingConstructor]
		PluginsToolWindowContentProvider(Lazy<FerriteAgentService> service, Lazy<PluginDecompiler> decompiler) {
			this.service = service;
			this.decompiler = decompiler;
		}
		readonly Lazy<PluginDecompiler> decompiler;

		public IEnumerable<ToolWindowContentInfo> ContentInfos {
			get { yield return new ToolWindowContentInfo(PluginsToolWindowContent.THE_GUID, PluginsToolWindowContent.DEFAULT_LOCATION, 0, false); }
		}

		public ToolWindowContent? GetOrCreate(Guid guid) => guid == PluginsToolWindowContent.THE_GUID ? content ??= new PluginsToolWindowContent(service.Value, decompiler.Value) : null;
	}

	sealed class PluginsToolWindowContent : ToolWindowContent {
		public static readonly Guid THE_GUID = new Guid("5E8C2B71-0F1A-4C76-9F34-6A2D9B0E7C15");
		public const AppToolWindowLocation DEFAULT_LOCATION = AppToolWindowLocation.DefaultHorizontal;

		public override Guid Guid => THE_GUID;
		public override string Title => "Plugins";
		public override object? UIObject => control;
		public override IInputElement? FocusedElement => control;
		public override FrameworkElement? ZoomElement => control;

		readonly PluginsControl control;

		public PluginsToolWindowContent(FerriteAgentService service, PluginDecompiler decompiler) => control = new PluginsControl(service, decompiler);

		public override void OnVisibilityChanged(ToolWindowContentVisibilityEvent visEvent) {
			switch (visEvent) {
			case ToolWindowContentVisibilityEvent.Visible:
				control.SetVisible(true);
				break;
			case ToolWindowContentVisibilityEvent.Hidden:
			case ToolWindowContentVisibilityEvent.Removed:
				control.SetVisible(false);
				break;
			}
		}
	}

	[ExportMenuItem(OwnerGuid = MenuConstants.APP_MENU_DEBUG_WINDOWS_GUID, Header = "_Plugins (Ferrite/Oxide)", Group = MenuConstants.GROUP_APP_MENU_DEBUG_WINDOWS_INFO, Order = 1000)]
	sealed class ShowPluginsWindowCommand : MenuItemBase {
		readonly Lazy<IDsToolWindowService> toolWindowService;
		readonly Lazy<DbgManager> dbgManager;

		[ImportingConstructor]
		ShowPluginsWindowCommand(Lazy<IDsToolWindowService> toolWindowService, Lazy<DbgManager> dbgManager) {
			this.toolWindowService = toolWindowService;
			this.dbgManager = dbgManager;
		}

		public override bool IsVisible(IMenuItemContext context) => dbgManager.Value.IsDebugging;
		public override void Execute(IMenuItemContext context) => toolWindowService.Value.Show(PluginsToolWindowContent.THE_GUID);
	}
}
