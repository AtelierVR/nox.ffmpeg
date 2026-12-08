using System.Linq;
using Nox.CCK.VideoPlayer;
using Nox.FFmpeg.Helpers;
using Nox.FFmpeg.Utils;
using Nox.VideoPlayer;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.Serialization;
using Cysharp.Threading.Tasks;
using LogType = Nox.CCK.Utils.LogType;
using Logger = Nox.CCK.Utils.Logger;

namespace Nox.FFmpeg {
	public partial class Player : MonoBehaviour, IVideoPlayer,
		IVideoPlayerVideo, IVideoPlayerDetails,
		IVideoPlayerResolution, IVideoPlayerAudio,
		IVideoPlayerSubtitles,
		IVideoPlayerControl, IVideoPlayerSource
	{
		[Header("Playback")]
		// Formerly the public field `Url` (kept name for existing serialized data).
		[SerializeField, FormerlySerializedAs("Url")]
		private string _url;
		public bool AutoPlay = true;
		public int AvSyncType = Constants.AV_SYNC_AUDIO_MASTER;

		/// <summary>
		/// The last launched url. Reading it gives the query of the current media;
		/// setting it plays the new one (see <see cref="Play(string)"/>).
		/// </summary>
		public string Url {
			get => _url;
			set => Play(value);
		}

		/// <summary>
		/// Remember the query of a media that is about to be opened from an already resolved source,
		/// without resolving it again (see <see cref="Play(IResolve)"/>).
		/// </summary>
		internal void SetSource(string query) {
			if (!string.IsNullOrWhiteSpace(query))
				_url = query;
		}

		// ── State (IVideoPlayer implementation) ───────────────────────────
		public PlayerState InternalState;
		public UnityEvent<PlayerState> OnStateChanged { get; } = new();

		public State State {
			get {
				if (InternalState == null)
					return State.Stopped;
				if (IsSeeking)
					return State.Seeking;
				if (IsBuffering)
					return State.Buffering;
				if (InternalState.Paused)
					return State.Paused;
				if (InternalState.Eof && InternalState.HasReachedEnd)
					return State.Ended;
				return State.Playing;
			}
		}

		public UnityEvent<IVideoPlayer, State> OnState { get; } = new();

		public bool IsPlaying => State == State.Playing;
		public bool IsPaused => State == State.Paused;

		public bool IsBuffering {
			get {
				if (InternalState == null)
					return false;

				var handlers = InternalState.Handlers;

				for (var i = 0; i < handlers.Length; i++)
					if (handlers[i] != null && !handlers[i].HasEnoughPackets)
						return true;

				return false;
			}
		}

		// ── Unity lifecycle ───────────────────────────────────────────────
		private void Awake()
			=> Initializer.Initialize();

		private void Start() {
			VideoPlayerRegister.Register(this);
			if (AutoPlay && !string.IsNullOrWhiteSpace(Url))
				Play(Url);
		}

		private void Update() {
			var state = InternalState;

			if (state == null)
				return;

			var idle = (state.Video.StreamIndex < 0 && state.Audio.StreamIndex < 0)
				|| (state.Paused && !_seeking && double.IsNaN(_seekTarget));

			if (idle) {
				CheckSeekCompleted();
				return;
			}

			state.Update();
			CheckSeekCompleted();
			UpdateTimelineFallback();
		}

		private void OnDestroy() {
			VideoPlayerRegister.UnRegister(this);
			Close();
		}

		private void OnDisable()
			=> InternalState?.TogglePause();

		private void OnEnable() {
			if (InternalState is { Paused: true })
				InternalState.TogglePause();
		}

		internal void Log(LogType type, string message) {
			UniTask.Post(() => {
				Logger.Print(type, message, this, name);
				OnMessage.Invoke(this, type, message);
			});
		}
	}
}
