using System;
using Nox.CCK;
using Nox.CCK.Network;
using Nox.Entities;
using UnityEngine.Events;

namespace Nox.FFmpeg {
	/// <summary>A property owned by the player itself, serialized like any entity property.</summary>
	internal sealed class PlayerProperty : IProperty, IObservableProperty {
		private readonly Func<object> _read;
		private object _value;

		/// <summary>
		/// Property bound to the live state of the player: every read asks the player, so the value is
		/// always current (the panel shows the running position, the sender serializes what it has now).
		/// </summary>
		internal PlayerProperty(string name, Func<object> read, PropertyFlags flags = PropertyFlags.Synced) {
			Key = name.Hash();
			Name = name;
			Flags = flags;
			_read = read;
		}

		internal PlayerProperty(string name, object value = null, PropertyFlags flags = PropertyFlags.Synced) {
			Key = name.Hash();
			Name = name;
			Flags = flags;
			_value = value;
		}

		public int Key { get; }

		public string Name { get; }

		public UnityEvent<IProperty> OnUpdated { get; } = new();

		public string Category
			=> null;

		public object Value {
			get => _read != null
				? _read()
				: _value;
			set => _value = value;
		}

		public PropertyFlags Flags { get; }

		public DateTime UpdatedAt { get; private set; } = DateTime.UtcNow;

		/// <summary>The value is read live, there is nothing to pull before serializing it.</summary>
		public bool IsObservable
			=> true;

		public void Refresh() { }

		/// <summary>The value left: the periodic resend only starts over from now.</summary>
		public void UpdateCache()
			=> UpdatedAt = DateTime.UtcNow;

		public bool IsDirty { get; set; }

		public byte[] Serialize()
			=> Converter.ToBytes(Value);

		public void Deserialize(byte[] data) {
			Value = data;
			UpdatedAt = DateTime.UtcNow;
		}
	}
}
