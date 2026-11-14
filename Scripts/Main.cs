using Nox.CCK.Mods.Cores;
using Nox.CCK.Mods.Initializers;
using Nox.FFmpeg.Helpers;

namespace Nox.FFmpeg.Executor {
	public class Main : IMainModInitializer {
		public static IModCoreAPI CoreAPI;

		public void OnInitializeMain(IMainModCoreAPI api)
			=> CoreAPI  = api;

		public void OnDisposeMain() {
			Initializer.Shutdown();
			CoreAPI = null;
		}
	}
}