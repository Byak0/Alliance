using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using TaleWorlds.Library;
using static Alliance.Common.Utilities.Logger;
using Path = System.IO.Path;

#if !SERVER
namespace Alliance.Common.Core.FakeArmy
{
	/// <summary>
	/// Impostor textures. They are stored in the module's own Impostors folder;
	/// The engine's texture loader can only reads copies from specific folders, so we
	/// also copy them to a ProgramData folder.
	/// </summary>
	internal static class FakeImpostorFiles
	{
		private const string Version = "1";

		private static readonly Dictionary<string, float> _frameHeightByKey = new Dictionary<string, float>(StringComparer.Ordinal);

		internal static string GetImpostorDirectory()
		{
			// Module's own Impostors folder
			string assemblyDirectory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
			string moduleDirectory = Path.GetFullPath(Path.Combine(assemblyDirectory, "..", ".."));
			string directory = Path.Combine(moduleDirectory, "Impostors");
			Directory.CreateDirectory(directory);
			return directory;
		}

		private static string SafeFileName(string key) => key.Replace('|', '_').Replace(' ', '_');

		internal static string StorePath(string fileName) => Path.Combine(GetImpostorDirectory(), fileName);

		internal static string RawPath(string key) => StorePath(SafeFileName(key) + "_" + Version + ".png");

		internal static string RawCyanPath(string key) => StorePath(SafeFileName(key) + "_" + Version + "_cyan.png");

		internal static string AlphaPath(string key) => StorePath(SafeFileName(key) + "_alpha_" + Version + ".png");

		internal static string ViewDumpPath(string key, int pass, int view, int pose) => StorePath(SafeFileName(key) + "_" + Version + "_v" + view + "_f" + pose + "_p" + pass + ".png");

		/// <summary>True when the file exists and is not a partial async dump (checks the PNG signature).</summary>
		internal static bool IsCompletePng(string path)
		{
			try
			{
				if (!File.Exists(path)) return false;
				if (new FileInfo(path).Length < 64) return false;
				using (FileStream stream = new FileInfo(path).OpenRead())
				{
					byte[] header = new byte[8];
					if (stream.Read(header, 0, 8) < 8) return false;
					return header[0] == 137 && header[1] == 80 && header[2] == 78 && header[3] == 71 && header[4] == 13 && header[5] == 10 && header[6] == 26 && header[7] == 10;
				}
			}
			catch { return false; }
		}

		internal static void DeleteViewDumps(string key)
		{
			try
			{
				for (int pass = 0; pass < 2; pass++)
					for (int view = 0; view < FakeImpostorCache.ViewCount; view++)
						for (int pose = 0; pose < FakeImpostorCache.FrameCount; pose++)
							File.Delete(ViewDumpPath(key, pass, view, pose));
			}
			catch { }
		}

		/// <summary>Composes the magenta and cyan atlases from the per-view, per-pose dumps
		/// when every tile file is complete. Tile layout: views as columns, poses as rows -
		/// the grid the quad UVs expect. Incomplete dumps are left for the normal retry path.</summary>
		internal static void ComposeAtlases(string key)
		{
			ComposeAtlasIfTilesReady(key, 0, RawPath(key));
			ComposeAtlasIfTilesReady(key, 1, RawCyanPath(key));
		}

		private static void ComposeAtlasIfTilesReady(string key, int pass, string outputPath)
		{
			List<string> tilePaths = new List<string>(FakeImpostorCache.ViewCount * FakeImpostorCache.FrameCount);
			for (int pose = 0; pose < FakeImpostorCache.FrameCount; pose++)
				for (int view = 0; view < FakeImpostorCache.ViewCount; view++)
					tilePaths.Add(ViewDumpPath(key, pass, view, pose));
			if (tilePaths.TrueForAll(IsCompletePng))
				FakeImpostorImage.ComposeAtlas(outputPath, tilePaths, FakeImpostorCache.ViewCount, FakeImpostorCache.FrameCount);
		}

		internal static void SaveFrameHeight(string key, float height)
		{
			_frameHeightByKey[key] = height;
			try { File.WriteAllText(StorePath(SafeFileName(key) + ".frame"), height.ToString("0.###", CultureInfo.InvariantCulture)); }
			catch (Exception ex) { Log($"[FakeImpostorCache] writing the frame height of '{key}' failed ({ex.Message}).", LogLevel.Debug); }
		}

		internal static bool TryLoadFrameHeight(string key, out float height)
		{
			height = 0f;
			try
			{
				if (!float.TryParse(File.ReadAllText(StorePath(SafeFileName(key) + ".frame")), NumberStyles.Float, CultureInfo.InvariantCulture, out height) || height <= 0f) return false;
				_frameHeightByKey[key] = height;
				return true;
			}
			catch { return false; }
		}

		/// <summary>World height covered by the impostor texture of a key (quads of that key are
		/// sized to it). Falls back to the authored quad framing before the first capture.</summary>
		internal static float GetFrameHeight(string key, bool mounted)
		{
			if (key != null && _frameHeightByKey.TryGetValue(key, out float height)) return height;
			return mounted ? FakeAgentImpostor.ImpostorMountedHeight : FakeAgentImpostor.ImpostorHeight;
		}

		/// <summary>Stored frame height of a key (sidecar value only), 0 when unknown. Unlike
		/// GetFrameHeight it never falls back to the authored quad framing.</summary>
		internal static float GetStoredFrameHeight(string key)
		{
			return key != null && _frameHeightByKey.TryGetValue(key, out float height) ? height : 0f;
		}

		/// <summary>Engine-visible staging folder for THIS host
		/// (ProgramData/ModuleName/Impostors, PlatformFileType.Application). Host-specific so
		/// the game and the editor never fight over the same files.</summary>
		internal static bool TryGetStagingFolder(out PlatformDirectoryPath stagingFolder)
		{
			stagingFolder = default;
			try
			{
				string hostName = new DirectoryInfo(GetImpostorDirectory()).Parent?.Name ?? "Alliance";
				stagingFolder = new PlatformDirectoryPath(PlatformFileType.Application, hostName + "/Impostors");
				return true;
			}
			catch { return false; }
		}
	}
}
#endif
