namespace NoitaWorld.Core.Entities;

/// <summary>A persistent world material conversion requested by native Lua, after resolving material IDs.</summary>
public interface IMaterialConversionHost
{
	void ConvertMaterialEverywhere(string from, string to);
}
