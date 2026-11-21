using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using Nox.CCK;
using Nox.CCK.Network;
using Nox.Entities;
using Nox.Players;
using Nox.Sessions;
using Nox.VideoPlayer;
using UnityEngine.Events;

namespace Nox.FFmpeg {
	/// <summary>
	/// Session entity side of the player: the URL, the position, the play state and a lock flag travel
	/// as properties of the player itself, replicated by the session, so every client watches the same
	/// media at the same time.
	/// <para>
	/// When the player is locked, only a privileged player (the master) changes the URL, the position
	/// or the play state. Anyone may still pause locally, but resuming puts the player back on the
	/// position of the owner instead of the local one.
	/// </para>
	/// <para>
	/// The entity plumbing (properties, parts, events, tick, owner) is an explicit implementation of
	/// <see cref="IVideoPlayerNetwork"/>: only the session drives it, the domain API of the player
	/// stays the one below (URL, lock, play / pause / resume / stop / seek).
	/// </para>
	/// </summary>
	public partial class Player : IVideoPlayerNetwork {
		/// <summary>Media query of the player (URL or file path).</summary>
		public const string URL_PROPERTY = "video.url";

		/// <summary>Playback position of the owner, in seconds.</summary>
		public const string TIME_PROPERTY = "video.time";

		/// <summary>Play state of the owner: <c>0</c> stopped, <c>1</c> playing, <c>2</c> paused.</summary>
		public const string STATE_PROPERTY = "video.state";

		/// <summary>Whether the player is locked to the privileged players (<c>true</c>) or not.</summary>
		public const string LOCKED_PROPERTY = "video.locked";

		private const byte STOPPED_STATE = 0;
		private const byte PLAYING_STATE = 1;
		private const byte PAUSED_STATE = 2;

		/// <summary>Difference tolerated between the local playback and the sync point before seeking again.</summary>
		private const double RESYNC_TOLERANCE = 0.5;

		/// <summary>How long a stall must last to be reported (the buffer of a healthy stream blinks).</summary>
		private const double STALL_GRACE = 0.5;

		/// <summary>Bound of the position, kept well inside the range of <see cref="DateTime.AddSeconds"/> (31 years).</summary>
		private const double MAX_SYNC_SECONDS = 1e9;

		private readonly Dictionary<int, IProperty> _properties = new();
		private readonly UnityEvent<IProperty> _onProperty = new();
		private readonly UnityEvent<long, byte[], uint> _onEvent = new();
		private readonly UnityEvent<IPlayer, IPlayer> _onOwnershipChanged = new();

		private ISession _session;
		private uint _ownerId = IOwnedEntity.MASTER_OWNER_ID;
		private uint _networkId;
		private bool _hooked;
		private bool _declared;
		private bool _locked;
		private byte _remoteState = STOPPED_STATE;

		/// <summary>Server date that corresponds to the position 0 of the media (the timeline itself).</summary>
		private DateTime _timeZero;

		/// <summary>Server date of the last declaration: the owner was at <c>_timeRef - _timeZero</c>.</summary>
		private DateTime _timeRef;

		/// <summary>Last state published to the clients, and the raw state the player was in.</summary>
		private byte _publishedState = STOPPED_STATE;
		private State _lastState = State.Stopped;
		private double _lastStateAt;

		/// <summary>Last query published: the URL can be changed by any path, not only the network one.</summary>
		private string _publishedUrl;

		/// <summary>Whether a sync point was published for the media being played.</summary>
		private bool _timePublished;

		/// <summary>The clock shared by every client, or <c>default</c> while the session has no measured one.</summary>
		private DateTime Clock
			=> _session?.Time ?? default;

		/// <summary>The clock shared by every client, or the local one while the session has no measured clock.</summary>
		private DateTime Now
			=> Clock == default
				? DateTime.UtcNow
				: Clock;

		/// <summary>
		/// Position of the owner. Two dates travel: the zero of the media and the moment it was declared.
		/// While it plays, any client reads the position straight from the shared clock; while it holds
		/// (pause, stall) the position is the one of the declaration, without any latency. Nothing is
		/// repeated on every tick: a pair is declared on each state change.
		/// </summary>
		private double RemoteTime
			=> _remoteState == PLAYING_STATE && CanSyncTime && _timeZero != default
				? Math.Max(0d, (Now - _timeZero).TotalSeconds)
				: Math.Max(0d, (_timeRef - _timeZero).TotalSeconds);

