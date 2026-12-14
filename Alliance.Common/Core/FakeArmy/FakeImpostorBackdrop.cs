#if !SERVER
using System;
using System.IO;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using static Alliance.Common.Utilities.Logger;
using Path = System.IO.Path;

namespace Alliance.Common.Core.FakeArmy
{
	/// <summary>
	/// The unlit magenta/cyan backdrop quads behind the capture model (the two-background
	/// difference matte). The matte background must be a color we control - the view's clear
	/// color required turning the skybox off, which blackened the LIVE mission sky (the flag
	/// leaks to the scene). Materials/textures are created once per session and reused.
	/// </summary>
	internal static class FakeImpostorBackdrop
	{
		private static GameEntity _magentaEntity, _cyanEntity;
		private static Material _magentaMaterial, _cyanMaterial;
		private static Texture _magentaTexture, _cyanTexture;

		/// <summary>True once the magenta quad exists.</summary>
		internal static bool Ready => _magentaEntity != null;

		internal static void Create(Scene scene, GameEntity parent, float planeX, float centerZ, float height)
		{
			try
			{
				Remove();
				if (_magentaMaterial == null || _cyanMaterial == null)
				{
					_magentaTexture = SolidTexture("backdrop_magenta", 255, 0, 255);
					_cyanTexture = SolidTexture("backdrop_cyan", 0, 255, 255);
					_magentaMaterial = CreateBackdropMaterial();
					_cyanMaterial = CreateBackdropMaterial();
				}
				_magentaEntity = CreateBackdropEntity(scene, parent, _magentaMaterial, _magentaTexture, true, planeX, centerZ, height);
				_cyanEntity = CreateBackdropEntity(scene, parent, _cyanMaterial, _cyanTexture, false, planeX, centerZ, height);
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorCache] backdrop creation failed ({ex.Message}).", LogLevel.Warning);
				Remove();
			}
		}

		/// <summary>Drops the cached backdrop resources (scene transition: textures die).</summary>
		internal static void ResetResources()
		{
			_magentaMaterial = null;
			_cyanMaterial = null;
			_magentaTexture = null;
			_cyanTexture = null;
		}

		private static Material CreateBackdropMaterial()
		{
			// UNLIT tableau display shader (the one the impostor billboards use) + the locked
			// opaque cutout recipe: the solid color is displayed as-is, independent of the sun.
			Material material = Material.GetDefaultTableauSampleMaterial(transparency: true).CreateCopy();
			material.SetAlphaBlendMode(Material.MBAlphaBlendMode.NoAlphaBlend);
			material.AddMaterialShaderFlag("alpha_test", showErrors: false);
			material.SetAlphaTestValue(.5f);
			material.Flags |= MaterialFlags.DontCastShadow;
			return material;
		}

