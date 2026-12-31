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
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace dnSpy.Debugger.DotNet.CorDebug.Ferrite.Plugins {
	abstract class Notifier : INotifyPropertyChanged {
		public event PropertyChangedEventHandler? PropertyChanged;
		protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null) {
			if (Equals(field, value))
				return false;
			field = value;
			PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
			return true;
		}
	}

	/// <summary>A node in the tree: a plugin, a global root, a watch, or an object member</summary>
	sealed class TreeNodeVM : Notifier {
		public string Path { get; }
		public ObservableCollection<TreeNodeVM> Children { get; } = new ObservableCollection<TreeNodeVM>();
		public bool IsGroup { get; }
		public bool ChildrenLoaded { get; set; }
		public Action<TreeNodeVM>? OnExpanded;

		public string Header {
			get => header;
			set => Set(ref header, value);
		}
		string header;

		public bool IsExpanded {
			get => isExpanded;
			set {
				if (Set(ref isExpanded, value) && value && !ChildrenLoaded)
					OnExpanded?.Invoke(this);
			}
		}
		bool isExpanded;

		public bool IsSelected {
			get => isSelected;
			set => Set(ref isSelected, value);
		}
		bool isSelected;

		public TreeNodeVM(string header, string path, bool hasChildren, bool isGroup = false) {
			this.header = header;
			Path = path;
			IsGroup = isGroup;
			if (hasChildren && !isGroup)
				Children.Add(Dummy);
		}

		public static readonly TreeNodeVM Dummy = new TreeNodeVM("...", "", false, true);
	}

	/// <summary>A member, element or entry in the values table</summary>
	sealed class ValueRowVM : Notifier {
		public string Segment { get; }
		public string? Path { get; private set; }

		public string Name { get => name; set => Set(ref name, value); }
		string name = "";
		public string Kind { get => kind; set => Set(ref kind, value); }
		string kind = "";
		public string Type { get => type; set => Set(ref type, value); }
		string type = "";
		public string Value { get => value; set => Set(ref this.value, value); }
		string value = "";
		public bool HasChildren { get => hasChildren; set => Set(ref hasChildren, value); }
		bool hasChildren;
		public bool IsError { get => isError; set => Set(ref isError, value); }
		bool isError;

		public bool Editable {
			get => editable;
			set {
				if (Set(ref editable, value))
					OnPropertyChangedReadOnly();
			}
		}
		bool editable;
		public bool ReadOnly => !editable;
		void OnPropertyChangedReadOnly() => Set(ref readOnlyChanged, !readOnlyChanged, nameof(ReadOnly));
		bool readOnlyChanged;

		/// <summary>Text in the value cell. Follows the server's value unless the user is editing it.</summary>
		public string EditText { get => editText; set => Set(ref editText, value); }
		string editText = "";
		/// <summary>Last value text received from the server</summary>
		public string ServerText { get; set; } = "";
		public bool IsEditing { get; set; }

		public bool Locked {
			get => locked;
			set {
				if (Set(ref locked, value) && !suppressLockEvent)
					LockChanged?.Invoke(this);
			}
		}
		bool locked;
		bool suppressLockEvent;
		public Action<ValueRowVM>? LockChanged;

		public void SetLockedFromServer(bool value) {
			suppressLockEvent = true;
			try {
				Locked = value;
			}
			finally {
				suppressLockEvent = false;
			}
		}

		public ValueRowVM(string segment) => Segment = segment;

		public void SetPath(string? path) => Path = path;
	}

	sealed class MethodRowVM : Notifier {
		public string Name { get; set; } = "";
		public string Signature { get; set; } = "";
		public string DeclaringType { get; set; } = "";
		/// <summary>The signature with obfuscated names shown as readable names</summary>
		public string DisplaySignature => dnSpy.Contracts.Decompiler.IdentifierEscaper.MakeReadable(Signature);
		public string ShortType { get; set; } = "";
		public int Token { get; set; }
		public string TokenText => "0x" + Token.ToString("X8");
		public bool Generated { get; set; }
		public Action<MethodRowVM>? BreakChanged;

		public bool Break {
			get => brk;
			set {
				if (Set(ref brk, value) && !suppress)
					BreakChanged?.Invoke(this);
			}
		}
		bool brk;
		bool suppress;

		public void SetBreakFromService(bool value) {
			suppress = true;
			try {
				Break = value;
			}
			finally {
				suppress = false;
			}
		}
	}

	sealed class SearchRowVM {
		public string Path { get; set; } = "";
		public string Name { get; set; } = "";
		public string Value { get; set; } = "";
		public string Type { get; set; } = "";
	}
}