		/// <summary>
		/// Whether the media has a timeline to share. A live stream is watched at its own pace by every
		/// client: no position is sent nor applied. The position is unusable before the first frame (it
		/// is <c>NaN</c>) and after it leaves the timeline.
		/// </summary>
		private bool CanSyncTime {
			get {
				var duration = Duration;
				var time = Time;

				return duration > 0d
					&& !double.IsNaN(duration) && !double.IsInfinity(duration)
					&& !double.IsNaN(time) && !double.IsInfinity(time)
					&& time >= 0d && time <= MAX_SYNC_SECONDS;
			}
		}

		/// <summary>
		/// The player owning this entity: the session master while it has no explicit owner (the default),
		/// and the master again when the player it was granted to is gone.
		/// </summary>
		private IPlayer Owner
			=> _ownerId == IOwnedEntity.MASTER_OWNER_ID
				? _session?.MasterPlayer
				: _session?.Entities?.GetEntity<IPlayer>(_ownerId)
					?? _session?.MasterPlayer;

		/// <summary>The local player owns the entity: it streams its state.</summary>
		private bool IsLocalOwner
			=> Owner is { IsLocal: true };

		#region Session entity

		void ISessionEntity.Setup(ISession session) {
			_session = session;
			Declare();
			Hook();
		}

		ISession ISessionEntity.Session
			=> _session;

		bool ISessionEntity.IsNetworked
			=> true;

		uint IEntity.Id {
			get => _networkId;
			set => _networkId = value;
		}

		IPlayer IOwnedEntity.Owner
			=> Owner;

		bool IOwnedEntity.IsOwner
			=> IsLocalOwner;

		void IOwnedEntity.ApplyOwner(IPlayer receiver, IPlayer requester)
			=> _ownerId = receiver?.Id
				?? IOwnedEntity.MASTER_OWNER_ID;

		UnityEvent<IPlayer, IPlayer> IOwnedEntity.OnOwnershipChanged
			=> _onOwnershipChanged;

		UnityEvent<IProperty> ISessionEntity.OnProperty
			=> _onProperty;

		UnityEvent<long, byte[], uint> ISessionEntity.OnEvent
			=> _onEvent;

		bool IOwnedEntity.TryDecideOwnership(IPlayer requester, IPlayer receiver, out bool accepted) {
			accepted = !_locked || requester is { IsPrivileged: true };
			return _locked;
		}

		IProperty[] IPropertiesEntity.Properties
			=> new List<IProperty>(_properties.Values).ToArray();

		bool IPropertiesEntity.TryGetProperty(int key, out IProperty property)
			=> _properties.TryGetValue(key, out property);

		bool IPropertiesEntity.SetProperty(IProperty property) {
			Track(property);
			return true;
		}

		bool ISessionEntity.DefineProperty(string name, object value, PropertyFlags flags) {
			if (string.IsNullOrEmpty(name) || _properties.ContainsKey(name.Hash()))
				return false;

			Track(new PlayerProperty(name, value, flags));
			return true;
		}

		IDataContainer IEntity.Data
			=> null;

		IPart[] ISessionEntity.GetParts()
			=> Array.Empty<IPart>();

		void ISessionEntity.EmitEvent(long name, byte[] payload) {
			if (_session is INetworkSession network)
				network.EmitEvent(name, payload).Forget();
		}

		/// <summary>
		/// Watches the local player once per session tick and publishes what really changed: the query,
		/// and the state when the playback stalls or resumes (a stall moves the position of the owner
		/// away from what the clients extrapolated, so a new sync point is declared with it).
		/// </summary>
		public void Tick() {
			if (!IsLocalOwner)
				return;

			if (Url != _publishedUrl) {
				_publishedUrl = Url;
				Push(URL_PROPERTY);
			}

			// The duration of a media is unknown until it is opened: the first sync point is only
			// published once the timeline exists.
			if (!_timePublished)
				PushTime();

			var state = State;
			var now = UnityEngine.Time.timeAsDouble;

			if (state != _lastState) {
				_lastState = state;
				_lastStateAt = now;
			}

			// A stream that loads goes in and out of its buffer continuously: only a stall that lasts
			// is reported, the others would make every client pause and resume for nothing.
			if (state is State.Buffering or State.Seeking && now - _lastStateAt < STALL_GRACE)
				return;

			var published = StateValue(state);
			if (published == _publishedState)
				return;

			_publishedState = published;
			PushTime();
			Push(STATE_PROPERTY);
		}