		private static GameEntity CreateBackdropEntity(Scene scene, GameEntity parent, Material material, Texture texture, bool visible, float planeX, float centerZ, float height)
		{
			float width = height * 0.5f;
			MeshBuilder builder = new MeshBuilder();
			// Vertical quad facing +Y (like the billboard), centered on its own origin.
			int c0 = builder.AddFaceCorner(new Vec3(-width / 2f, 0f, height / 2f), Vec3.Forward, new Vec2(0f, 1f), 0xFFFFFFFF);
			int c1 = builder.AddFaceCorner(new Vec3(width / 2f, 0f, height / 2f), Vec3.Forward, new Vec2(1f, 1f), 0xFFFFFFFF);
			int c2 = builder.AddFaceCorner(new Vec3(width / 2f, 0f, -height / 2f), Vec3.Forward, new Vec2(1f, 0f), 0xFFFFFFFF);
			int c3 = builder.AddFaceCorner(new Vec3(-width / 2f, 0f, -height / 2f), Vec3.Forward, new Vec2(0f, 0f), 0xFFFFFFFF);
			builder.AddFace(c0, c1, c2);
			builder.AddFace(c0, c2, c3);
			Mesh mesh = builder.Finalize();
			mesh.SetMaterial(material);
			MetaMesh metaMesh = MetaMesh.CreateMetaMesh("FakeImpostorBackdrop");
			metaMesh.AddMesh(mesh);
			GameEntity entity = GameEntity.CreateEmpty(scene, true, false, false);
			entity.Name = "FakeImpostorBackdrop";
			entity.EntityFlags |= EntityFlags.DontSaveToScene;
			// A top-level mission entity moved far from the scene origin stayed in the spatial
			// structure of its creation cell and was frustum-culled. Mobility.Dynamic is the
			// native pattern for runtime-moved entities; parenting to the fakes' scene root
			// keeps the quad in the rendering hierarchy that draws the model at the same anchor
			// (docs/native_limitations.md#scene-entity-moved-after-creation-culled).
			try
			{
				entity.SetMobility(GameEntity.Mobility.Dynamic);
				if (parent != null && parent.WeakEntity.IsValid) parent.AddChild(entity);
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorCache] backdrop scene registration failed ({ex.Message}).", LogLevel.Debug);
			}
			// Rotate the +Y-facing quad to face +X (the capture camera side).
			MatrixFrame frame = new MatrixFrame(Mat3.Identity, new Vec3(planeX, 0f, centerZ));
			frame.rotation.ApplyEulerAngles(new Vec3(0f, 0f, -(float)Math.PI / 2f));
			entity.SetGlobalFrame(frame);
			entity.AddMultiMesh(metaMesh);
			// Texture through the mesh material (the proven impostor path): mutating the material
			// in place is not pushed to the GPU - re-assign it and invalidate the MetaMesh.
			try
			{
				Mesh subMesh = entity.GetFirstMesh();
				if (subMesh != null)
				{
					Material textured = subMesh.GetMaterial().CreateCopy();
					textured.SetTexture(Material.MBTextureType.DiffuseMap2, texture);
					textured.SetTexture(Material.MBTextureType.DiffuseMap, texture);
					subMesh.SetMaterial(textured);
				}
				metaMesh.ManualInvalidate();
				entity.RecomputeBoundingBox();
				entity.SetReadyToRender(true);
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorCache] backdrop texture assignment failed ({ex.Message}).", LogLevel.Warning);
			}
			entity.SetVisibilityExcludeParents(visible);
			return entity;
		}

		internal static void Remove()
		{
			try
			{
				if (_magentaEntity != null && _magentaEntity.WeakEntity.IsValid) _magentaEntity.Remove(0);
				if (_cyanEntity != null && _cyanEntity.WeakEntity.IsValid) _cyanEntity.Remove(0);
			}
			catch { }
			_magentaEntity = null;
			_cyanEntity = null;
		}

		/// <summary>Switches the visible backdrop for the current matte pass.</summary>
		internal static void SetPass(int pass)
		{
			try
			{
				_magentaEntity?.SetVisibilityExcludeParents(pass == 0);
				_cyanEntity?.SetVisibilityExcludeParents(pass == 1);
			}
			catch { }
		}

		/// <summary>A small solid-color texture through the engine's PNG decoder (the proven
		/// alpha-safe path), cached on disk next to the impostors. 8x8 rather than 1x1: some
		/// engine texture paths dislike degenerate sizes / mip generation on a single texel.</summary>
		private static Texture SolidTexture(string name, int r, int g, int b)
		{
			const int Size = 8;
			string path = Path.Combine(FakeImpostorFiles.GetImpostorDirectory(), name + ".png");
			try
			{
				Texture texture = File.Exists(path) ? Texture.CreateFromMemory(System.IO.File.ReadAllBytes(path)) : null;
				if (texture == null)
				{
					byte[] pixels = new byte[Size * Size * 4];
					for (int i = 0; i < pixels.Length; i += 4)
					{
						pixels[i] = (byte)b;
						pixels[i + 1] = (byte)g;
						pixels[i + 2] = (byte)r;
						pixels[i + 3] = 255;
					}
					FakeImpostorImage.SavePng(path, pixels, Size, Size);
					texture = Texture.CreateFromMemory(System.IO.File.ReadAllBytes(path));
				}
				if (texture != null) return texture;
			}
			catch (Exception ex)
			{
				Log($"[FakeImpostorCache] solid texture '{name}' failed ({ex.Message}).", LogLevel.Warning);
			}
			return Texture.CreateFromByteArray(new byte[] { (byte)r, (byte)g, (byte)b, 255 }, 1, 1);
		}
	}
}
#endif