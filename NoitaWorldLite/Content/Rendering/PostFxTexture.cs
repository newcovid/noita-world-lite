using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Data;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Rendering;

/// <summary>The graphics resources for one world-owned Lua texture binding.</summary>
internal sealed class PostFxTexture : IDisposable
{
	private PngImage _image;
	private long _revision;
	private (PngImage Pixels, long Revision, GraphicsDevice Device) _failed;
	private int _wrap;
	private bool _linear;
	internal Texture2D Texture { get; private set; }
	internal SamplerState Sampler { get; private set; }
	internal Vector4 Border { get; private set; }

	internal void Update(GraphicsDevice graphics, TWorld.LuaTexture binding, Mod mod)
	{
		if (binding == null) {
			if (_image != null || _failed.Pixels != null) Dispose();
			return;
		}
		bool usable = Texture != null && !Texture.IsDisposed && Texture.GraphicsDevice == graphics;
		if ((!ReferenceEquals(_image, binding.Pixels) || _revision != binding.Revision || !usable) &&
			_failed != (binding.Pixels, binding.Revision, graphics)) {
			PngImage image = binding.Pixels;
			Texture2D candidate = null;
			try {
				bool reuse = usable && Texture.Width == image.Width && Texture.Height == image.Height;
				candidate = reuse ? Texture : new Texture2D(graphics, image.Width, image.Height);
				candidate.SetData(image.Rgba);
				if (!reuse) {
					Texture?.Dispose();
					Texture = candidate;
				}
				if (!usable) {
					Sampler?.Dispose();
					Sampler = null;
				}
				_image = image;
				_revision = binding.Revision;
				_failed = default;
			}
			catch (Exception error) {
				if (!ReferenceEquals(candidate, Texture)) candidate?.Dispose();
				if (!usable) Dispose();
				_failed = (image, binding.Revision, graphics);
				mod.Logger.Warn("Could not upload a Lua post-processing texture. " + error.Message);
			}
		}
		if (Texture == null || Texture.IsDisposed || Texture.GraphicsDevice != graphics) return;
		bool linear = binding.Filter == 1 || binding.Filter == 0 && MatterRenderer.PixelAntialiasing;
		// FNA has edge clamp. The shader supplies the transparent border for the two other native clamp modes.
		Border = new Vector4(Texture.Width, Texture.Height, binding.Wrap == 0 ? 1 : binding.Wrap == 2 ? 2 : 0, linear ? 1 : 0);
		if (Sampler != null && _wrap == binding.Wrap && _linear == linear) return;
		_wrap = binding.Wrap;
		_linear = linear;
		TextureAddressMode address = _wrap == 3 ? TextureAddressMode.Wrap : _wrap == 4 ? TextureAddressMode.Mirror : TextureAddressMode.Clamp;
		Sampler?.Dispose();
		Sampler = new SamplerState { AddressU = address, AddressV = address, Filter = linear ? TextureFilter.Linear : TextureFilter.Point };
	}

	public void Dispose()
	{
		Texture?.Dispose();
		Texture = null;
		Sampler?.Dispose();
		Sampler = null;
		_image = null;
		_failed = default;
		Border = Vector4.Zero;
	}
}