		/// <summary>Subscribe to the player and entity events once (a local change is forwarded at once).</summary>
		private void Hook() {
			if (_hooked)
				return;

			_hooked = true;
			OnState.AddListener(OnLocalState);
			OnSeek.AddListener(OnLocalSeek);
			OnStream.AddListener(OnLocalStream);
			_onProperty.AddListener(OnRemoteProperty);
		}

		/// <summary>
		/// A media was opened (a new query, another track): the query, the state and the fresh position
		/// travel, whatever the call path that opened it (the network API, a script, the UI).
		/// </summary>
		private void OnLocalStream(IVideoPlayer player) {
			if (!IsLocalOwner)
				return;

			_timePublished = false;
			Push(URL_PROPERTY);
			PushTime();
			Push(STATE_PROPERTY);
		}
		private void OnLocalState(IVideoPlayer player, State state) {
			if (!IsLocalOwner)
				return;

			PushTime();
			Push(STATE_PROPERTY);
		}

		private void OnLocalSeek(IVideoPlayer player, double time) {
			if (!IsLocalOwner)
				return;

			PushTime();
		}

		#endregion

		/// <summary>Whether the player is locked to the privileged players.</summary>
		public bool Locked
			=> _locked;

		/// <summary>Whether the local player may drive the player (URL, position, play state).</summary>
		public bool CanControl
			=> !_locked || IsPrivileged;

		/// <summary>The local player is privileged (it may control a locked player).</summary>
		public bool IsPrivileged
			=> _session?.LocalPlayer is { IsPrivileged: true };

		#region Controls

		/// <summary>Open a new media on every client. Ignored while the player is locked.</summary>
		public void SetUrl(string url) {
			if (string.IsNullOrEmpty(url) || !CanControl)
				return;

			Play(url);
			Push(URL_PROPERTY);
		}

		/// <summary>Lock (or unlock) the player: only a privileged player may change it.</summary>
		public void SetLocked(bool locked) {
			if (!IsPrivileged)
				return;

			_locked = locked;
			Push(LOCKED_PROPERTY);
		}

		/// <summary>Seek on every client. Ignored while the player is locked.</summary>
		public void NetworkSeek(double time) {
			if (!CanControl)
				return;

			Seek(time);
			PushTime();
		}

		/// <summary>Pause on every client when allowed, locally otherwise (the owner keeps playing).</summary>
		public void NetworkPause() {
			Pause();

			if (CanControl)
				Push(STATE_PROPERTY);
		}

		/// <summary>Resume on every client, back on the position of the owner while locked.</summary>
		public void NetworkResume() {
			if (_locked && !IsPrivileged && CanSyncTime)
				Time = RemoteTime;

			Resume();

			if (CanControl)
				Push(STATE_PROPERTY);
		}

		/// <summary>Stop on every client. Ignored while the player is locked.</summary>
		public void NetworkStop() {
			if (!CanControl)
				return;

			Stop();
			Push(STATE_PROPERTY);
		}

		#endregion

		#region Network

		/// <summary>Declare the synchronized properties, once the entity is set up for its session.</summary>
		private void Declare() {
			if (_declared)
				return;

			_declared = true;
			Define(URL_PROPERTY, () => Url);
			DefineTime();
			Define(STATE_PROPERTY, () => StateValue(this));
			Define(LOCKED_PROPERTY, () => _locked);
		}

		/// <summary>Declare a property reading the live state of the player.</summary>
		private void Define(string name, Func<object> read) {
			if (!_properties.ContainsKey(name.Hash()))
				Track(new PlayerProperty(name, read));
		}

		/// <summary>
		/// Declare the reference date of the media: it holds the server date of the position 0, not a
		/// running position, so it only changes when the owner declares a new one. It is never repeated
		/// as a keyframe.
		/// </summary>
		private void DefineTime() {
			if (!_properties.ContainsKey(TIME_PROPERTY.Hash()))
				Track(new PlayerProperty(TIME_PROPERTY, Array.Empty<byte>(), PropertyFlags.LocalEmit | PropertyFlags.RemoteEmit));
		}

		/// <summary>
		/// Declare the timeline of the media once: the client then reads the position from the clock the
		/// session shares, so the position itself is never streamed. Both dates are packed in one payload
		/// so they always belong together: <c>zero</c> then <c>ref</c>, as two big-endian ticks.
		/// </summary>
		private void PushTime() {
			if (!CanSyncTime || !_properties.TryGetValue(TIME_PROPERTY.Hash(), out var property) || property == null)
				return;

			var now  = Now;
			var zero = now.AddSeconds(-Math.Min(Time, MAX_SYNC_SECONDS));

			var payload = new byte[16];
			WriteTicks(payload, 0, zero.Ticks);
			WriteTicks(payload, 8, now.Ticks);

			property.Value = payload;
			property.IsDirty = true;
			_timePublished = true;
		}

