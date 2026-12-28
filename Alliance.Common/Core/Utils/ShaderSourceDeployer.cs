using Alliance.Common.Utilities;
using System;
using System.IO;
using TaleWorlds.ModuleManager;
using static Alliance.Common.Utilities.Logger;
using Path = System.IO.Path;

namespace Alliance.Common.Core.Utils
{
	/// <summary>Publishes the module's shader sources to the engine's Shaders/Sources folder at
	/// SubModule load: the engine only JIT-compiles shader sources from the game root, but
	/// releasing them inside our module keeps the build/release pipeline engine-agnostic (no
	/// csproj write outside the module). Runs before any mission, hence before first use.</summary>
	public static class ShaderSourceDeployer
	{
		public static void DeployShaderFromModule(string currentModuleName)
		{
			try
			{
				string moduleSourcesDir = Path.Combine(ModuleHelper.GetModuleFullPath(currentModuleName), "Shaders", "Sources");
				if(!Directory.Exists(moduleSourcesDir))
				{
					Log($"['{currentModuleName}'] module has no shader sources.", LogLevel.Debug);
					return;
				}
				if (CopyChangedSources(moduleSourcesDir, PathHelper.GetShaderSourcesPath()))
				{
					Log($"['{currentModuleName}'] updated shader sources.", LogLevel.Debug);
					return;
				}
			}
			catch (Exception ex)
			{
				Log($"['{currentModuleName}'] Failed to deploy shader sources : {ex.Message}", LogLevel.Warning);
			}
		}

		/// <summary>Copies every module source file missing from or differing in the engine folder.
		/// Returns true once a folder had sources (first carrier wins - the copies are identical).</summary>
		private static bool CopyChangedSources(string moduleSourcesDir, string engineSourcesDir)
		{
			bool found = false;
			foreach (string sourceFile in Directory.GetFiles(moduleSourcesDir, "*", SearchOption.AllDirectories))
			{
				found = true;
				string relative = sourceFile.Substring(moduleSourcesDir.Length + 1);
				string engineFile = Path.Combine(engineSourcesDir, relative);
				if (FilesIdentical(sourceFile, engineFile)) continue;
				Directory.CreateDirectory(Path.GetDirectoryName(engineFile));
				File.Copy(sourceFile, engineFile, overwrite: true);
				Log($"[ShaderSourceDeployer] published '{relative}'.", LogLevel.Debug);
			}
			return found;
		}

		private static bool FilesIdentical(string a, string b)
		{
			if (!File.Exists(b)) return false;
			byte[] aBytes = File.ReadAllBytes(a);
			byte[] bBytes = File.ReadAllBytes(b);
			if (aBytes.Length != bBytes.Length) return false;
			for (int i = 0; i < aBytes.Length; i++)
			{
				if (aBytes[i] != bBytes[i]) return false;
			}
			return true;
		}
	}
}
