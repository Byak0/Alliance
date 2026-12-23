#if !SERVER
using TaleWorlds.Engine;
using TaleWorlds.Engine.GauntletUI;
using TaleWorlds.GauntletUI;
using TaleWorlds.TwoDimension;

namespace Alliance.Common.Core.FakeArmy.Bake
{
	/// <summary>Serves the capture render target of the agent currently being cooked to the bake 
	/// overlay's preview widget (referenced by name from the prefab).</summary>
	public class ImpostorBakeTextureProvider : TextureProvider
	{
		private TaleWorlds.Engine.Texture _engineTexture;
		private TaleWorlds.TwoDimension.Texture _texture;

		/// <summary>MaskedTextureWidget pushes it regardless; unused here.</summary>
		public string ImageId { get; set; }

		protected override TaleWorlds.TwoDimension.Texture OnGetTextureForRender(TwoDimensionContext twoDimensionContext, string name)
		{
			TaleWorlds.Engine.Texture rt = FakeImpostorCaptureScene.LastCaptureRT;
			if (rt == null) return null;
			if (_engineTexture != rt)
			{
				_engineTexture = rt;
				_texture = new TaleWorlds.TwoDimension.Texture(new EngineTexture(rt));
			}
			return _texture;
		}

		public override void Clear(bool clearNextFrame)
		{
			base.Clear(clearNextFrame);
			_engineTexture = null;
			_texture = null;
		}
	}
}
#endif