		/// <summary>Read the pair of dates declared by the owner: <c>zero</c> then <c>ref</c>.</summary>
		private void ApplyTime(object value) {
			if (value is not byte[] { Length: >= 16 } payload)
				return;

			var zero = ReadTicks(payload, 0);
			var reference = ReadTicks(payload, 8);

			// A payload from a corrupt or older peer: the dates must be usable ones.
			if (zero < DateTime.MinValue.Ticks || zero > DateTime.MaxValue.Ticks
				|| reference < DateTime.MinValue.Ticks || reference > DateTime.MaxValue.Ticks)
				return;

			_timeZero = new DateTime(zero);
			_timeRef  = new DateTime(reference);
		}

		private static void WriteTicks(byte[] buffer, int offset, long ticks) {
			for (var i = 0; i < 8; i++)
				buffer[offset + i] = (byte)(ticks >> (56 - i * 8));
		}

		private static long ReadTicks(byte[] buffer, int offset) {
			long ticks = 0;

			for (var i = 0; i < 8; i++)
				ticks = (ticks << 8) | buffer[offset + i];

			return ticks;
		}

		/// <summary>Keep a property and forward its updates to <see cref="_onProperty"/>.</summary>
		private void Track(IProperty property) {
			if (_properties.TryGetValue(property.Key, out var previous) && previous != null && !ReferenceEquals(previous, property))
				previous.OnUpdated.RemoveListener(RaiseProperty);

			_properties[property.Key] = property;
			property.OnUpdated.AddListener(RaiseProperty);
		}

		private UnityAction<IProperty> _raiseProperty;

		private UnityAction<IProperty> RaiseProperty
			=> _raiseProperty ??= _onProperty.Invoke;

		/// <summary>Flag a property for the next send: its value is read live from the player.</summary>
		private void Push(string name) {
			if (_properties.TryGetValue(name.Hash(), out var property) && property != null)
				property.IsDirty = true;
		}

		/// <summary>A property of the player was received: it is mirrored.</summary>
		private void OnRemoteProperty(IProperty property) {
			if (property?.Name == null)
				return;

			switch (property.Name) {
				case URL_PROPERTY:
					ApplyUrl(Converter.ToString(property.Value));
					break;

				case LOCKED_PROPERTY:
					_locked = property.Value.ToBool();
					break;

				case STATE_PROPERTY:
					_remoteState = property.Value.ToByte();
					ApplyState();
					break;

				case TIME_PROPERTY:
					if (!CanSyncTime)
						break;

					ApplyTime(property.Value);

					if (IsLocalOwner)
						break;

					// A paused client shows the position of the owner exactly; a playing one only jumps when
					// it drifted away (the order of the properties of a batch is not guaranteed).
					if (_remoteState == PLAYING_STATE) {
						if (Math.Abs(Time - RemoteTime) > RESYNC_TOLERANCE)
							Time = RemoteTime;
					} else {
						Time = RemoteTime;
					}

					break;
			}
		}

		private void ApplyUrl(string url) {
			if (string.IsNullOrEmpty(url) || IsLocalOwner)
				return;

			if (State == State.Playing || State == State.Paused)
				Stop();

			Play(url);
		}

		private void ApplyState() {
			if (IsLocalOwner)
				return;

			switch (_remoteState) {
				case PLAYING_STATE:
					if (CanSyncTime)
						Time = RemoteTime;
					Resume();
					break;
				case PAUSED_STATE:
					Pause();
					break;
				default:
					Stop();
					break;
			}
		}

		private static byte StateValue(IVideoPlayer player)
			=> StateValue(player.State);

		/// <summary>
		/// State published to the clients. While the owner stalls or seeks it does not advance, so the
		/// clients are held where it is: they restart from the sync point sent with the resume.
		/// </summary>
		private static byte StateValue(State state)
			=> state switch {
				State.Playing  => PLAYING_STATE,
				State.Buffering => PAUSED_STATE,
				State.Stalled   => PAUSED_STATE,
				State.Seeking   => PAUSED_STATE,
				State.Paused    => PAUSED_STATE,
				_               => STOPPED_STATE,
			};

		#endregion
	}
}
