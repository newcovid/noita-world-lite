using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Content.Runtime;

/// <summary>Only the installed palette is cached; frame-varying fire colour never becomes a stain or a saved source pixel.</summary>
internal static class BodyFireVisual
{
	private static NoitaVfs _source;
	private static CellFirePalette _palette;
	internal static CellFirePalette Palette {
		get {
			if (_source != NoitaRuntime.Vfs) {
				_source = NoitaRuntime.Vfs;
				_palette = _source != null ? CellFirePalette.Decode(_source.ReadBytes(CellFirePalette.Path)) : null;
			}
			return _palette;
		}
	}
	internal static void Clear() { _source = null; _palette = null; }
}
